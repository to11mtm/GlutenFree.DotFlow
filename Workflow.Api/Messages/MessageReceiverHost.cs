// <copyright file="MessageReceiverHost.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Messages;

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Workflow.Messaging;
using Workflow.Persistence.Abstractions;

/// <summary>How a source that is listened to is doing, on this server.</summary>
/// <param name="State"><c>connecting</c>, <c>listening</c>, <c>waiting</c> (for the next attempt) or <c>stopped</c> (until a setting changes).</param>
/// <param name="Since">Since when.</param>
/// <param name="Problem">Why it isn't listening.</param>
/// <param name="LastMessageAt">When the last message came to this server since it started.</param>
public sealed record ReceiverState(string State, DateTimeOffset Since, string? Problem = null, DateTimeOffset? LastMessageAt = null)
{
    /// <summary>It is being connected.</summary>
    public const string Connecting = "connecting";

    /// <summary>Messages can come.</summary>
    public const string Listening = "listening";

    /// <summary>It failed, and is tried again.</summary>
    public const string Waiting = "waiting";

    /// <summary>It can't work with these settings.</summary>
    public const string Stopped = "stopped";
}

/// <summary>
/// Runs a receiver for each source that DotFlow gets messages from itself, on every server. It looks for changes, connects again with growing
/// pauses, and never keeps the server from starting.
/// </summary>
/// <remarks>
/// What becomes of a message is up to the <see cref="MessageRouter"/>, and how it is confirmed up to the receiver. There are no rules here.
/// </remarks>
public sealed class MessageReceiverHost : BackgroundService
{
    /// <summary>How long messages that were begun have, when a receiver is stopped.</summary>
    public static readonly TimeSpan TimeToFinish = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(1);

    private readonly IMessageSourceStore sources;
    private readonly IMessageConnectionStore connections;
    private readonly MessageSourceService sourceService;
    private readonly MessageConnectionService connectionService;
    private readonly MessageKinds kinds;
    private readonly Func<MessageRouter> router;
    private readonly ILogger<MessageReceiverHost> logger;
    private readonly SemaphoreSlim changed = new(0);

    // Changed only by the loop, read by everybody.
    private ImmutableDictionary<string, Receiver> receivers = ImmutableDictionary.Create<string, Receiver>(StringComparer.Ordinal);
    private string? seen;

    /// <summary>Initializes a new instance of the <see cref="MessageReceiverHost"/> class.</summary>
    /// <param name="sources">The sources.</param>
    /// <param name="connections">The connections.</param>
    /// <param name="sourceService">Reads sources.</param>
    /// <param name="connectionService">Reads connections.</param>
    /// <param name="kinds">The kinds that there are.</param>
    /// <param name="router">Gets what deals with messages. Not before there is one: it needs the engine and the stores, and none of them may keep the server from starting.</param>
    /// <param name="logger">The logger.</param>
    public MessageReceiverHost(
        IMessageSourceStore sources,
        IMessageConnectionStore connections,
        MessageSourceService sourceService,
        MessageConnectionService connectionService,
        MessageKinds kinds,
        Func<MessageRouter> router,
        ILogger<MessageReceiverHost> logger)
    {
        this.sources = sources;
        this.connections = connections;
        this.sourceService = sourceService;
        this.connectionService = connectionService;
        this.kinds = kinds;
        this.router = router;
        this.logger = logger;
    }

