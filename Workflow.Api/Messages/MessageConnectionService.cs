// <copyright file="MessageConnectionService.cs" company="GlutenFree">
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
using Workflow.Core.Models;
using Workflow.Messaging;
using Workflow.Modules.Builtin.Flow;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>Who uses a connection.</summary>
/// <param name="Sources">The sources whose messages come through it.</param>
/// <param name="Workflows">The workflows with an approval that asks through it.</param>
public sealed record ConnectionUse(IReadOnlyList<string> Sources, IReadOnlyList<(Guid Id, string Name)> Workflows)
{
    /// <summary>Gets a value indicating whether anybody does.</summary>
    public bool Any => this.Sources.Count + this.Workflows.Count > 0;
}

/// <summary>
/// The connections to message brokers: the ones of the server's settings, which are written to the database when the server starts, and the ones an
/// administrator saves. Every change is written to the audit log first. Credentials are encrypted, and never given out again.
/// </summary>
public sealed class MessageConnectionService
{
    private const string SettingsActor = "server settings";

    private readonly IMessageConnectionStore store;
    private readonly IMessageSourceStore sources;
    private readonly MessageSourceService sourceService;
    private readonly Func<IWorkflowRepository> workflows;
    private readonly IAuditLog? audit;
    private readonly MessageSourceOptions options;
    private readonly MessageKinds kinds;
    private readonly IDataProtector protector;
    private readonly ILogger<MessageConnectionService> logger;

    /// <summary>Initializes a new instance of the <see cref="MessageConnectionService"/> class.</summary>
    /// <param name="store">The connections.</param>
    /// <param name="sources">The sources, which can use connections.</param>
    /// <param name="sourceService">Reads sources.</param>
    /// <param name="workflows">Gets the workflows, whose approvals can use connections. Not needed to start the server.</param>
    /// <param name="audit">The audit log, if there is one.</param>
    /// <param name="options">The connections in the server's settings.</param>
    /// <param name="kinds">The kinds that there are.</param>
    /// <param name="protection">Encrypts the settings.</param>
    /// <param name="logger">The logger.</param>
    public MessageConnectionService(
        IMessageConnectionStore store,
        IMessageSourceStore sources,
        MessageSourceService sourceService,
        Func<IWorkflowRepository> workflows,
        IAuditLog? audit,
        MessageSourceOptions options,
        MessageKinds kinds,
        IDataProtectionProvider protection,
        ILogger<MessageConnectionService> logger)
    {
        ArgumentNullException.ThrowIfNull(protection);
        this.store = store;
        this.sources = sources;
        this.sourceService = sourceService;
        this.workflows = workflows;
        this.audit = audit;
        this.options = options;
        this.kinds = kinds;
        this.protector = protection.CreateProtector("DotFlow.MessageConnections.v1");
        this.logger = logger;
    }

    /// <summary>Makes the settings of a connection from what was entered, and checks them.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="rules">What was entered.</param>
    /// <param name="kinds">The kinds that there are.</param>
    /// <param name="before">What it had before, with the same kind.</param>
    /// <returns>The settings, and one sentence for each problem.</returns>
    public static (KindSettings? Settings, IReadOnlyList<string> Problems) Read(string id, MessageConnectionRules? rules, MessageKinds kinds, KindSettings? before)
    {
        ArgumentNullException.ThrowIfNull(kinds);
        var problems = new List<string>();
        if (!WaitTypeId.IsValid(id))
        {
            problems.Add($"The name needs {WaitTypeId.Rule}.");
        }

        if (rules?.Workflows is { Count: > MessageSourceRules.MostWorkflows })
        {
            problems.Add($"A connection can name {MessageSourceRules.MostWorkflows} workflows.");
        }

        if (kinds.Connection(rules?.Kind ?? string.Empty) is not { } kind)
        {
            problems.Add($"'{rules?.Kind}' is not a kind of connection. There is: {string.Join(", ", kinds.Connections.Select(k => k.Kind))}.");
            return (null, problems);
        }

        var (settings, wrong) = MessageKinds.Read(kind, kind.Fields, rules!.Settings, before);
        problems.AddRange(wrong);
        return (settings, problems);
    }

