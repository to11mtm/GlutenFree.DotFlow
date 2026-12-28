// <copyright file="TypeCatalog.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Processes.Core;
using Processes.Store;
using Processes.Types;

/// <summary>What came of publishing a type.</summary>
/// <param name="Problems">What is wrong; only warnings when it was published.</param>
/// <param name="Version">The version; <c>null</c>: it wasn't published.</param>
/// <param name="IsNew">Whether this version is new. The same content again isn't.</param>
internal sealed record PublishResult(IReadOnlyList<TypeProblem> Problems, int? Version, bool IsNew);

/// <summary>Publishes task types and reads them. A version never changes, so once read it is kept.</summary>
internal sealed class TypeCatalog(ProcessesDatabase database)
{
    private readonly ConcurrentDictionary<(string Tenant, string Name, int Version), TaskType> read = new();

    /// <summary>Checks a type, without keeping it.</summary>
    /// <param name="source">How it is written.</param>
    /// <returns>The type, if it can be read, and what is wrong with it.</returns>
    public static (TaskType? Type, IReadOnlyList<TypeProblem> Problems) Check(TypeSource source)
    {
        try
        {
            var type = TaskType.Read(source);
            return (type, type.Check());
        }
        catch (TypeException e)
        {
            return (null, [new TypeProblem("type", e.Message)]);
        }
    }

    public async Task<PublishResult> PublishAsync(string tenant, string? name, TypeSource source, string by, DateTimeOffset now, CancellationToken ct)
    {
        var (type, problems) = Check(source);
        if (type is not null && name is not null && type.Definition.Name != name)
        {
            problems = [.. problems, new TypeProblem("type", $"It is called \"{type.Definition.Name}\", but the address says \"{name}\".")];
        }

        if (type is null || problems.Any(p => !p.IsWarning))
        {
            return new PublishResult(problems, null, false);
        }

        var parts = JsonSerializer.Serialize(new SortedDictionary<string, string>(source.Parts.ToDictionary(), StringComparer.Ordinal));
        var fingerprint = Fingerprint.Of(System.Text.Encoding.UTF8.GetBytes(source.Definition), source.Page, source.Parts);
        var (version, isNew) = await new TypeStore(database, tenant).PublishAsync(type.Definition.Name, source.Definition, source.Page, parts, fingerprint, by, now, ct);
        return new PublishResult(problems, version, isNew);
    }

    /// <summary>Gets the current version of a type.</summary>
    /// <param name="tenant">Whose.</param>
    /// <param name="name">The type.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The type and its version; <c>null</c>: there is none.</returns>
    public async Task<(TaskType Type, int Version)?> CurrentAsync(string tenant, string name, CancellationToken ct)
        => await new TypeStore(database, tenant).CurrentAsync(name, ct) is { } version && await this.GetAsync(tenant, name, version, ct) is { } type ? (type, version) : null;

    /// <summary>Gets a version of a type.</summary>
    /// <param name="tenant">Whose.</param>
    /// <param name="name">The type.</param>
    /// <param name="version">The version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The type; <c>null</c>: there is none.</returns>
    public async Task<TaskType?> GetAsync(string tenant, string name, int version, CancellationToken ct)
    {
        if (this.read.TryGetValue((tenant, name, version), out var known))
        {
            return known;
        }

        return await new TypeStore(database, tenant).ReadAsync(name, version, ct) is { } stored
            ? this.read.GetOrAdd((tenant, name, version), TaskType.Read(SourceOf(stored)))
            : null;
    }

    public static TypeSource SourceOf(StoredType stored) => new(stored.Definition, stored.Page, JsonSerializer.Deserialize<Dictionary<string, string>>(stored.Parts)!);
}
