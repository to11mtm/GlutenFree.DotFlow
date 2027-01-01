// <copyright file="MessageSourceService.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Messages;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Workflow.Modules.Abstractions;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>What came of a change to a source.</summary>
public enum SourceChange
{
    /// <summary>It counts from now on.</summary>
    Done,

    /// <summary>The server's settings have the source, so it can only be changed there.</summary>
    Locked,

    /// <summary>Workflows or types use the source, and the caller hasn't confirmed that they are affected.</summary>
    NeedsConfirmation,

    /// <summary>There is no such source.</summary>
    NotFound,
}

/// <summary>How a source believes its messages. Encrypted in the store.</summary>
/// <param name="Signature">How they are signed.</param>
/// <param name="Secret">The secret.</param>
/// <param name="IdFrom">Where the sender's id is; <c>null</c>: where the kind of signature has it.</param>
public sealed record SourceSettings(string Signature, string Secret, string? IdFrom);

/// <summary>Who uses a source.</summary>
/// <param name="Workflows">The workflows that its messages start, with their names.</param>
/// <param name="Types">The types of waits that its messages answer.</param>
public sealed record SourceUse(IReadOnlyList<(Guid Id, string Name)> Workflows, IReadOnlyList<string> Types)
{
    /// <summary>Gets a value indicating whether anybody does.</summary>
    public bool Any => this.Workflows.Count + this.Types.Count > 0;
}

/// <summary>
/// The message sources: the ones of the server's settings, which are written to the database when the server starts, and the ones an
/// administrator saves. Every change is written to the audit log first.
/// </summary>
public sealed class MessageSourceService : IMessageSources
{
    private const string SettingsActor = "server settings";

    private readonly IMessageSourceStore store;
    private readonly IWaitTypeStore types;
    private readonly Func<IWorkflowRepository> workflows;
    private readonly IAuditLog? audit;
    private readonly MessageSourceOptions options;
    private readonly IDataProtector protector;
    private readonly ILogger<MessageSourceService> logger;

    /// <summary>Initializes a new instance of the <see cref="MessageSourceService"/> class.</summary>
    /// <param name="store">The sources.</param>
    /// <param name="types">The types of waits, which can use sources.</param>
    /// <param name="workflows">Gets the workflows, which can use sources. Not needed to start the server.</param>
    /// <param name="audit">The audit log, if there is one.</param>
    /// <param name="options">The sources in the server's settings.</param>
    /// <param name="protection">Encrypts settings and messages.</param>
    /// <param name="logger">The logger.</param>
    public MessageSourceService(
        IMessageSourceStore store,
        IWaitTypeStore types,
        Func<IWorkflowRepository> workflows,
        IAuditLog? audit,
        MessageSourceOptions options,
        IDataProtectionProvider protection,
        ILogger<MessageSourceService> logger)
    {
        ArgumentNullException.ThrowIfNull(protection);
        this.store = store;
        this.types = types;
        this.workflows = workflows;
        this.audit = audit;
        this.options = options;
        this.protector = protection.CreateProtector("DotFlow.MessageSources.v1");
        this.logger = logger;
    }

    /// <summary>Reads how a source believes its messages.</summary>
    /// <param name="source">The source.</param>
    /// <returns>The settings; <c>null</c> when they can't be decrypted any more.</returns>
    public SourceSettings? SettingsOf(MessageSource source)
    {
        try
        {
            return JsonSerializer.Deserialize<SourceSettings>(this.protector.Unprotect(source.Settings));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            this.logger.LogError(ex, "The secret of the message source {Source} can't be read, so its messages are refused. Set it again. Were the server's Data Protection keys replaced?", source.Id);
            return null;
        }
    }

    /// <summary>Encrypts a message that is kept.</summary>
    /// <param name="message">The message.</param>
    /// <returns>The bytes.</returns>
    public byte[] Seal(IncomingMessage message) => this.protector.Protect(JsonSerializer.SerializeToUtf8Bytes(message, IncomingMessage.Json));

    /// <summary>Reads a message that was kept.</summary>
    /// <param name="stored">The bytes.</param>
    /// <returns>The message; <c>null</c> when it can't be decrypted any more.</returns>
    public IncomingMessage? Open(byte[] stored)
    {
        try
        {
            return JsonSerializer.Deserialize<IncomingMessage>(this.protector.Unprotect(stored), IncomingMessage.Json);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            this.logger.LogWarning(ex, "A message that was kept can't be read");
            return null;
        }
    }

