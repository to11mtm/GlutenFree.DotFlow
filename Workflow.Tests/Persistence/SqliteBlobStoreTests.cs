// <copyright file="SqliteBlobStoreTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Sqlite;
using Xunit;

/// <summary>Writing a blob in SQLite: at the same time as others, and over an existing one. On a file database.</summary>
public sealed class SqliteBlobStoreTests : IAsyncLifetime
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"blobs-{Guid.NewGuid():N}.db");
    private SqlitePersistenceProvider? provider;

    private IBlobStore Blobs => this.provider!.Blobs!;

    private string ConnectionString => $"Data Source={this.path}";

    public async Task InitializeAsync()
    {
        this.provider = new SqlitePersistenceProvider(this.ConnectionString);
        await this.provider.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await this.provider!.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(this.path);
    }

    [Fact]
    public async Task First_writes_of_one_key_at_the_same_time_all_succeed_and_one_is_kept()
    {
        for (var round = 0; round < 5; round++)
        {
            var key = $"race-{round}";
            await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() => this.Blobs.PutAsync(key, Text($"content {i}")))));

            (await this.ReadAsync(key)).Should().StartWith("content ");
        }
    }

    [Fact]
    public async Task Writing_over_a_blob_changes_everything_but_when_it_was_created()
    {
        await this.Blobs.PutAsync("over", Text("one"), "text/plain");
        var before = await this.RowAsync("over");
        var etag = await this.Blobs.PutAsync("over", Text("longer"));
        var after = await this.RowAsync("over");

        (await this.ReadAsync("over")).Should().Be("longer");
        (after.ContentType, after.ETag, after.Size, after.CreatedAt).Should().Be((null, etag, 6L, before.CreatedAt));
        string.CompareOrdinal(after.UpdatedAt, before.UpdatedAt).Should().BePositive();
    }

    private static MemoryStream Text(string text) => new(Encoding.UTF8.GetBytes(text));

    private async Task<string> ReadAsync(string key)
    {
        using var reader = new StreamReader((await this.Blobs.GetAsync(key))!);
        return await reader.ReadToEndAsync();
    }

    private async Task<(string? ContentType, string ETag, long Size, string CreatedAt, string UpdatedAt)> RowAsync(string key)
    {
        await using var conn = new SqliteConnection(this.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqliteCommand("SELECT content_type, etag, byte_size, created_at, updated_at FROM blob_store WHERE key = $key", conn);
        cmd.Parameters.AddWithValue("$key", key);
        await using var row = await cmd.ExecuteReaderAsync();
        await row.ReadAsync();
        return (row.IsDBNull(0) ? null : row.GetString(0), row.GetString(1), row.GetInt64(2), row.GetString(3), row.GetString(4));
    }
}
