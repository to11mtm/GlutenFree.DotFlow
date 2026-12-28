// <copyright file="NatsVariableStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Nats.Repositories;

using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Client.KeyValueStore;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Nats.Internal;

/// <summary>
/// 💾 NATS KV-backed implementation of <see cref="IVariableStore"/>~ ✨💖
/// </summary>
/// <remarks>
/// CopilotNote: Uses bucket <c>WF_VARIABLES</c> with <c>History = 64</c>, the most NATS allows, to retain versions.
/// Key format:
/// <list type="bullet">
///   <item>Global scope:    <c>global::{name}</c></item>
///   <item>Workflow scope:  <c>workflow:{workflowId}:{name}</c></item>
///   <item>Execution scope: <c>execution:{executionId}:{name}</c></item>
/// </list>
/// Each <c>SetVariableAsync</c> call creates a new NATS KV revision (version). The
/// <see cref="NatsVariableDocument.Version"/> field is the sequential 1-based version counter.
/// <see cref="ReplaceVariableAsync"/> starts again at 1.
/// NATS KV <c>PurgeAsync</c> is used for <see cref="DeleteVariableAsync"/> (removes all revisions).
/// </remarks>
public sealed class NatsVariableStore : IVariableStore
{
    /// <summary>NATS KV bucket name for variables~ 💾.</summary>
    public const string BucketName = "WF_VARIABLES";

    // The most subjects that the server puts into one answer.
    private const int SubjectsPerPage = 100_000;

    private readonly INatsKVStore _store;

