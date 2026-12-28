// <copyright file="PostgresVariableStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using LinqToDB.Async;

namespace Workflow.Persistence.Postgres.Repositories;

using System.Text.Json;
using LinqToDB;
using LinqToDB.Linq;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.Postgres.Data;
using Workflow.Persistence.Postgres.Data.Entities;

/// <summary>
/// 💾 PostgreSQL-backed implementation of <see cref="IVariableStore"/>~ ✨💖
/// </summary>
/// <remarks>
/// CopilotNote: Null value semantics — <c>null</c> value stored as SQL NULL in the <c>value</c>
/// jsonb column with <c>value_type = "null"</c>. A non-null <see cref="VariableEntry"/> with
/// <c>Value = null</c> is DISTINCT from "variable not found" (C# <c>null</c>)~ 💡
/// </remarks>
public sealed class PostgresVariableStore : IVariableStore
{
    // Postgres takes up to 65,535 parameters in a statement, and each row has three.
    private const int MaxRows = 1000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly WorkflowDataConnectionFactory _factory;
    private readonly ReadQueue<(string Kind, Guid? Id), List<VariableEntity>, IReadOnlyDictionary<string, object?>> _reads;

    /// <summary>
    /// Initializes a new instance of the <see cref="PostgresVariableStore"/> class~ 🔌.
    /// </summary>
    /// <param name="factory">The data connection factory.</param>
    public PostgresVariableStore(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _reads = new ReadQueue<(string Kind, Guid? Id), List<VariableEntity>, IReadOnlyDictionary<string, object?>>(
            ReadScopesAsync,
            ToValues,
            maxReaders: 4,
            maxKeys: 25);
    }

    /// <inheritdoc/>
    public Task SetVariableAsync(
        VariableScope scope,
        string name,
        object? value,
        CancellationToken ct = default)
        => SetVariablesAsync(scope, new Dictionary<string, object?> { [name] = value }, ct);

    /// <inheritdoc/>
    public async Task SetVariablesAsync(VariableScope scope, IReadOnlyDictionary<string, object?> values, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            return;
        }

        await using var db = _factory.Create();
        var now = DateTimeOffset.UtcNow;

