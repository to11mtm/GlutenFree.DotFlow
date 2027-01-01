// <copyright file="NatsWorkflowRepository.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Nats.Repositories;

using System.Globalization;
using NATS.Client.JetStream.Models;
using NATS.Client.KeyValueStore;
using Workflow.Core.Models;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Nats.Internal;

/// <summary>
/// 📋 NATS KV-backed implementation of <see cref="IWorkflowRepository"/>~ ✨💖
/// </summary>
/// <remarks>
/// Everything is in the <c>WF_WORKFLOWS</c> bucket:
/// <list type="bullet">
///   <item><c>{workflowId}</c>: a <see cref="NatsWorkflowDocument"/>, which holds the <b>current</b> revision in full.</item>
///   <item><c>{workflowId}.rev.{lineage}.{n}</c>: an <b>earlier</b> revision, a <see cref="NatsWorkflowRevisionDocument"/>.</item>
/// </list>
/// <para>
/// <b>A save is two writes, in this order:</b> copy the current revision to its own key, then replace the workflow
/// document if nobody else has. The second write is the save. A crash between them leaves a copy of a revision that is
/// still current; reads don't use it and the next save finds it there. The other order would leave a revision that was
/// never saved, or lose one. So this needs no atomic batch (NATS server 2.12).
/// </para>
/// <para>
/// Every change of the workflow document is conditional, also delete and restore: an unconditional write would undo a
/// save made since the read. KV history isn't used, because it keeps at most 64 entries.
/// </para>
/// <para><c>GetAllAsync</c> / <c>SearchAsync</c> are in-memory scans (NATS KV has no server-side filter on values).</para>
/// </remarks>
public sealed class NatsWorkflowRepository : IWorkflowRepository
{
    /// <summary>NATS KV bucket name for workflow documents~ 🗃️.</summary>
    public const string BucketName = "WF_WORKFLOWS";

    /// <summary>The lineage in the revision keys of workflows from before revisions existed.</summary>
    private const string NoLineage = "0";

    private readonly INatsKVStore _store;

