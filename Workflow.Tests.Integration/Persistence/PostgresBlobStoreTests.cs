// <copyright file="PostgresBlobStoreTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System.Text;
using FluentAssertions;
using Npgsql;
using Testcontainers.PostgreSql;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Postgres;
using Xunit;

/// <summary>Writing a blob in Postgres: at the same time as others, and over an existing one.</summary>
[Trait("Category", "Integration")]
public sealed class PostgresBlobStoreTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder().WithImage("postgres:15-alpine").Build();

    private PostgresPersistenceProvider _provider = null!;

    private IBlobStore Blobs => _provider.Blobs!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        _provider = new PostgresPersistenceProvider(_container.GetConnectionString());
        await _provider.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _container.DisposeAsync();
    }

    [Fact]
    public async Task First_writes_of_one_key_at_the_same_time_all_succeed_and_one_is_kept()
    {
        for (var round = 0; round < 20; round++)
        {
            var key = $"race-{round}";
            await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() => Blobs.PutAsync(key, Text($"content {i}")))));

            (await ReadAsync(key)).Should().StartWith("content ");
        }
    }

    [Fact]
    public async Task Writing_over_a_blob_changes_everything_but_when_it_was_created()
    {
        await Blobs.PutAsync("over", Text("one"), "text/plain");
        var before = await RowAsync("over");
        var etag = await Blobs.PutAsync("over", Text("longer"));
        var after = await RowAsync("over");

        (await ReadAsync("over")).Should().Be("longer");
        (after.ContentType, after.ETag, after.Size, after.CreatedAt).Should().Be((null, etag, 6L, before.CreatedAt));
        after.UpdatedAt.Should().BeAfter(before.UpdatedAt);
    }

    private static MemoryStream Text(string text) => new(Encoding.UTF8.GetBytes(text));

    private async Task<string> ReadAsync(string key)
    {
        using var reader = new StreamReader((await Blobs.GetAsync(key))!);
        return await reader.ReadToEndAsync();
    }

    private async Task<(string? ContentType, string ETag, long Size, DateTime CreatedAt, DateTime UpdatedAt)> RowAsync(string key)
    {
        await using var conn = new NpgsqlConnection(_container.GetConnectionString());
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT content_type, etag, byte_size, created_at, updated_at FROM blobs WHERE key = @key", conn);
        cmd.Parameters.AddWithValue("key", key);
        await using var row = await cmd.ExecuteReaderAsync();
        await row.ReadAsync();
        return (row.IsDBNull(0) ? null : row.GetString(0), row.GetString(1), row.GetInt64(2), row.GetDateTime(3), row.GetDateTime(4));
    }
}
