// <copyright file="SqlServerBlobStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Repositories;

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using LinqToDB;
using LinqToDB.Async;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.SqlServer.Data;
using Workflow.Persistence.SqlServer.Data.Entities;

/// <summary>
/// SQL Server-backed implementation of <see cref="IBlobStore"/>~ ✨💖
/// </summary>
/// <remarks>
/// Stores bytes in a <c>VARBINARY(MAX)</c> column. Meant for megabytes, such as compiled assemblies and streaming spill segments; the limit is 2 GB.
/// A key has up to 850 characters and doesn't end with a space, see <see cref="KeyText"/>.
/// </remarks>
public sealed class SqlServerBlobStore : IBlobStore
{
    private readonly WorkflowDataConnectionFactory _factory;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqlServerBlobStore"/> class~ 🔌.
    /// </summary>
    /// <param name="factory">The data connection factory.</param>
    public SqlServerBlobStore(WorkflowDataConnectionFactory factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    /// <inheritdoc/>
    public async Task<string> PutAsync(
        string key,
        Stream data,
        string? contentType = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(data);
        KeyText.Require(key, "blob key");

        using var ms = new MemoryStream();
        await data.CopyToAsync(ms, ct).ConfigureAwait(false);
        var bytes = ms.ToArray();
        var etag = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var size = (long)bytes.Length;
        var now = DateTimeOffset.UtcNow;

        await _factory.RunAsync(
            async db =>
            {
                // Locked against others with the same key. linq2db's InsertOrUpdateAsync isn't: two first writes of a key would both insert.
                await db.Blobs
                    .Merge("HOLDLOCK")
                    .Using(db.SelectQuery(() => new BlobEntity { Key = key, Data = bytes, ContentType = contentType, ETag = etag, ByteSize = size, CreatedAt = now, UpdatedAt = now }))
                    .OnTargetKey()
                    .InsertWhenNotMatched()
                    .UpdateWhenMatched((_, blob) => new BlobEntity
                    {
                        Data = blob.Data,
                        ContentType = blob.ContentType,
                        ETag = blob.ETag,
                        ByteSize = blob.ByteSize,
                        UpdatedAt = blob.UpdatedAt,
                    })
                    .MergeAsync(ct)
                    .ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
        return etag;
    }

    /// <inheritdoc/>
    public async Task<Stream?> GetAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (!KeyText.IsPossible(key))
        {
            return null;
        }

        var found = await _factory.RunAsync(
            db => db.Blobs
                .Where(b => b.Key == key)
                .Select(b => (byte[]?)b.Data)
                .FirstOrDefaultAsync(token: ct),
            ct).ConfigureAwait(false);
        return found is null ? null : new MemoryStream(found, writable: false);
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (!KeyText.IsPossible(key))
        {
            return false;
        }

        return await _factory.RunAsync(
            async db =>
            {
                var affected = await db.Blobs
                    .Where(b => b.Key == key)
                    .DeleteAsync(token: ct)
                    .ConfigureAwait(false);

                return affected > 0;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<bool> ExistsAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (!KeyText.IsPossible(key))
        {
            return false;
        }

        return await _factory.RunAsync(
            db => db.Blobs
                .AnyAsync(b => b.Key == key, token: ct),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<BlobInfo> ListAsync(
        string prefix,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prefix);

        var blobs = await _factory.RunAsync(
            async db =>
            {
                // Without the data, or this would load the whole store into memory.
                return await db.Blobs
                    .Where(b => b.Key.StartsWith(prefix))
                    .Select(b => new BlobInfo(b.Key, b.ByteSize, b.UpdatedAt))
                    .ToListAsync(token: ct)
                    .ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);
        foreach (var blob in blobs)
        {
            yield return blob;
        }
    }

    /// <inheritdoc/>
    public Task<string> GeneratePresignedUrlAsync(string key, TimeSpan expiry, CancellationToken ct = default)
        => throw new NotSupportedException(
            "Presigned URLs are not supported by the SQL Server blob store — there is no URL-addressable " +
            "endpoint in front of a database table. Use the S3 blob store if you need them~ 🔗");
}