    /// <summary>Whether a workflow may ask through a connection.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="workflow">The workflow.</param>
    /// <returns>Whether it may.</returns>
    public static bool MayAsk(MessageConnection connection, Guid workflow)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return connection.Workflows is not { } allowed || allowed.Contains(workflow);
    }

    /// <summary>Reads the settings of a connection, with its credentials.</summary>
    /// <param name="connection">The connection.</param>
    /// <returns>The settings; <c>null</c> when they can't be decrypted any more.</returns>
    public KindSettings? SettingsOf(MessageConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        try
        {
            return KindSettings.FromJson(this.protector.Unprotect(connection.Settings));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            this.logger.LogError(ex, "The message connection {Connection} can't be read, so it isn't used. Enter it again. Were the server's Data Protection keys replaced?", connection.Id);
            return null;
        }
    }

    /// <summary>Finds who uses a connection.</summary>
    /// <param name="id">The connection.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The sources and workflows.</returns>
    public async Task<ConnectionUse> UseOfAsync(string id, CancellationToken ct = default)
        => (await this.UseOfAllAsync(ct).ConfigureAwait(false)).GetValueOrDefault(id) ?? new ConnectionUse(Array.Empty<string>(), Array.Empty<(Guid, string)>());

    /// <summary>Finds who uses connections. It reads all workflows, so it is for administrators' pages and changes only.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The sources and workflows for each connection that is used.</returns>
    public async Task<IReadOnlyDictionary<string, ConnectionUse>> UseOfAllAsync(CancellationToken ct = default)
    {
        var bySource = (await this.sources.ListAsync(ct).ConfigureAwait(false))
            .Select(s => (s.Id, Connection: this.sourceService.SettingsOf(s)?[MessageFields.Connection]))
            .Where(s => s.Connection is not null)
            .ToLookup(s => s.Connection!, s => s.Id, StringComparer.Ordinal);
        var asking = new List<(string Connection, Guid Id, string Name)>();
        for (var page = 1; ; page++)
        {
            var found = await this.workflows().GetAllAsync(new WorkflowFilter(IsActive: true), new Pagination(page, Pagination.MaxPageSize), ct).ConfigureAwait(false);
            asking.AddRange(found.Items.SelectMany(w => w.Nodes.Select(ApprovalModule.ConnectionOf).OfType<string>().Distinct(StringComparer.Ordinal).Select(c => (c, w.Id, w.Name))));
            if (page >= found.TotalPages)
            {
                break;
            }
        }

        var byWorkflow = asking.ToLookup(a => a.Connection, a => (a.Id, a.Name), StringComparer.Ordinal);
        return bySource.Select(s => s.Key).Union(byWorkflow.Select(w => w.Key), StringComparer.Ordinal)
            .ToDictionary(c => c, c => new ConnectionUse(bySource[c].ToList(), byWorkflow[c].ToList()), StringComparer.Ordinal);
    }

    /// <summary>Adds or changes a connection.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="rules">What it should be. Secrets that are left out stay as they are.</param>
    /// <param name="change">Who does it.</param>
    /// <param name="confirmed">Whether the caller knows who is affected.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What became of it, who is affected, and what is wrong with it.</returns>
    public async Task<(SourceChange Change, ConnectionUse? Affected, IReadOnlyList<string> Problems)> SaveAsync(
        string id, MessageConnectionRules rules, ChangeContext change, bool confirmed, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var before = await this.store.GetAsync(id, ct).ConfigureAwait(false);
        if (before is { FromSettings: true })
        {
            return (SourceChange.Locked, null, Array.Empty<string>());
        }

        var known = before is null || before.Kind != rules.Kind ? null : this.SettingsOf(before);
        var (settings, problems) = Read(id, rules, this.kinds, known);
        if (problems.Count > 0)
        {
            return (SourceChange.Done, null, problems);
        }

        var connection = this.ToConnection(id, rules, settings!, fromSettings: false);
        var sameSettings = settings!.IsSameAs(known);
        if (sameSettings && SameWorkflows(before!, connection))
        {
            return (SourceChange.Done, null, problems);
        }

        if (!confirmed && before is not null)
        {
            // Other settings can stop all that goes through it, and a list of workflows only the questions of others.
            var use = await this.UseOfAsync(id, ct).ConfigureAwait(false);
            var affected = sameSettings ? new ConnectionUse(Array.Empty<string>(), use.Workflows.Where(w => MayAsk(before, w.Id) && !MayAsk(connection, w.Id)).ToList()) : use;
            if (affected.Any)
            {
                return (SourceChange.NeedsConfirmation, affected, Array.Empty<string>());
            }
        }

        await this.RecordAsync(AuditActions.MessageConnectionSave, connection, change, ct).ConfigureAwait(false);
        return (await this.store.SaveAsync(connection, ct).ConfigureAwait(false) ? SourceChange.Done : SourceChange.Locked, null, Array.Empty<string>());
    }

    /// <summary>Deletes a connection.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="change">Who does it.</param>
    /// <param name="confirmed">Whether the caller knows who is affected.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What became of it, and who is affected.</returns>
    public async Task<(SourceChange Change, ConnectionUse? Affected)> DeleteAsync(string id, ChangeContext change, bool confirmed, CancellationToken ct = default)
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

        await this.RecordAsync(AuditActions.MessageConnectionDelete, before, change, ct).ConfigureAwait(false);
        return (await this.store.DeleteAsync(id, fromSettings: false, ct).ConfigureAwait(false) ? SourceChange.Done : SourceChange.NotFound, null);
    }

    /// <summary>
    /// Writes the connections of the settings to the database, and deletes those that were there and no longer are. For the start of the server.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that ends when the database has them.</returns>
    public async Task ApplySettingsAsync(CancellationToken ct = default)
    {
        var stored = (await this.store.ListAsync(ct).ConfigureAwait(false)).ToDictionary(s => s.Id, StringComparer.Ordinal);
        var change = new ChangeContext(SettingsActor, ActorVerified: true);
        foreach (var (id, rules) in this.options.Connections)
        {
            var settings = Read(id, rules, this.kinds, null).Settings!;
            var before = stored.GetValueOrDefault(id);
            var connection = this.ToConnection(id, rules, settings, fromSettings: true);
            if (before is { FromSettings: true } && before.Kind == rules.Kind && SameWorkflows(before, connection) && settings.IsSameAs(this.SettingsOf(before)))
            {
                continue;
            }

            if (before is { FromSettings: false })
            {
                this.logger.LogWarning("The message connection {Connection} is in the server's settings now, and replaces the one that was saved", id);
            }

            await this.RecordAsync(AuditActions.MessageConnectionSave, connection, change, ct).ConfigureAwait(false);
            await this.store.SaveAsync(connection, ct).ConfigureAwait(false);
        }

        foreach (var gone in stored.Values.Where(s => s.FromSettings && !this.options.Connections.ContainsKey(s.Id)))
        {
            await this.RecordAsync(AuditActions.MessageConnectionDelete, gone, change, ct).ConfigureAwait(false);
            await this.store.DeleteAsync(gone.Id, fromSettings: true, ct).ConfigureAwait(false);
            this.logger.LogWarning("The message connection {Connection} is no longer in the server's settings and was deleted", gone.Id);
        }
    }

    private static bool SameWorkflows(MessageConnection a, MessageConnection b)
        => a.Workflows is null ? b.Workflows is null : b.Workflows is not null && a.Workflows.ToHashSet().SetEquals(b.Workflows);

    private MessageConnection ToConnection(string id, MessageConnectionRules rules, KindSettings settings, bool fromSettings)
        => new(id, rules.Kind!, this.protector.Protect(settings.ToJson()), fromSettings, rules.Workflows is { Count: > 0 } allowed ? allowed.Distinct().ToList() : null);

    private async Task RecordAsync(string action, MessageConnection connection, ChangeContext change, CancellationToken ct)
    {
        if (this.audit is null)
        {
            this.logger.LogWarning("The change to the message connection {Connection} is not in an audit log, because the store of workflows keeps none", connection.Id);
            return;
        }

        var details = new Dictionary<string, string> { ["messageConnection"] = connection.Id, ["kind"] = connection.Kind, ["workflows"] = connection.Workflows is null ? "all" : string.Join(", ", connection.Workflows) };
        if (this.kinds.Connection(connection.Kind) is { } kind)
        {
            foreach (var (name, value) in MessageKinds.Visible(kind.Fields, this.SettingsOf(connection)))
            {
                details[name] = value.GetString()!;
            }
        }

        var target = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("message-connection:" + connection.Id)).AsSpan(0, 16));
        await this.audit.RecordAsync(new AuditEntry(change, action, AuditTargets.MessageConnection, target, Details: details), ct).ConfigureAwait(false);
    }
}