    /// <summary>Finds who uses a source.</summary>
    /// <param name="id">The source.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The workflows and types.</returns>
    public async Task<SourceUse> UseOfAsync(string id, CancellationToken ct = default)
    {
        var used = await this.WorkflowsOfAsync(id, ct).ConfigureAwait(false);
        var types = await this.types.ListAsync(ct).ConfigureAwait(false);
        return new SourceUse(used.Select(w => (w.Id, w.Name)).ToList(), types.Where(t => t.Answers.Any(a => a.Source == id)).Select(t => t.Id).ToList());
    }

    /// <summary>Lists the workflows that messages of a source start.</summary>
    /// <param name="id">The source.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The workflows as they are now.</returns>
    public async Task<IReadOnlyList<Workflow.Core.Models.WorkflowDefinition>> WorkflowsOfAsync(string id, CancellationToken ct = default)
    {
        var all = new List<Workflow.Core.Models.WorkflowDefinition>();
        for (var page = 1; ; page++)
        {
            var found = await this.workflows().GetAllAsync(new WorkflowFilter(IsActive: true, MessageSource: id), new Pagination(page, Pagination.MaxPageSize), ct).ConfigureAwait(false);
            all.AddRange(found.Items);
            if (page >= found.TotalPages)
            {
                return all;
            }
        }
    }

    /// <summary>Adds or changes a source.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="rules">What it should be. Without a secret, the one from before stays.</param>
    /// <param name="change">Who does it.</param>
    /// <param name="confirmed">Whether the caller knows who is affected.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What became of it, who is affected, and what is wrong with it.</returns>
    public async Task<(SourceChange Change, SourceUse? Affected, IReadOnlyList<string> Problems)> SaveAsync(
        string id, MessageSourceRules rules, ChangeContext change, bool confirmed, CancellationToken ct = default)
    {
        var before = await this.store.GetAsync(id, ct).ConfigureAwait(false);
        if (before is { FromSettings: true })
        {
            return (SourceChange.Locked, null, Array.Empty<string>());
        }

        var known = before is null ? null : this.SettingsOf(before);
        if (MessageSourceRules.ProblemsOf(id, rules, known is not null) is { Count: > 0 } problems)
        {
            return (SourceChange.Done, null, problems);
        }

        var source = this.ToSource(id, rules, known, fromSettings: false);
        if (!confirmed && before is not null && TakesLess(before, source) && await this.UseOfAsync(id, ct).ConfigureAwait(false) is { Any: true } use)
        {
            return (SourceChange.NeedsConfirmation, use, Array.Empty<string>());
        }

        await this.RecordAsync(AuditActions.MessageSourceSave, source, change, ct).ConfigureAwait(false);
        return (await this.store.SaveAsync(source, ct).ConfigureAwait(false) ? SourceChange.Done : SourceChange.Locked, null, Array.Empty<string>());
    }

    /// <summary>Deletes a source and the messages that were kept of it.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="change">Who does it.</param>
    /// <param name="confirmed">Whether the caller knows who is affected.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What became of it, and who is affected.</returns>
    public async Task<(SourceChange Change, SourceUse? Affected)> DeleteAsync(string id, ChangeContext change, bool confirmed, CancellationToken ct = default)
    {
        if (await this.store.GetAsync(id, ct).ConfigureAwait(false) is not { } before)
        {
            return (SourceChange.NotFound, null);
        }

        if (before.FromSettings)
        {
            return (SourceChange.Locked, null);
        }

        if (!confirmed && await this.UseOfAsync(id, ct).ConfigureAwait(false) is { Any: true } use)
        {
            return (SourceChange.NeedsConfirmation, use);
        }

        await this.RecordAsync(AuditActions.MessageSourceDelete, before, change, ct).ConfigureAwait(false);
        return (await this.store.DeleteAsync(id, fromSettings: false, ct).ConfigureAwait(false) ? SourceChange.Done : SourceChange.NotFound, null);
    }

