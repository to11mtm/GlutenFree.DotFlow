// <copyright file="SystemStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Store;

using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Async;

/// <summary>A system that may ask for decisions.</summary>
/// <param name="Tenant">Whose.</param>
/// <param name="Name">Its name.</param>
/// <param name="Types">The types it may use; <c>null</c>: all.</param>
/// <param name="MayPublish">Whether it may publish types.</param>
/// <param name="CreatedAt">Since when.</param>
public sealed record KnownSystem(string Tenant, string Name, IReadOnlyList<string>? Types, bool MayPublish, DateTimeOffset CreatedAt)
{
    /// <summary>Says whether it may use a type.</summary>
    /// <param name="type">The type.</param>
    /// <returns>Whether it may.</returns>
    public bool MayUse(string type) => this.Types?.Contains(type, StringComparer.Ordinal) ?? true;
}

/// <summary>Keeps the systems that may ask, and the server's own keys.</summary>
/// <param name="database">The database.</param>
public sealed class SystemStore(ProcessesDatabase database)
{
    /// <summary>What every key starts with, so that it is recognized when it turns up where it doesn't belong.</summary>
    public const string KeyPrefix = "prk_";

    /// <summary>Lets a system ask. If there is one with this name, its old key stops working.</summary>
    /// <param name="tenant">Whose.</param>
    /// <param name="name">Its name.</param>
    /// <param name="types">The types it may use; <c>null</c>: all.</param>
    /// <param name="mayPublish">Whether it may publish types.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Its key. It isn't kept, so this is the only time it can be seen.</returns>
    public async Task<string> AddAsync(string tenant, string name, IReadOnlyList<string>? types, bool mayPublish, DateTimeOffset now, CancellationToken ct = default)
    {
        var key = KeyPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var row = new SystemRow { KeyHash = Hash(key), Tenant = tenant, Name = name, Types = types is null ? null : string.Join(',', types), MayPublish = mayPublish, CreatedAt = now.ToUnixTimeMilliseconds() };
        await database.WriteAsync(
            async db =>
            {
                await DisableAsync(db, tenant, name, now, ct).ConfigureAwait(false);
                return await db.InsertAsync(row, token: ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
        return key;
    }

    /// <summary>Makes sure that a system can ask with a certain key, for installations that are set up without a person.</summary>
    /// <param name="tenant">Whose.</param>
    /// <param name="name">Its name.</param>
    /// <param name="key">The key.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    /// <exception cref="ArgumentException">The key could be guessed.</exception>
    public async Task EnsureAsync(string tenant, string name, string key, DateTimeOffset now, CancellationToken ct = default)
    {
        if (!key.StartsWith(KeyPrefix, StringComparison.Ordinal) || key.Length is < 40 or > 100)
        {
            throw new ArgumentException($"The key of the system '{name}' has to begin with {KeyPrefix} and have 40 to 100 characters. Take random ones.", nameof(key));
        }

        if (await this.FindAsync(key, ct).ConfigureAwait(false) is { } known && known.Tenant == tenant && known.Name == name)
        {
            return;
        }

        var row = new SystemRow { KeyHash = Hash(key), Tenant = tenant, Name = name, CreatedAt = now.ToUnixTimeMilliseconds() };
        await database.WriteAsync(
            async db =>
            {
                await DisableAsync(db, tenant, name, now, ct).ConfigureAwait(false);
                return await db.Systems.InsertOrUpdateAsync(
                    () => new SystemRow { KeyHash = row.KeyHash, Tenant = tenant, Name = name, MayPublish = false, CreatedAt = row.CreatedAt },
                    s => new SystemRow { Name = name, DisabledAt = null },
                    ct).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>Finds the system that a key belongs to.</summary>
    /// <param name="key">The key.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The system; <c>null</c>: there is none, or it was switched off.</returns>
    public async Task<KnownSystem?> FindAsync(string key, CancellationToken ct = default)
    {
        if (!key.StartsWith(KeyPrefix, StringComparison.Ordinal) || key.Length > 100)
        {
            return null;
        }

        var hash = Hash(key);
        return await database.ReadAsync(db => db.Systems.FirstOrDefaultAsync(s => s.KeyHash == hash && s.DisabledAt == null, ct)).ConfigureAwait(false) is { } row ? Of(row) : null;
    }

    /// <summary>Switches a system off.</summary>
    /// <param name="tenant">Whose.</param>
    /// <param name="name">Its name.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether there was one.</returns>
    public Task<bool> RemoveAsync(string tenant, string name, DateTimeOffset now, CancellationToken ct = default)
        => database.WriteAsync(async db => await DisableAsync(db, tenant, name, now, ct).ConfigureAwait(false) > 0, ct);

    /// <summary>Lists the systems that may ask.</summary>
    /// <param name="tenant">Whose.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The systems by name.</returns>
    public Task<List<KnownSystem>> ListAsync(string tenant, CancellationToken ct = default) => database.ReadAsync(async db =>
        (await db.Systems.Where(s => s.Tenant == tenant && s.DisabledAt == null).OrderBy(s => s.Name).ToListAsync(ct).ConfigureAwait(false)).ConvertAll(Of));

    /// <summary>Reads the keys that the server encrypts with.</summary>
    /// <returns>The keys, as XML.</returns>
    public Task<List<string>> ServerKeysAsync() => database.ReadAsync(db => db.ServerKeys.Select(k => k.Xml).ToListAsync());

    /// <summary>Keeps a key that the server encrypts with.</summary>
    /// <param name="name">Its name.</param>
    /// <param name="xml">The key.</param>
    /// <returns>A task.</returns>
    public Task AddServerKeyAsync(string name, string xml)
        => database.WriteAsync(db => db.ServerKeys.InsertOrUpdateAsync(() => new ServerKeyRow { Name = name, Xml = xml }, k => new ServerKeyRow { Xml = xml }), CancellationToken.None);

    // The key is 32 random bytes, so nobody can guess it from its hash, and a slow hash would only slow down each call.
    private static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static KnownSystem Of(SystemRow row) => new(row.Tenant, row.Name, row.Types?.Split(',', StringSplitOptions.RemoveEmptyEntries), row.MayPublish, TaskStore.Time(row.CreatedAt));

    private static Task<int> DisableAsync(Db db, string tenant, string name, DateTimeOffset now, CancellationToken ct)
    {
        var at = now.ToUnixTimeMilliseconds();
        return db.Systems.Where(s => s.Tenant == tenant && s.Name == name && s.DisabledAt == null).Set(s => s.DisabledAt, at).UpdateAsync(ct);
    }
}