    /// <summary>Gets or sets how often to look whether another server has changed something.</summary>
    public TimeSpan Pause { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets how the sources are doing on this server, by name.</summary>
    public IReadOnlyDictionary<string, ReceiverState> States => this.receivers.ToDictionary(r => r.Key, r => r.Value.State, StringComparer.Ordinal);

    /// <summary>Looks for changes now. For those that were made on this server.</summary>
    public void LookNow() => this.changed.Release();

    /// <inheritdoc/>
    public override void Dispose()
    {
        this.changed.Dispose();
        base.Dispose();
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await this.LookAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                this.logger.LogWarning(ex, "Could not look for changes to message sources. Those that run go on; trying again");
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                await this.changed.WaitAsync(this.Pause, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        foreach (var receiver in this.receivers.Values)
        {
            receiver.Stop();
        }

        await Task.WhenAll(this.receivers.Values.Select(r => r.Task)).ConfigureAwait(false);
    }

    private static string FingerprintOf(MessageSource source, MessageConnection? connection) => Convert.ToHexString(SHA256.HashData(
        source.Settings.Concat(connection?.Settings ?? Array.Empty<byte>()).ToArray())) + $"/{source.Kind}/{source.Enabled}/{connection?.Id}/{connection?.Kind}";

    private async Task LookAsync(CancellationToken ct)
    {
        // Connections second: one that was added together with a source must not be missing.
        var all = await this.sources.ListAsync(ct).ConfigureAwait(false);
        var reached = (await this.connections.ListAsync(ct).ConfigureAwait(false)).ToDictionary(c => c.Id, StringComparer.Ordinal);
        var now = string.Join(';', all.Select(s => s.Id + FingerprintOf(s, null)).Concat(reached.Values.Select(c => c.Id + c.Kind + Convert.ToHexString(SHA256.HashData(c.Settings)))));
        if (now == this.seen)
        {
            return;
        }

        var before = this.receivers;
        var next = before.ToBuilder();
        var places = new Dictionary<string, string>(StringComparer.Ordinal);
        var wanted = new HashSet<string>(StringComparer.Ordinal);

        // If two take from the same place, the one of the settings wins, as everywhere.
        foreach (var source in all.Where(s => s.Enabled && s.Kind != WebhookSignatures.Kind).OrderByDescending(s => s.FromSettings).ThenBy(s => s.Id, StringComparer.Ordinal))
        {
            wanted.Add(source.Id);
            var (kind, settings, connection, reach, problem) = this.PartsOf(source, reached);
            if (problem is null)
            {
                var place = $"{kind!.Kind}:{connection?.Id}:{kind.PlaceOf(source.Id, settings!)}";
                if (!places.TryAdd(place, source.Id))
                {
                    problem = $"The source '{places[place]}' takes its messages from the same place, so each would get only some of them.";
                }
            }

            var fingerprint = FingerprintOf(source, connection) + problem;
            var old = before.GetValueOrDefault(source.Id);
            if (old?.Fingerprint == fingerprint)
            {
                continue;
            }

            old?.Stop();
            var receiver = new Receiver(fingerprint);
            if (problem is not null)
            {
                this.logger.LogWarning("The message source {Source} can't be listened to: {Problem}", source.Id, problem);
                receiver.Set(ReceiverState.Stopped, problem);
            }

            receiver.Task = problem is null ? Task.Run(() => this.RunAsync(receiver, source, kind!, settings!, reach, old?.Task), CancellationToken.None) : old?.Task ?? Task.CompletedTask;
            next[source.Id] = receiver;
        }

        foreach (var (id, receiver) in before)
        {
            if (!wanted.Contains(id))
            {
                receiver.Stop();
                next.Remove(id);
                this.logger.LogInformation("The message source {Source} isn't listened to any more", id);
            }
        }

        this.receivers = next.ToImmutable();
        this.seen = now;
    }

    private (IReceivedSourceKind? Kind, KindSettings? Settings, MessageConnection? Connection, KindSettings? Reach, string? Problem) PartsOf(
        MessageSource source, Dictionary<string, MessageConnection> reached)
    {
        if (this.kinds.Source(source.Kind) is not IReceivedSourceKind kind)
        {
            return (null, null, null, null, $"This server doesn't know the kind '{source.Kind}'.");
        }

        if (this.sourceService.SettingsOf(source) is not { } settings)
        {
            return (kind, null, null, null, "Its settings can't be read any more. Enter them again.");
        }

        if (kind.ConnectionKind is null)
        {
            return (kind, settings, null, null, null);
        }

        var name = settings[MessageFields.Connection];
        if (reached.GetValueOrDefault(name ?? string.Empty) is not { } connection)
        {
            return (kind, settings, null, null, $"There is no connection '{name}'.");
        }

        if (connection.Kind != kind.ConnectionKind)
        {
            return (kind, settings, connection, null, $"The connection '{name}' is of the kind {connection.Kind}, not {kind.ConnectionKind}.");
        }

        return this.connectionService.SettingsOf(connection) is { } reach
            ? (kind, settings, connection, reach, null)
            : (kind, settings, connection, null, $"The connection '{name}' can't be read any more. Enter it again.");
    }

    private async Task RunAsync(Receiver receiver, MessageSource source, IReceivedSourceKind kind, KindSettings settings, KindSettings? connection, Task? before)
    {
        // Two at once would do no harm, but show a wrong state.
        if (before is not null)
        {
            await before.ConfigureAwait(false);
        }

        var ct = receiver.Stopping;
        using var finish = new CancellationTokenSource();
        await using var ending = ct.Register(() => finish.CancelAfter(TimeToFinish)).ConfigureAwait(false);
        var context = new ReceiverContext(
            source.Id,
            settings,
            connection,
            message => this.HandleAsync(receiver, source, message, finish.Token),
            () =>
            {
                receiver.Set(ReceiverState.Listening);
                this.logger.LogInformation("Listening to the message source {Source}", source.Id);
            },
            this.logger);
        var pause = TimeSpan.FromSeconds(1);
        string? said = null;
        while (!ct.IsCancellationRequested)
        {
            receiver.Set(ReceiverState.Connecting, receiver.State.Problem);
            string problem;
            try
            {
                await kind.ReceiveAsync(context, ct).ConfigureAwait(false);
                problem = "It ended.";
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (MessagingException ex)
            {
                problem = ex.Message;
                this.logger.LogDebug(ex, "The message source {Source} was interrupted", source.Id);
            }
            catch (Exception ex)
            {
                // What is in it isn't known, so it is only for the log.
                problem = "An unexpected error. The server's log has more.";
                this.logger.LogError(ex, "The message source {Source} was interrupted", source.Id);
            }

            if (receiver.State is { State: ReceiverState.Listening } was && DateTimeOffset.UtcNow - was.Since > LongestPause)
            {
                (pause, said) = (TimeSpan.FromSeconds(1), null);
            }

            receiver.Set(ReceiverState.Waiting, problem);
            if (problem != said)
            {
                this.logger.LogWarning("The message source {Source} isn't listened to now. It is tried again, with pauses of up to {Pause}: {Problem}", source.Id, LongestPause, problem);
                said = problem;
            }

            // Not all servers at the same moment.
            await Task.Delay(pause * (0.8 + (Random.Shared.NextDouble() * 0.4)), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            pause = pause * 2 < LongestPause ? pause * 2 : LongestPause;
        }
    }

    // The source is read each time, so that turning it off or limiting it counts at once, as for webhooks.
    private async Task<MessageVerdict> HandleAsync(Receiver receiver, MessageSource source, IncomingMessage message, CancellationToken ct)
    {
        receiver.Came();
        try
        {
            return await this.sources.GetAsync(source.Id, ct).ConfigureAwait(false) is { Enabled: true } now && now.Kind == source.Kind
                ? (await this.router().HandleAsync(now, message, ct).ConfigureAwait(false)).Verdict
                : MessageVerdict.Later;
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "A message of {Source} could not be dealt with now. It is given back", source.Id);
            return MessageVerdict.Later;
        }
    }

    private sealed class Receiver(string fingerprint)
    {
        // Not disposed: whoever still uses the token must not fail, and it has no timer.
        private readonly CancellationTokenSource stop = new();
        private volatile ReceiverState state = new(ReceiverState.Connecting, DateTimeOffset.UtcNow);

        public string Fingerprint { get; } = fingerprint;

        public CancellationToken Stopping => this.stop.Token;

        public Task Task { get; set; } = Task.CompletedTask;

        public ReceiverState State => this.state;

        public void Stop() => this.stop.Cancel();

        public void Set(string now, string? problem = null) => this.state = new ReceiverState(now, DateTimeOffset.UtcNow, problem, this.state.LastMessageAt);

        public void Came() => this.state = this.state with { LastMessageAt = DateTimeOffset.UtcNow };
    }
}
