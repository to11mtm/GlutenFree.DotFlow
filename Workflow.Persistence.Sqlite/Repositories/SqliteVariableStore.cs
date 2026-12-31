// <copyright file="SqliteVariableStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using LinqToDB.Async;

namespace Workflow.Persistence.Sqlite.Repositories;

using System.Text.Json;
using LinqToDB;
using LinqToDB.Data;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Sqlite.Data;
using Workflow.Persistence.Sqlite.Data.Entities;

/// <summary>
/// 💾 SQLite-backed implementation of <see cref="IVariableStore"/>~ ✨💖
/// </summary>
/// <remarks>
/// CopilotNote: Every call to <see cref="SetVariableAsync"/> inserts a NEW versioned row.
/// <c>null</c> value is stored as SQL NULL in the <c>value</c> column with <c>value_type = "null"</c>.
/// This is distinct from "variable not found" (which returns C# <c>null</c>)~ UwU 💡
/// </remarks>
public sealed class SqliteVariableStore : IVariableStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqliteVariableStore"/> class~ 🔌.
    /// </summary>
    /// <param name="factory">The data connection factory.</param>
    public SqliteVariableStore(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task SetVariableAsync(
        VariableScope scope,
        string name,
        object? value,
        CancellationToken ct = default)
    {
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        var (scopeKind, scopeId) = GetScopeColumns(scope);
        var now = DateTimeOffset.UtcNow.ToString("O");

        // Takes the write lock before it reads, so that of writes at the same time each gets its own version.
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        var maxVersion = await db.Variables
            .Where(v => v.ScopeKind == scopeKind && v.ScopeId == scopeId && v.Name == name)
            .MaxAsync(v => (int?)v.Version, token: ct)
            .ConfigureAwait(false);

        var nextVersion = (maxVersion ?? 0) + 1;

        var entity = new VariableEntity
        {
            ScopeKind = scopeKind,
            ScopeId = scopeId,
            Name = name,
            Value = value is not null ? JsonSerializer.Serialize(value, JsonOptions) : null,
            ValueType = value is null ? "null" : value.GetType().FullName ?? value.GetType().Name,
            Version = nextVersion,
            CreatedAt = now,
            UpdatedAt = now,
        };

        await db.InsertAsync(entity, token: ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task SetVariablesAsync(VariableScope scope, IReadOnlyDictionary<string, object?> values, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count <= 1)
        {
            foreach (var (name, value) in values)
            {
                await SetVariableAsync(scope, name, value, ct).ConfigureAwait(false);
            }

            return;
        }

        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        var (scopeKind, scopeId) = GetScopeColumns(scope);
        var now = DateTimeOffset.UtcNow.ToString("O");
        var names = values.Keys.ToArray();

        // Takes the write lock before it reads, like above.
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);

        var versions = await db.Variables
            .Where(v => v.ScopeKind == scopeKind && v.ScopeId == scopeId && names.Contains(v.Name))
            .GroupBy(v => v.Name)
            .Select(g => new { Name = g.Key, Version = g.Max(v => v.Version) })
            .ToDictionaryAsync(v => v.Name, v => v.Version, ct)
            .ConfigureAwait(false);
        var entities = values.Select(v => new VariableEntity
        {
            ScopeKind = scopeKind,
            ScopeId = scopeId,
            Name = v.Key,
            Value = v.Value is not null ? JsonSerializer.Serialize(v.Value, JsonOptions) : null,
            ValueType = v.Value is null ? "null" : v.Value.GetType().FullName ?? v.Value.GetType().Name,
            Version = versions.GetValueOrDefault(v.Key) + 1,
            CreatedAt = now,
            UpdatedAt = now,
        }).ToList();
        await db.BulkCopyAsync(new BulkCopyOptions { BulkCopyType = BulkCopyType.MultipleRows, UseParameters = true }, entities, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task ReplaceVariableAsync(VariableScope scope, string name, object? value, CancellationToken ct = default)
    {
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        var (scopeKind, scopeId) = GetScopeColumns(scope);
        var now = DateTimeOffset.UtcNow.ToString("O");
        var entity = new VariableEntity
        {
            ScopeKind = scopeKind,
            ScopeId = scopeId,
            Name = name,
            Value = value is not null ? JsonSerializer.Serialize(value, JsonOptions) : null,
            ValueType = value is null ? "null" : value.GetType().FullName ?? value.GetType().Name,
            Version = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };

        // Takes the write lock, like above.
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.Variables
            .Where(v => v.ScopeKind == scopeKind && v.ScopeId == scopeId && v.Name == name)
            .DeleteAsync(token: ct)
            .ConfigureAwait(false);
        await db.InsertAsync(entity, token: ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<VariableEntry?> GetVariableAsync(
        VariableScope scope,
        string name,
        int? version = null,
        CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var (scopeKind, scopeId) = GetScopeColumns(scope);

        VariableEntity? entity;

        if (version.HasValue)
        {
            entity = await db.Variables
                .FirstOrDefaultAsync(
                    v => v.ScopeKind == scopeKind && v.ScopeId == scopeId && v.Name == name && v.Version == version.Value,
                    token: ct)
                .ConfigureAwait(false);
        }
        else
        {
            // Of old rows with the same version (writes at the same time could give two), the later one.
            entity = await db.Variables
                .Where(v => v.ScopeKind == scopeKind && v.ScopeId == scopeId && v.Name == name)
                .OrderByDescending(v => v.Version)
                .ThenByDescending(v => v.Id)
                .FirstOrDefaultAsync(token: ct)
                .ConfigureAwait(false);
        }

        return entity is null ? null : MapToEntry(scope, entity);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<VariableEntry>> GetVariableHistoryAsync(
        VariableScope scope,
        string name,
        CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var (scopeKind, scopeId) = GetScopeColumns(scope);

        var items = await db.Variables
            .Where(v => v.ScopeKind == scopeKind && v.ScopeId == scopeId && v.Name == name)
            .OrderBy(v => v.Version)
            .ToListAsync(token: ct)
            .ConfigureAwait(false);

        return items.Select(e => MapToEntry(scope, e)).ToList();
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteVariableAsync(
        VariableScope scope,
        string name,
        CancellationToken ct = default)
    {
        await using var db = await _factory.CreateForWritingAsync(ct).ConfigureAwait(false);
        var (scopeKind, scopeId) = GetScopeColumns(scope);

        var affected = await db.Variables
            .Where(v => v.ScopeKind == scopeKind && v.ScopeId == scopeId && v.Name == name)
            .DeleteAsync(token: ct)
            .ConfigureAwait(false);

        return affected > 0;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, object?>> GetAllVariablesAsync(
        VariableScope scope,
        CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var (scopeKind, scopeId) = GetScopeColumns(scope);

        // One statement, also so that all values are from the same moment. An index has the versions.
        var latest = db.Variables
            .Where(v => v.ScopeKind == scopeKind && v.ScopeId == scopeId)
            .GroupBy(v => v.Name)
            .Select(g => new { Name = g.Key, Version = g.Max(v => v.Version) });
        var entities = await db.Variables
            .Where(v => v.ScopeKind == scopeKind && v.ScopeId == scopeId)
            .Join(latest, v => new { v.Name, v.Version }, l => new { l.Name, l.Version }, (v, _) => v)
            .OrderBy(v => v.Id)
            .ToListAsync(token: ct)
            .ConfigureAwait(false);

        // Of old rows with the same version (writes at the same time could give two), the later one.
        var result = new Dictionary<string, object?>();
        foreach (var entity in entities)
        {
            result[entity.Name] = DeserializeValue(entity);
        }

        return result;
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static (string scopeKind, string? scopeId) GetScopeColumns(VariableScope scope) =>
        scope.Kind switch
        {
            VariableScopeKind.Global => ("Global", null),
            VariableScopeKind.Workflow => ("Workflow", scope.WorkflowId?.ToString()),
            VariableScopeKind.Execution => ("Execution", scope.ExecutionId?.ToString()),
            _ => throw new ArgumentOutOfRangeException(nameof(scope), $"Unknown scope kind: {scope.Kind}~ 😿"),
        };

    private static VariableEntry MapToEntry(VariableScope scope, VariableEntity entity) =>
        new VariableEntry(
            Scope: scope,
            Name: entity.Name,
            Value: DeserializeValue(entity),
            ValueTypeName: entity.ValueType,
            Version: entity.Version,
            CreatedAt: DateTimeOffset.Parse(entity.CreatedAt, null, System.Globalization.DateTimeStyles.RoundtripKind),
            UpdatedAt: DateTimeOffset.Parse(entity.UpdatedAt, null, System.Globalization.DateTimeStyles.RoundtripKind));

    private static object? DeserializeValue(VariableEntity entity)
    {
        if (entity.Value is null)
        {
            // Explicit null value — return null but caller gets a non-null VariableEntry~ 💡
            return null;
        }

        return JsonSerializer.Deserialize<object?>(entity.Value, JsonOptions);
    }
}