    /// <summary>
    /// Initializes a new instance of the <see cref="NatsVariableStore"/> class~ 🔌.
    /// </summary>
    /// <param name="store">The pre-initialised NATS KV store for variables.</param>
    public NatsVariableStore(INatsKVStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <inheritdoc/>
    public async Task SetVariableAsync(
        VariableScope scope,
        string name,
        object? value,
        CancellationToken ct = default)
    {
        var key = BuildKey(scope, name);

        while (true)
        {
            var found = await _store.TryGetEntryAsync<string>(key, cancellationToken: ct).ConfigureAwait(false);
            if (!found.Success && !IsNotFoundOrDeleted(found.Error))
            {
                throw found.Error;
            }

            // From the last version, not from how many there are: the bucket keeps only the last 64.
            var last = found.Success && found.Value.Value is { } json ? NatsJsonHelper.Deserialize<NatsVariableDocument>(json) : null;
            var now = DateTimeOffset.UtcNow.ToString("O");
            var doc = NatsJsonHelper.Serialize(new NatsVariableDocument(
                Value: value,
                ValueTypeName: value is null ? "null" : value.GetType().FullName ?? "unknown",
                Version: (last?.Version ?? 0) + 1,
                CreatedAt: last?.CreatedAt ?? now,
                UpdatedAt: now));

            // Only if nobody wrote since: otherwise two writes would get the same version.
            var written = found.Success
                ? await _store.TryUpdateAsync(key, doc, found.Value.Revision, cancellationToken: ct).ConfigureAwait(false)
                : await _store.TryCreateAsync(key, doc, cancellationToken: ct).ConfigureAwait(false);
            if (written.Success)
            {
                return;
            }

            if (written.Error is not (NatsKVCreateException or NatsKVWrongLastRevisionException))
            {
                throw written.Error;
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The client's key-value API can only write a value or purge, not both. So this publishes the value to the key's
    /// subject itself, with the header with which a purge drops what was before it: the server does both in one step.
    /// </remarks>
    public async Task ReplaceVariableAsync(VariableScope scope, string name, object? value, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        var doc = NatsJsonHelper.Serialize(new NatsVariableDocument(
            Value: value,
            ValueTypeName: value is null ? "null" : value.GetType().FullName ?? "unknown",
            Version: 1,
            CreatedAt: now,
            UpdatedAt: now));

        // Whatever is there goes, so it doesn't matter who wrote last. A SetVariableAsync at the same time notices the new revision.
        var ack = await _store.JetStreamContext.PublishAsync(
            $"$KV.{_store.Bucket}.{BuildKey(scope, name)}",
            doc,
            headers: new NatsHeaders { ["Nats-Rollup"] = "sub" },
            cancellationToken: ct).ConfigureAwait(false);
        ack.EnsureSuccess();
    }

    /// <inheritdoc/>
    public async Task<VariableEntry?> GetVariableAsync(
        VariableScope scope,
        string name,
        int? version = null,
        CancellationToken ct = default)
    {
        var key = BuildKey(scope, name);

        if (version is null)
        {
            // Latest version
            return await GetLatestEntryAsync(key, scope, name, ct).ConfigureAwait(false);
        }

        // Specific version — scan history
        var history = await GetAllHistoryDocsAsync(key, ct).ConfigureAwait(false);
        var doc = history.FirstOrDefault(d => d.Version == version.Value);
        return doc is null ? null : MapToEntry(doc, scope, name);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<VariableEntry>> GetVariableHistoryAsync(
        VariableScope scope,
        string name,
        CancellationToken ct = default)
    {
        var key = BuildKey(scope, name);
        var history = await GetAllHistoryDocsAsync(key, ct).ConfigureAwait(false);
        return history.Select(d => MapToEntry(d, scope, name)).ToList();
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteVariableAsync(
        VariableScope scope,
        string name,
        CancellationToken ct = default)
    {
        var key = BuildKey(scope, name);

        // Check if variable exists at all
        var exists = await GetLatestEntryAsync(key, scope, name, ct).ConfigureAwait(false);
        if (exists is null)
        {
            return false;
        }

        // CopilotNote: PurgeAsync removes all revisions and marks as purged tombstone~ 🗑️
        await _store.PurgeAsync(key, cancellationToken: ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, object?>> GetAllVariablesAsync(
        VariableScope scope,
        CancellationToken ct = default)
    {
        var prefix = BuildScopePrefix(scope);
        var result = new Dictionary<string, object?>();

        foreach (var key in await GetKeysAsync(prefix, ct).ConfigureAwait(false))
        {
            var varName = ExtractNameFromKey(key, prefix);
            var entry = await GetLatestEntryAsync(key, scope, varName, ct).ConfigureAwait(false);

            if (entry is not null)
            {
                result[varName] = entry.Value;
            }
        }

        return result;
    }

    // ── Key Helpers ───────────────────────────────────────────────────────────

    /// <summary>Builds a KV key from a scope and variable name~ 🔑.</summary>
    private static string BuildKey(VariableScope scope, string name)
    {
        return scope.Kind switch
        {
            VariableScopeKind.Global => $"global.{NatsKeyText.Encode(name)}",
            VariableScopeKind.Workflow => $"workflow.{scope.WorkflowId}.{NatsKeyText.Encode(name)}",
            VariableScopeKind.Execution => $"execution.{scope.ExecutionId}.{NatsKeyText.Encode(name)}",
            _ => throw new ArgumentOutOfRangeException(nameof(scope), $"Unknown scope kind: {scope.Kind}"),
        };
    }

    /// <summary>Builds a prefix to match all keys for the given scope~ 🔑.</summary>
    private static string BuildScopePrefix(VariableScope scope)
    {
        return scope.Kind switch
        {
            VariableScopeKind.Global => "global.",
            VariableScopeKind.Workflow => $"workflow.{scope.WorkflowId}.",
            VariableScopeKind.Execution => $"execution.{scope.ExecutionId}.",
            _ => throw new ArgumentOutOfRangeException(nameof(scope), $"Unknown scope kind: {scope.Kind}"),
        };
    }

    /// <summary>Extracts the variable name from a full KV key given the scope prefix~ 🔑.</summary>
    private static string ExtractNameFromKey(string key, string prefix)
        => NatsKeyText.Decode(key[prefix.Length..]);

    // ── Data Helpers ──────────────────────────────────────────────────────────

    private static bool IsNotFoundOrDeleted(Exception ex)
    {
        return ex is NatsKVKeyNotFoundException or NatsKVKeyDeletedException;
    }

    private async Task<VariableEntry?> GetLatestEntryAsync(
        string key,
        VariableScope scope,
        string name,
        CancellationToken ct)
    {
        try
        {
            var entry = await _store.TryGetEntryAsync<string>(key, cancellationToken: ct).ConfigureAwait(false);

            if ((entry.Success &&  entry.Value.Operation != NatsKVOperation.Put)
                || entry.Value.Value is null
                || (entry.Success == false && IsNotFoundOrDeleted(entry.Error)))
            {
                return null;
            }

            var doc = NatsJsonHelper.Deserialize<NatsVariableDocument>(entry.Value.Value);
            return doc is null ? null : MapToEntry(doc, scope, name);
        }
        catch (NatsKVKeyNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// The keys that start with a prefix, also deleted ones. From the stream itself, because <c>GetKeysAsync</c> of the
    /// bucket reads message by message, and misses a key whose message is replaced meanwhile.
    /// </summary>
    private async Task<List<string>> GetKeysAsync(string prefix, CancellationToken ct)
    {
        var subjectPrefix = $"$KV.{_store.Bucket}.";
        var keys = new List<string>();
        while (true)
        {
            var stream = await _store.JetStreamContext.GetStreamAsync(
                $"KV_{_store.Bucket}",
                new StreamInfoRequest { SubjectsFilter = $"{subjectPrefix}{prefix}>", Offset = keys.Count },
                ct).ConfigureAwait(false);
            var page = stream.Info.State.Subjects;
            keys.AddRange((page?.Keys ?? Enumerable.Empty<string>()).Select(subject => subject[subjectPrefix.Length..]));
            if (page is null || page.Count < SubjectsPerPage)
            {
                return keys;
            }
        }
    }

    /// <summary>Loads all non-deleted historical revisions for a key~ 📜.</summary>
    private async Task<List<NatsVariableDocument>> GetAllHistoryDocsAsync(string key, CancellationToken ct)
    {
        var result = new List<NatsVariableDocument>();

        try
        {
            await foreach (var entry in _store.HistoryAsync<string>(key, cancellationToken: ct)
                               .ConfigureAwait(false))
            {
                // CopilotNote: Skip deleted/purged tombstone entries — only include Put operations~ 🗑️
                if (entry.Operation != NatsKVOperation.Put || entry.Value is null)
                {
                    continue;
                }

                var doc = NatsJsonHelper.Deserialize<NatsVariableDocument>(entry.Value);
                if (doc is not null)
                {
                    result.Add(doc);
                }
            }
        }
        catch (NatsKVKeyNotFoundException)
        {
            // Key doesn't exist yet — return empty list~ 🙈
        }

        return result;
    }

    private static VariableEntry MapToEntry(NatsVariableDocument doc, VariableScope scope, string name)
    {
        var createdAt = DateTimeOffset.TryParse(doc.CreatedAt, null,
            System.Globalization.DateTimeStyles.RoundtripKind, out var c) ? c : DateTimeOffset.UtcNow;
        var updatedAt = DateTimeOffset.TryParse(doc.UpdatedAt, null,
            System.Globalization.DateTimeStyles.RoundtripKind, out var u) ? u : DateTimeOffset.UtcNow;

        return new VariableEntry(
            Scope: scope,
            Name: name,
            Value: doc.Value,
            ValueTypeName: doc.ValueTypeName,
            Version: doc.Version,
            CreatedAt: createdAt,
            UpdatedAt: updatedAt);
    }
}