    /// <summary>
    /// Writes the sources of the settings to the database, and deletes those that were there and no longer are. For the start of the server.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that ends when the database has them.</returns>
    public async Task ApplySettingsAsync(CancellationToken ct = default)
    {
        var stored = (await this.store.ListAsync(ct).ConfigureAwait(false)).ToDictionary(s => s.Id, StringComparer.Ordinal);
        var change = new ChangeContext(SettingsActor, ActorVerified: true);
        foreach (var (id, rules) in this.options.Sources)
        {
            var source = this.ToSource(id, rules, null, fromSettings: true);
            if (stored.GetValueOrDefault(id) is { FromSettings: true } before
                && before.Kind == source.Kind && before.Enabled == source.Enabled && SameWorkflows(before, source) && this.SettingsOf(before) == this.SettingsOf(source))
            {
                continue;
            }

            if (stored.GetValueOrDefault(id) is { FromSettings: false })
            {
                this.logger.LogWarning("The message source {Source} is in the server's settings now, and replaces the one that was saved", id);
            }

            await this.RecordAsync(AuditActions.MessageSourceSave, source, change, ct).ConfigureAwait(false);
            await this.store.SaveAsync(source, ct).ConfigureAwait(false);
        }

        foreach (var gone in stored.Values.Where(s => s.FromSettings && !this.options.Sources.ContainsKey(s.Id)))
        {
            await this.RecordAsync(AuditActions.MessageSourceDelete, gone, change, ct).ConfigureAwait(false);
            await this.store.DeleteAsync(gone.Id, fromSettings: true, ct).ConfigureAwait(false);
            this.logger.LogWarning("The message source {Source} is no longer in the server's settings and was deleted", gone.Id);
        }
    }

    /// <inheritdoc/>
    public async Task<string?> ProblemOfAsync(string source, Guid workflowId, CancellationToken cancellationToken = default)
        => await this.store.GetAsync(source, cancellationToken).ConfigureAwait(false) switch
        {
            null => $"this server has no message source '{source}'.",
            { Enabled: false } => $"the message source '{source}' is turned off.",
            { Workflows: { } allowed } when !allowed.Contains(workflowId) => $"an administrator has limited the message source '{source}' to other workflows.",
            _ => null,
        };

    // Some message that did something before would no longer do it.
    private static bool TakesLess(MessageSource before, MessageSource after)
        => (before.Enabled && !after.Enabled) || (after.Workflows is { } now && (before.Workflows is not { } old || old.Except(now).Any()));

    private static bool SameWorkflows(MessageSource a, MessageSource b)
        => a.Workflows is null ? b.Workflows is null : b.Workflows is not null && a.Workflows.ToHashSet().SetEquals(b.Workflows);

    private MessageSource ToSource(string id, MessageSourceRules rules, SourceSettings? known, bool fromSettings)
    {
        var secret = string.IsNullOrWhiteSpace(rules.Secret) ? known!.Secret : rules.Secret;
        var settings = new SourceSettings(rules.Signature!, secret, string.IsNullOrWhiteSpace(rules.IdFrom) ? null : rules.IdFrom.Trim());
        return new MessageSource(
            id,
            rules.Kind,
            this.protector.Protect(JsonSerializer.SerializeToUtf8Bytes(settings)),
            rules.Enabled,
            rules.Workflows is { Count: > 0 } allowed ? allowed.Distinct().ToList() : null,
            fromSettings);
    }

    private async Task RecordAsync(string action, MessageSource source, ChangeContext change, CancellationToken ct)
    {
        if (this.audit is null)
        {
            this.logger.LogWarning("The change to the message source {Source} is not in an audit log, because the store of workflows keeps none", source.Id);
            return;
        }

        var details = new Dictionary<string, string>
        {
            ["messageSource"] = source.Id,
            ["enabled"] = source.Enabled ? "true" : "false",
            ["workflows"] = source.Workflows is null ? "all" : string.Join(", ", source.Workflows),
            ["signature"] = this.SettingsOf(source)?.Signature ?? "?",
        };
        var target = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("message-source:" + source.Id)).AsSpan(0, 16));
        await this.audit.RecordAsync(new AuditEntry(change, action, AuditTargets.MessageSource, target, Details: details), ct).ConfigureAwait(false);
    }
}
