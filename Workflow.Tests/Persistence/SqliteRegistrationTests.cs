// <copyright file="SqliteRegistrationTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Workflow.Core.Models;
using Workflow.Modules.Database.Abstractions;
using Workflow.Modules.Database.Connections;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Sqlite;
using Xunit;

/// <summary>
/// Webhook registrations and named database connections in SQLite: writes at the same time don't
/// fail. On a file database, so concurrent connections behave like production.
/// </summary>
public sealed class SqliteRegistrationTests : IAsyncLifetime
{
    private const int Rounds = 5;

    private readonly string path = Path.Combine(Path.GetTempPath(), $"registrations-{Guid.NewGuid():N}.db");
    private SqlitePersistenceProvider? provider;

    private IWebhookRegistrationRepository Webhooks => this.provider!.Webhooks!;

    private IDbConnectionRegistry Connections => this.provider!.CreateDbConnectionRegistry(new NoOpConnectionStringProtector());

    public async Task InitializeAsync()
    {
        this.provider = new SqlitePersistenceProvider($"Data Source={this.path}");
        await this.provider.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await this.provider!.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(this.path);
    }

    [Fact]
    public async Task Webhooks_registered_at_the_same_time_give_one_success_and_conflicts()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var id = $"race-{round}";
            var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
                this.Webhooks.RegisterAsync(WebhookRegistration.Create(id, Guid.NewGuid())))));

            results.Count(r => r.Success).Should().Be(1);
            results.Where(r => !r.Success).Should().OnlyContain(r => r.ErrorCode == "CONFLICT");
        }
    }

    [Fact]
    public async Task Connections_saved_at_the_same_time_leave_one_row_and_no_error()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var id = $"race-{round}";
            await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() =>
                this.Connections.UpsertAsync(new DbConnectionDescriptor(id, "sqlite", $"Data Source={i}")))));

            (await this.Connections.ListAsync()).Should().ContainSingle(c => c.Id == id);
        }
    }
}
