// <copyright file="SqlServerVariableStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using LinqToDB.Async;

namespace Workflow.Persistence.SqlServer.Repositories;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.DataProvider.SqlServer;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Persistence.SqlServer.Data;
using Workflow.Persistence.SqlServer.Data.Entities;

/// <summary>
/// 💾 SQL Server-backed implementation of <see cref="IVariableStore"/>~ ✨💖
/// </summary>
/// <remarks>
/// CopilotNote: Null value semantics — <c>null</c> value stored as SQL NULL in the <c>value</c>
/// column with <c>value_type = "null"</c>. A non-null <see cref="VariableEntry"/> with
/// <c>Value = null</c> is DISTINCT from "variable not found" (C# <c>null</c>)~ 💡
/// </remarks>
public sealed class SqlServerVariableStore : IVariableStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly WorkflowDataConnectionFactory _factory;
    private readonly SharedReads<(string Kind, Guid? Id), List<VariableEntity>, IReadOnlyDictionary<string, object?>> _reads;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqlServerVariableStore"/> class~ 🔌.
    /// </summary>
    /// <param name="factory">The data connection factory.</param>
    public SqlServerVariableStore(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _reads = new SharedReads<(string Kind, Guid? Id), List<VariableEntity>, IReadOnlyDictionary<string, object?>>(ReadScopesAsync, ToValues);
    }

    /// <inheritdoc/>
    public async Task SetVariableAsync(
        VariableScope scope,
        string name,
        object? value,
        CancellationToken ct = default)
    {
        KeyText.Require(name, "variable name");
        await _factory.RunAsync(
            async db =>
            {
                var (scopeKind, scopeId) = GetScopeColumns(scope);
                var now = DateTimeOffset.UtcNow;
                var jsonValue = value is not null ? JsonSerializer.Serialize(value, JsonOptions) : null;
                var valueType = value is null ? "null" : value.GetType().FullName ?? value.GetType().Name;

                // Writers of one variable take turns, or two of them would read the same highest version.
                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
                await LockAsync(db, scopeKind, scopeId, new[] { name }, ct).ConfigureAwait(false);
                await db.Variables
                    .Value(v => v.ScopeKind, scopeKind)
                    .Value(v => v.ScopeId, scopeId)
                    .Value(v => v.Name, name)
                    .Value(v => v.Value, jsonValue)
                    .Value(v => v.ValueType, valueType)
                    .Value(v => v.Version, () =>
                        (db.Variables
                            .Where(x => x.ScopeKind == scopeKind
                                        && x.ScopeId == scopeId
                                        && x.Name == name)
                            .Max(x => (int?)x.Version) ?? 0) + 1)
                    .Value(v => v.CreatedAt, now)
                    .Value(v => v.UpdatedAt, now)
                    .InsertAsync(ct)
                    .ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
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

        foreach (var name in values.Keys)
        {
            KeyText.Require(name, "variable name");
        }

        await _factory.RunAsync(
            async db =>
            {
                var (scopeKind, scopeId) = GetScopeColumns(scope);
                var now = DateTimeOffset.UtcNow;
                var names = values.Keys.ToArray();

                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
                await LockAsync(db, scopeKind, scopeId, names, ct).ConfigureAwait(false);

                // In parts, because a statement can have 2,100 parameters.
                var versions = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var part in names.Chunk(1000))
                {
                    foreach (var latest in await db.Variables
                        .Where(v => v.ScopeKind == scopeKind && v.ScopeId == scopeId && part.Contains(v.Name))
                        .GroupBy(v => v.Name)
                        .Select(g => new { Name = g.Key, Version = g.Max(v => v.Version) })
                        .ToListAsync(ct)
                        .ConfigureAwait(false))
                    {
                        versions[latest.Name] = latest.Version;
                    }
                }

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
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task ReplaceVariableAsync(VariableScope scope, string name, object? value, CancellationToken ct = default)
    {
        KeyText.Require(name, "variable name");
        await _factory.RunAsync(
            async db =>
            {
                var (scopeKind, scopeId) = GetScopeColumns(scope);
                var now = DateTimeOffset.UtcNow;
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

                // Takes its turn like the other writers, so that the delete also sees the version of one that was just before it.
                await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
                await LockAsync(db, scopeKind, scopeId, new[] { name }, ct).ConfigureAwait(false);
                await db.Variables
                    .Where(v => v.ScopeKind == scopeKind && v.ScopeId == scopeId && v.Name == name)
                    .DeleteAsync(token: ct)
                    .ConfigureAwait(false);
                await db.InsertAsync(entity, token: ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<VariableEntry?> GetVariableAsync(
        VariableScope scope,
        string name,
        int? version = null,
        CancellationToken ct = default)
    {
        if (!KeyText.IsPossible(name))
        {
            return null;
        }

        return await _factory.RunAsync(
            async db =>
            {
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
                    entity = await db.Variables
                        .Where(v => v.ScopeKind == scopeKind && v.ScopeId == scopeId && v.Name == name)
                        .OrderByDescending(v => v.Version)
                        .FirstOrDefaultAsync(token: ct)
                        .ConfigureAwait(false);
                }

                return entity is null ? null : MapToEntry(scope, entity);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<VariableEntry>> GetVariableHistoryAsync(
        VariableScope scope,
        string name,
        CancellationToken ct = default)
    {
        if (!KeyText.IsPossible(name))
        {
            return Array.Empty<VariableEntry>();
        }

        return await _factory.RunAsync(
            async db =>
            {
                var (scopeKind, scopeId) = GetScopeColumns(scope);

                var items = await db.Variables
                    .Where(v => v.ScopeKind == scopeKind && v.ScopeId == scopeId && v.Name == name)
                    .OrderBy(v => v.Version)
                    .ToListAsync(token: ct)
                    .ConfigureAwait(false);

                return items.Select(e => MapToEntry(scope, e)).ToList();
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteVariableAsync(
        VariableScope scope,
        string name,
        CancellationToken ct = default)
    {
        if (!KeyText.IsPossible(name))
        {
            return false;
        }

        return await _factory.RunAsync(
            async db =>
            {
                var (scopeKind, scopeId) = GetScopeColumns(scope);

                var affected = await db.Variables
                    .Where(v => v.ScopeKind == scopeKind && v.ScopeId == scopeId && v.Name == name)
                    .DeleteAsync(token: ct)
                    .ConfigureAwait(false);

                return affected > 0;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Every run reads the global variables and those of its workflow, so those of runs that start at the same time are read together.</remarks>
    public Task<IReadOnlyDictionary<string, object?>> GetAllVariablesAsync(VariableScope scope, CancellationToken ct = default)
        => _reads.ReadAsync(GetScopeColumns(scope), ct);

    // ── Helpers ──────────────────────────────────────────────────────────────

    // A query for each kind of scope. One for all of them couldn't use the index well, because global variables have no scope id.
    private Task<IReadOnlyDictionary<(string Kind, Guid? Id), List<VariableEntity>>> ReadScopesAsync(IReadOnlyList<(string Kind, Guid? Id)> scopes, bool wait)
        => _factory.RunAsync<IReadOnlyDictionary<(string Kind, Guid? Id), List<VariableEntity>>>(
            async db =>
            {
                // Looked up by the scope: a scan of a small table would meet the locks of all others.
                var all = db.Variables.AsSqlServer().WithForceSeek();
                all = wait ? all : all.WithNoWait();
                var found = new List<VariableEntity>();
                foreach (var scopesOfKind in scopes.GroupBy(s => s.Kind))
                {
                    var kind = scopesOfKind.Key;
                    var ids = scopesOfKind.Where(s => s.Id is not null).Select(s => s.Id!.Value).ToArray();
                    var wanted = JsonSerializer.Serialize(ids);
                    var variables = ids.Length == 0
                        ? all.Where(v => v.ScopeKind == kind && v.ScopeId == null)
                        : all.Where(v => v.ScopeKind == kind && SqlServerFunctions.IsOneOf(v.ScopeId, wanted));
                    found.AddRange(await ReadLatestAsync(variables, ids.Length == 0).ConfigureAwait(false));
                }

                return found.GroupBy(v => (v.ScopeKind, v.ScopeId)).ToDictionary(g => g.Key, g => g.ToList());
            },
            CancellationToken.None);

    // The latest version of each. The query finds the versions first and then their rows. Without READ_COMMITTED_SNAPSHOT, a variable can be replaced in
    // between: its version is gone then, and there is another. That it was found once and has no row shows it, and it is read again.
    private static async Task<List<VariableEntity>> ReadLatestAsync(IQueryable<VariableEntity> variables, bool withoutId)
    {
        while (true)
        {
            var latest = await LatestOf(variables, withoutId).ToListAsync().ConfigureAwait(false);
            if (!latest.Contains(null))
            {
                return latest!;
            }
        }
    }

    // Null for a version whose row is gone.
    private static IQueryable<VariableEntity?> LatestOf(IQueryable<VariableEntity> variables, bool withoutId)
    {
        if (withoutId)
        {
            // Only the name tells them apart: comparing the ids would find nothing, as they are NULL.
            var latest = variables.GroupBy(v => v.Name).Select(g => new { Name = g.Key, Version = g.Max(v => v.Version) });
            return latest.LeftJoin(variables, (l, v) => l.Name == v.Name && l.Version == v.Version, (_, v) => (VariableEntity?)v);
        }

        // They all have one here. Unless told so, linq2db also compares for NULL, which gets in the way of the index.
        var latestById = variables
            .GroupBy(v => new { Id = SqlServerFunctions.NotNull(v.ScopeId), v.Name })
            .Select(g => new { g.Key.Id, g.Key.Name, Version = g.Max(v => v.Version) });
        return latestById.LeftJoin(
            variables,
            (l, v) => l.Id == SqlServerFunctions.NotNull(v.ScopeId) && l.Name == v.Name && l.Version == v.Version,
            (_, v) => (VariableEntity?)v);
    }

    private static IReadOnlyDictionary<string, object?> ToValues(List<VariableEntity>? variables)
        => (variables ?? new List<VariableEntity>()).ToDictionary(
            v => v.Name,
            v => v.Value is null ? null : JsonSerializer.Deserialize<object?>(v.Value, JsonOptions));

    // Locks variables until the end of the transaction, also those that have no row yet. In the order of the locks, so that two calls with
    // some of the same names can't block each other for good. SQL, because these locks are taken by a procedure, and one round trip is
    // enough for any number of them. The names are hashed: the procedure would cut them off at 255 characters.
    private static Task LockAsync(WorkflowDataConnection db, string scopeKind, Guid? scopeId, IEnumerable<string> names, CancellationToken ct)
    {
        var locks = names
            .Select(name => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"variable {scopeKind} {scopeId} {name}"))))
            .Order(StringComparer.Ordinal);
        return db.ExecuteAsync(
            """
            DECLARE @lock NVARCHAR(255), @result INT;
            DECLARE locks CURSOR LOCAL FAST_FORWARD FOR SELECT [value] FROM OPENJSON(@locks) ORDER BY CAST([key] AS INT);
            OPEN locks;
            FETCH NEXT FROM locks INTO @lock;
            WHILE @@FETCH_STATUS = 0
            BEGIN
                EXEC @result = sp_getapplock @Resource = @lock, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = -1;
                IF @result < 0 THROW 50000, 'The lock for a variable could not be taken.', 1;
                FETCH NEXT FROM locks INTO @lock;
            END
            """,
            ct,
            new DataParameter("locks", JsonSerializer.Serialize(locks), DataType.NVarChar));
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
}