    /// <summary>
    /// Initializes a new instance of the <see cref="NatsWorkflowRepository"/> class~ 🔌.
    /// </summary>
    /// <param name="store">The pre-initialised NATS KV store for workflows.</param>
    public NatsWorkflowRepository(INatsKVStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <inheritdoc/>
    public bool SupportsRevisions => true;

    /// <inheritdoc/>
    public async Task<Guid> CreateAsync(WorkflowDefinition definition, ChangeContext? change, CancellationToken ct = default)
    {
        var id = definition.Id == Guid.Empty ? Guid.NewGuid() : definition.Id;
        var now = DateTimeOffset.UtcNow.ToString("O");

        var doc = new NatsWorkflowDocument(
            Definition: definition with { Id = id, Revision = null },
            IsActive: true,
            CreatedAt: now,
            UpdatedAt: now,
            Revision: 1,
            SavedAt: now,
            SavedBy: change?.Actor,
            Lineage: Guid.NewGuid().ToString("N"));

        // Not a plain put: that would replace an existing workflow and with it the way to its revisions.
        if (!await TryCreateAsync(id.ToString(), NatsJsonHelper.Serialize(doc), ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Workflow {id} already exists.");
        }

        return id;
    }

    /// <inheritdoc/>
    public async Task<WorkflowDefinition> UpdateAsync(Guid id, WorkflowDefinition definition, ChangeContext? change, CancellationToken ct = default)
    {
        var key = id.ToString();
        (string? Lineage, string Key)? copied = null;

        // Each turn that fails means that another change went through, so this ends.
        while (true)
        {
            var entry = await GetEntryAsync(key, ct).ConfigureAwait(false);
            if (copied is { } copy && (entry is null || entry.Document.Lineage != copy.Lineage))
            {
                // Purged since the last turn, and the purge may have been before the copy.
                await PurgeKeysAsync(copy.Key, ct).ConfigureAwait(false);
            }

            if (entry is not { Document: { IsActive: true } existing })
            {
                throw new InvalidOperationException($"Workflow {id} not found or is soft-deleted~ 😿");
            }

            var current = RevisionOf(existing);
            if (definition.Revision is { } expected && expected != current)
            {
                throw new WorkflowRevisionConflictException(id, expected, current);
            }

            copied = (existing.Lineage, await KeepRevisionAsync(id, existing, ct).ConfigureAwait(false));

            var now = DateTimeOffset.UtcNow.ToString("O");
            var updated = existing with
            {
                Definition = definition with { Id = id, Revision = null },
                UpdatedAt = now,
                Revision = current + 1,
                SavedAt = now,
                SavedBy = change?.Actor,
            };

            if (await TryReplaceAsync(key, updated, entry.Sequence, ct).ConfigureAwait(false))
            {
                return EnrichDefinition(updated);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<WorkflowDefinition?> GetRevisionAsync(Guid id, int revision, CancellationToken ct = default)
    {
        // The document decides which revisions exist, so nothing a crash left behind is ever shown.
        var doc = await GetDocumentAsync(id.ToString(), ct).ConfigureAwait(false);
        var kept = doc is null ? null : await LoadRevisionAsync(id, doc, revision, ct).ConfigureAwait(false);
        return kept is null
            ? null
            : kept.Definition with
            {
                CreatedAt = ParseTimestamp(doc!.CreatedAt),
                UpdatedAt = ParseTimestamp(kept.SavedAt),
                Revision = revision,
            };
    }

    /// <inheritdoc/>
    public async Task<PagedResult<WorkflowRevisionInfo>> ListRevisionsAsync(Guid id, Pagination pagination, CancellationToken ct = default)
    {
        var items = new List<WorkflowRevisionInfo>();
        var doc = await GetDocumentAsync(id.ToString(), ct).ConfigureAwait(false);
        var total = doc is null ? 0 : RevisionOf(doc);

        var newest = total - pagination.Skip;
        for (var n = newest; n >= 1 && n > newest - pagination.PageSize; n--)
        {
            // Null only if the workflow is purged while this runs.
            if (await LoadRevisionAsync(id, doc!, n, ct).ConfigureAwait(false) is { } kept)
            {
                items.Add(new WorkflowRevisionInfo(n, kept.Definition.Version.ToString(), ParseTimestamp(kept.SavedAt), kept.SavedBy));
            }
        }

        return new PagedResult<WorkflowRevisionInfo>(items, total, pagination.Page, pagination.PageSize);
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(Guid id, ChangeContext? change, CancellationToken ct = default)
        => await SetActiveAsync(id, active: false, ct).ConfigureAwait(false);

    /// <inheritdoc/>
    public async Task<bool> PurgeAsync(Guid id, ChangeContext? change, CancellationToken ct = default)
    {
        var existing = await GetDocumentAsync(id.ToString(), ct).ConfigureAwait(false);

        if (existing is not null)
        {
            // CopilotNote: NATS KV PurgeAsync removes all revisions and creates a purge tombstone~
            await _store.PurgeAsync(id.ToString(), cancellationToken: ct).ConfigureAwait(false);
        }

        // After the workflow: without it no revision can be read, and a save in flight fails and removes its own copy.
        // Also when the workflow is already gone, to finish a purge that was interrupted here.
        var removed = await PurgeKeysAsync($"{id}.rev.>", ct).ConfigureAwait(false);

        return existing is not null || removed > 0;
    }

    /// <inheritdoc/>
    public async Task<bool> RestoreAsync(Guid id, ChangeContext? change, CancellationToken ct = default)
        => await SetActiveAsync(id, active: true, ct).ConfigureAwait(false);

    /// <inheritdoc/>
    public async Task<WorkflowDefinition?> GetByIdAsync(Guid id, CancellationToken ct = default)
        => await GetByIdAsync(id, includeDeleted: false, ct).ConfigureAwait(false);

    /// <inheritdoc/>
    public async Task<WorkflowDefinition?> GetByIdAsync(Guid id, bool includeDeleted, CancellationToken ct = default)
    {
        var doc = await GetDocumentAsync(id.ToString(), ct).ConfigureAwait(false);

        if (doc is null)
        {
            return null;
        }

        if (!includeDeleted && !doc.IsActive)
        {
            return null;
        }

        return EnrichDefinition(doc);
    }

    /// <inheritdoc/>
    public async Task<PagedResult<WorkflowDefinition>> GetAllAsync(
        WorkflowFilter filter,
        Pagination pagination,
        CancellationToken ct = default)
    {
        var all = await LoadAllDocumentsAsync(ct).ConfigureAwait(false);

        // Apply filter in memory (NATS KV has no server-side query)
        var filtered = all.AsEnumerable();

        if (filter.IsActive.HasValue)
        {
            filtered = filtered.Where(d => d.IsActive == filter.IsActive.Value);
        }

        if (filter.MessageSource is { } source)
        {
            filtered = filtered.Where(d => MessageTrigger.SourceOf(d.Definition) == source);
        }

        if (!string.IsNullOrWhiteSpace(filter.NameContains))
        {
            var lower = filter.NameContains.ToLowerInvariant();
            filtered = filtered.Where(d => d.Definition.Name.ToLowerInvariant().Contains(lower));
        }

        if (filter.Tags is { Length: > 0 })
        {
            foreach (var tag in filter.Tags)
            {
                var t = tag;
                filtered = filtered.Where(d =>
                    d.Definition.Tags.HasValue && d.Definition.Tags.Value.Contains(t));
            }
        }

        if (filter.CreatedAfter.HasValue)
        {
            var after = filter.CreatedAfter.Value;
            filtered = filtered.Where(d =>
                DateTimeOffset.TryParse(d.CreatedAt, out var dt) && dt >= after);
        }

        if (filter.CreatedBefore.HasValue)
        {
            var before = filter.CreatedBefore.Value;
            filtered = filtered.Where(d =>
                DateTimeOffset.TryParse(d.CreatedAt, out var dt) && dt <= before);
        }

        var list = filtered
            .OrderBy(d => d.CreatedAt)
            .Select(EnrichDefinition)
            .ToList();

        var totalCount = list.Count;
        var paged = list
            .Skip(pagination.Skip)
            .Take(pagination.PageSize)
            .ToList();

        return new PagedResult<WorkflowDefinition>(paged, totalCount, pagination.Page, pagination.PageSize);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WorkflowDefinition>> SearchAsync(string query, CancellationToken ct = default)
    {
        var all = await LoadAllDocumentsAsync(ct).ConfigureAwait(false);
        var lower = query.ToLowerInvariant();

        return all
            .Where(d => d.IsActive &&
                (d.Definition.Name.ToLowerInvariant().Contains(lower) ||
                 (d.Definition.Description?.ToLowerInvariant().Contains(lower) == true)))
            .Select(EnrichDefinition)
            .ToList();
    }

    /// <inheritdoc/>
    public async Task<bool> ExistsAsync(Guid id, CancellationToken ct = default)
    {
        var doc = await GetDocumentAsync(id.ToString(), ct).ConfigureAwait(false);
        return doc is { IsActive: true };
    }

    // ── Private Helpers ───────────────────────────────────────────────────────

    private static int RevisionOf(NatsWorkflowDocument doc) => doc.Revision ?? 1;

    private static string SavedAtOf(NatsWorkflowDocument doc) => doc.SavedAt ?? doc.UpdatedAt;

    private static string RevisionKey(Guid id, NatsWorkflowDocument doc, int revision)
        => string.Create(CultureInfo.InvariantCulture, $"{id}.rev.{doc.Lineage ?? NoLineage}.{revision}");

    private static DateTimeOffset ParseTimestamp(string value)
        => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    /// <summary>Soft-deletes or restores. The revision, and when and by whom it was saved, stay as they are.</summary>
    private async Task<bool> SetActiveAsync(Guid id, bool active, CancellationToken ct)
    {
        while (true)
        {
            var entry = await GetEntryAsync(id.ToString(), ct).ConfigureAwait(false);
            if (entry is null || entry.Document.IsActive == active)
            {
                return false;
            }

            var changed = entry.Document with
            {
                IsActive = active,
                SavedAt = SavedAtOf(entry.Document),
                UpdatedAt = DateTimeOffset.UtcNow.ToString("O"),
            };
            if (await TryReplaceAsync(id.ToString(), changed, entry.Sequence, ct).ConfigureAwait(false))
            {
                return true;
            }
        }
    }

    /// <summary>Copies the current revision to its own key, unless an earlier or parallel save already did. Returns the key.</summary>
    private async Task<string> KeepRevisionAsync(Guid id, NatsWorkflowDocument doc, CancellationToken ct)
    {
        var key = RevisionKey(id, doc, RevisionOf(doc));
        var kept = new NatsWorkflowRevisionDocument(doc.Definition, SavedAtOf(doc), doc.SavedBy);
        if (await TryCreateAsync(key, NatsJsonHelper.Serialize(kept), ct).ConfigureAwait(false))
        {
            return key;
        }

        // Compared by time and not by content: the order of a HashMap in the JSON differs between processes.
        var there = await GetValueAsync(key, ct).ConfigureAwait(false);
        if (there is { } entry && NatsJsonHelper.Deserialize<NatsWorkflowRevisionDocument>(entry.Json)?.SavedAt != kept.SavedAt)
        {
            throw new InvalidOperationException(
                $"Can't save workflow {id}: its revision {RevisionOf(doc)} can't be kept, because the key '{key}' holds something else.");
        }

        return key;
    }

    /// <summary>Loads a revision that <paramref name="doc"/> says exists: the current one from it, others from their key.</summary>
    private async Task<NatsWorkflowRevisionDocument?> LoadRevisionAsync(Guid id, NatsWorkflowDocument doc, int revision, CancellationToken ct)
    {
        var current = RevisionOf(doc);
        if (revision < 1 || revision > current)
        {
            return null;
        }

        if (revision == current)
        {
            return new NatsWorkflowRevisionDocument(doc.Definition, SavedAtOf(doc), doc.SavedBy);
        }

        var value = await GetValueAsync(RevisionKey(id, doc, revision), ct).ConfigureAwait(false);
        return value is null ? null : NatsJsonHelper.Deserialize<NatsWorkflowRevisionDocument>(value.Value.Json);
    }

    /// <summary>Creates a key. False if it exists.</summary>
    private async Task<bool> TryCreateAsync(string key, string json, CancellationToken ct)
    {
        var result = await _store.TryCreateAsync(key, json, cancellationToken: ct).ConfigureAwait(false);
        return result.Success
            || (result.Error is NatsKVCreateException or NatsKVWrongLastRevisionException ? false : throw result.Error);
    }

    /// <summary>Replaces a workflow document if it is still the one that was read. False if it isn't.</summary>
    private async Task<bool> TryReplaceAsync(string key, NatsWorkflowDocument doc, ulong sequence, CancellationToken ct)
    {
        var result = await _store.TryUpdateAsync(key, NatsJsonHelper.Serialize(doc), sequence, cancellationToken: ct).ConfigureAwait(false);
        return result.Success
            || (result.Error is NatsKVWrongLastRevisionException ? false : throw result.Error);
    }

    /// <summary>Removes the matching keys in one step and without leaving markers. Returns how many there were.</summary>
    private async Task<long> PurgeKeysAsync(string keys, CancellationToken ct)
    {
        var response = await _store.JetStreamContext.PurgeStreamAsync(
            $"KV_{_store.Bucket}",
            new StreamPurgeRequest { Filter = $"$KV.{_store.Bucket}.{keys}" },
            ct).ConfigureAwait(false);
        return response.Purged;
    }

    /// <summary>Reads a key. Null if it doesn't exist or is deleted.</summary>
    private async Task<(string Json, ulong Sequence)?> GetValueAsync(string key, CancellationToken ct)
    {
        var result = await _store.TryGetEntryAsync<string>(key, cancellationToken: ct).ConfigureAwait(false);
        if (!result.Success)
        {
            return result.Error is NatsKVKeyNotFoundException or NatsKVKeyDeletedException ? null : throw result.Error;
        }

        return result.Value is { Operation: NatsKVOperation.Put, Value: { } json } ? (json, result.Value.Revision) : null;
    }

    /// <summary>Loads a workflow document with the sequence a conditional write needs~ 🔍.</summary>
    private async Task<Entry?> GetEntryAsync(string key, CancellationToken ct)
        => await GetValueAsync(key, ct).ConfigureAwait(false) is { } value
            && NatsJsonHelper.Deserialize<NatsWorkflowDocument>(value.Json) is { } doc
            ? new Entry(doc, value.Sequence)
            : null;

    private async Task<NatsWorkflowDocument?> GetDocumentAsync(string key, CancellationToken ct)
        => (await GetEntryAsync(key, ct).ConfigureAwait(false))?.Document;

    /// <summary>Loads all workflow documents from the KV bucket~ 📦.</summary>
    private async Task<List<NatsWorkflowDocument>> LoadAllDocumentsAsync(CancellationToken ct)
    {
        var result = new List<NatsWorkflowDocument>();

        // "*" is one token, so the server leaves out the revision keys: those have dots.
        await foreach (var key in _store.GetKeysAsync(new[] { "*" }, cancellationToken: ct).ConfigureAwait(false))
        {
            var doc = await GetDocumentAsync(key, ct).ConfigureAwait(false);
            if (doc is not null)
            {
                result.Add(doc);
            }
        }

        return result;
    }

    /// <summary>Enriches the definition with timestamps from the document~ 💖.</summary>
    private static WorkflowDefinition EnrichDefinition(NatsWorkflowDocument doc)
    {
        var createdAt = DateTimeOffset.TryParse(doc.CreatedAt, null,
            System.Globalization.DateTimeStyles.RoundtripKind, out var c) ? c : DateTimeOffset.UtcNow;
        var updatedAt = DateTimeOffset.TryParse(doc.UpdatedAt, null,
            System.Globalization.DateTimeStyles.RoundtripKind, out var u) ? u : DateTimeOffset.UtcNow;

        return doc.Definition with { CreatedAt = createdAt, UpdatedAt = updatedAt, Revision = RevisionOf(doc) };
    }

    private sealed record Entry(NatsWorkflowDocument Document, ulong Sequence);
}