        // The locks and the rows go to the server together: one round trip, and a transaction of its own.
        var statements = new List<QuerySql> { Locks(db, scope, values.Keys).ToSqlQuery() };
        statements.AddRange(values.Select(v => ToNewValue(v.Key, v.Value)).Chunk(MaxRows).Select(rows => NewVersions(db, scope, rows, now).ToSqlQuery()));
        await db.ExecuteTogetherAsync(statements, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task ReplaceVariableAsync(VariableScope scope, string name, object? value, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var (scopeKind, scopeId) = GetScopeColumns(scope);
        var now = DateTimeOffset.UtcNow;
        var (_, json, valueType) = ToNewValue(name, value);
        var entity = new VariableEntity
        {
            ScopeKind = scopeKind,
            ScopeId = scopeId,
            Name = name,
            Value = json,
            ValueType = valueType,
            Version = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };

        // Takes its turn like the other writers, so that the delete also sees the version of one that was just before it. One by one, because
        // linq2db doesn't give the SQL of a delete, and this is rare.
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        await Locks(db, scope, [name]).ToListAsync(ct).ConfigureAwait(false);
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
                .FirstOrDefaultAsync(v => v.ScopeKind == scopeKind && v.ScopeId == scopeId && v.Name == name && v.Version == version.Value, token: ct)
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
        await using var db = _factory.Create();
        var (scopeKind, scopeId) = GetScopeColumns(scope);

        var affected = await db.Variables
            .Where(v => v.ScopeKind == scopeKind && v.ScopeId == scopeId && v.Name == name)
            .DeleteAsync(token: ct)
            .ConfigureAwait(false);

        return affected > 0;
    }

    /// <inheritdoc/>
    /// <remarks>Every run reads the global variables and those of its workflow, so those of runs that start at the same time are read together.</remarks>
    public Task<IReadOnlyDictionary<string, object?>> GetAllVariablesAsync(VariableScope scope, CancellationToken ct = default)
        => _reads.ReadAsync(GetScopeColumns(scope), ct);

    // ── Helpers ──────────────────────────────────────────────────────────────

    // Writers of one variable take turns until they commit, or two of them would read the same highest version. The lock isn't on a row, because
    // there may be none yet. In the order of the locks, so that two calls with some of the same names can't block each other. Older servers take
    // the same ones.
    private static IQueryable<bool> Locks(WorkflowDataConnection db, VariableScope scope, IEnumerable<string> names)
    {
        var (scopeKind, scopeId) = GetScopeColumns(scope);
        return names.Select(name => $"variable {scopeKind} {scopeId} {name}").ToArray()
            .AsQueryable(db, values => values.Parameterize())
            .Select(name => PostgresFunctions.LockKey(name))
            .Distinct()
            .OrderBy(key => key)
            .Select(key => PostgresFunctions.LockUntilCommit(key));
    }

    // Each with the version after the highest one there is.
    private static ISelectInsertable<NewValue, VariableEntity> NewVersions(WorkflowDataConnection db, VariableScope scope, NewValue[] rows, DateTimeOffset now)
    {
        var (scopeKind, scopeId) = GetScopeColumns(scope);
        return rows
            .AsQueryable(db, values => values.Parameterize())
            .Into(db.Variables)
            .Value(v => v.ScopeKind, scopeKind)
            .Value(v => v.ScopeId, scopeId)
            .Value(v => v.Name, row => row.Name)
            .Value(v => v.Value, row => row.Value)
            .Value(v => v.ValueType, row => row.ValueType)
            .Value(v => v.Version, row =>
                (db.Variables
                    .Where(x => x.ScopeKind == scopeKind && x.ScopeId == scopeId && x.Name == row.Name)
                    .Max(x => (int?)x.Version) ?? 0) + 1)
            .Value(v => v.CreatedAt, now)
            .Value(v => v.UpdatedAt, now);
    }

    private static NewValue ToNewValue(string name, object? value) => new(
        name,
        value is null ? null : JsonSerializer.Serialize(value, JsonOptions),
        value is null ? "null" : value.GetType().FullName ?? value.GetType().Name);

    // A query for each kind of scope. One for all of them couldn't use the index well, because global variables have no scope id.
    private async Task<IReadOnlyDictionary<(string Kind, Guid? Id), List<VariableEntity>>> ReadScopesAsync(IReadOnlyList<(string Kind, Guid? Id)> scopes)
    {
        await using var db = _factory.Create();
        var found = new List<VariableEntity>();
        foreach (var scopesOfKind in scopes.GroupBy(s => s.Kind))
        {
            var kind = scopesOfKind.Key;
            var ids = scopesOfKind.Select(s => s.Id).ToArray();

            // One scope is a query that linq2db has ready. It makes one with a list anew for other ids, which takes longer than the query.
            var only = ids[0];
            var oneScope = ids.Length == 1;
            var variables = oneScope
                ? db.Variables.Where(v => v.ScopeKind == kind && v.ScopeId == only)
                : db.Variables.Where(v => v.ScopeKind == kind && ids.Contains(v.ScopeId));

            // One statement, also so that all values of a scope are from the same moment. An index has the versions.
            found.AddRange(await LatestOf(variables, oneScope).ToListAsync().ConfigureAwait(false));
        }

        return found.GroupBy(v => (v.ScopeKind, v.ScopeId)).ToDictionary(g => g.Key, g => g.ToList());
    }

    // The latest version of each.
    private static IQueryable<VariableEntity> LatestOf(IQueryable<VariableEntity> variables, bool oneScope)
    {
        if (oneScope)
        {
            var latest = variables.GroupBy(v => v.Name).Select(g => new { Name = g.Key, Version = g.Max(v => v.Version) });
            return variables.Join(latest, v => new { v.Name, v.Version }, l => new { l.Name, l.Version }, (v, _) => v).OrderBy(v => v.Id);
        }

        // They all have an id here, as there is only one global scope. Unless told so, linq2db also compares for NULL, and Postgres can't
        // use the index for that.
        var latestById = variables
            .GroupBy(v => new { Id = PostgresFunctions.NotNull(v.ScopeId), v.Name })
            .Select(g => new { g.Key.Id, g.Key.Name, Version = g.Max(v => v.Version) });
        return variables
            .Join(latestById, v => new { Id = PostgresFunctions.NotNull(v.ScopeId), v.Name, v.Version }, l => new { l.Id, l.Name, l.Version }, (v, _) => v)
            .OrderBy(v => v.Id);
    }

    // Of old rows with the same version (writes at the same time could give two), the later one.
    private static IReadOnlyDictionary<string, object?> ToValues(List<VariableEntity>? variables)
    {
        var values = new Dictionary<string, object?>();
        foreach (var variable in variables ?? new List<VariableEntity>())
        {
            values[variable.Name] = variable.Value is null ? null : JsonSerializer.Deserialize<object?>(variable.Value, JsonOptions);
        }

        return values;
    }

    private static (string scopeKind, Guid? scopeId) GetScopeColumns(VariableScope scope) =>
        scope.Kind switch
        {
            VariableScopeKind.Global => ("Global", null),
            VariableScopeKind.Workflow => ("Workflow", scope.WorkflowId),
            VariableScopeKind.Execution => ("Execution", scope.ExecutionId),
            _ => throw new ArgumentOutOfRangeException(nameof(scope), $"Unknown scope kind: {scope.Kind}~ 😿"),
        };

    private static VariableEntry MapToEntry(VariableScope scope, VariableEntity entity) =>
        new VariableEntry(
            Scope: scope,
            Name: entity.Name,
            Value: entity.Value is null ? null : JsonSerializer.Deserialize<object?>(entity.Value, JsonOptions),
            ValueTypeName: entity.ValueType,
            Version: entity.Version,
            CreatedAt: entity.CreatedAt,
            UpdatedAt: entity.UpdatedAt);

    private sealed record NewValue(string Name, string? Value, string ValueType);
}
