// <copyright file="ProcessesDatabase.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Store;

using System.Collections.Concurrent;
using System.Data;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentMigrator.Runner;
using LinqToDB;
using LinqToDB.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Processes.Store.Migrations;

/// <summary>
/// A Postgres or SQLite database. This is the only place that knows which one it is.
/// </summary>
/// <remarks>
/// SQLite lets one write at a time for the whole file, and writers that collide wait long. So writers of one process queue up here instead,
/// and readers don't wait for them (write-ahead logging). It is meant for one server; several need Postgres.
/// </remarks>
public sealed class ProcessesDatabase
{
    private const long MigrationLock = 0x50726F6365737365; // "Processe"
    private const int MostTries = 5;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Writers = new(StringComparer.OrdinalIgnoreCase);

    private readonly string connectionString;
    private readonly DataOptions options;
    private readonly SemaphoreSlim? writer;

    private ProcessesDatabase(string connectionString, DataOptions options, SemaphoreSlim? writer)
    {
        this.connectionString = connectionString;
        this.options = options;
        this.writer = writer;
    }

    /// <summary>Gets a value indicating whether several servers can use it.</summary>
    public bool ForSeveralServers => this.writer is null;

    /// <summary>Uses Postgres.</summary>
    /// <param name="connectionString">Where it is.</param>
    /// <returns>The database.</returns>
    public static ProcessesDatabase Postgres(string connectionString) => new(connectionString, new DataOptions().UsePostgreSQL(connectionString), null);

    /// <summary>Uses a SQLite file.</summary>
    /// <param name="path">The file. It is made when it isn't there.</param>
    /// <returns>The database.</returns>
    public static ProcessesDatabase Sqlite(string path)
    {
        var file = Path.GetFullPath(path);
        var connectionString = new SqliteConnectionStringBuilder { DataSource = file, ForeignKeys = false }.ConnectionString;
        return new(connectionString, new DataOptions().UseSQLite(connectionString), Writers.GetOrAdd(file, _ => new SemaphoreSlim(1, 1)));
    }

    /// <summary>Makes the tables, or brings them up to date. Several servers can do it at the same time.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task MigrateAsync(CancellationToken ct = default)
    {
        if (this.writer is not null)
        {
            await this.writer.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var sqlite = new SqliteConnection(this.connectionString);
                await sqlite.OpenAsync(ct).ConfigureAwait(false);
                using var command = sqlite.CreateCommand();
                command.CommandText = "PRAGMA journal_mode=WAL;";
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                this.Migrate(r => r.AddSQLite());
            }
            finally
            {
                this.writer.Release();
            }

            return;
        }

        // Unpooled, so that closing it frees the lock, also when this process dies.
        await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(this.connectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var acquire = new NpgsqlCommand("SELECT pg_advisory_lock($1)", connection) { CommandTimeout = 0, Parameters = { new() { Value = MigrationLock } } };
        await acquire.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        this.Migrate(r => r.AddPostgres());
    }

    /// <summary>For tests: the same database, with somebody who sees every command.</summary>
    internal ProcessesDatabase Watched(LinqToDB.Interceptors.ICommandInterceptor watcher) => new(this.connectionString, this.options.UseInterceptor(watcher), this.writer);

    internal async Task<T> ReadAsync<T>(Func<Db, Task<T>> read)
    {
        await using var db = new Db(this.options);
        return await read(db).ConfigureAwait(false);
    }

    /// <summary>Runs something in a transaction. It is kept unless it throws or gives up; a clash with another server is tried again.</summary>
    /// <typeparam name="T">What it returns.</typeparam>
    /// <param name="write">What to do. It can run more than once.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What it returned.</returns>
    internal async Task<T> WriteAsync<T>(Func<Db, Task<T>> write, CancellationToken ct)
    {
        for (var tries = 1; ; tries++)
        {
            if (this.writer is not null)
            {
                await this.writer.WaitAsync(ct).ConfigureAwait(false);
            }

            try
            {
                await using var db = new Db(this.options);

                // On SQLite this takes the write lock at once (BEGIN IMMEDIATE), so nothing that was read can be old when it writes.
                await using var transaction = await db.BeginTransactionAsync(this.writer is null ? IsolationLevel.ReadCommitted : IsolationLevel.Serializable, ct).ConfigureAwait(false);
                var result = await write(db).ConfigureAwait(false);
                if (!db.GaveUp)
                {
                    await transaction.CommitAsync(ct).ConfigureAwait(false);
                }

                return result;
            }
            catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure && tries < MostTries)
            {
                // The transaction is undone. Again, from the start.
            }
            finally
            {
                this.writer?.Release();
            }
        }
    }

    /// <summary>For tests: a database as an older version left it.</summary>
    internal void MigrateTo(long version) => this.Migrate(r => _ = this.writer is null ? r.AddPostgres() : r.AddSQLite(), version);

    private void Migrate(Action<IMigrationRunnerBuilder> kind, long? version = null)
    {
        using var services = new ServiceCollection()
            .AddFluentMigratorCore()
            .ConfigureRunner(r =>
            {
                kind(r);
                r.WithGlobalConnectionString(this.connectionString).ScanIn(typeof(Migration_001_Tasks).Assembly).For.Migrations();
            })
            .BuildServiceProvider();
        using var scope = services.CreateScope();
        var runner = scope.ServiceProvider.GetRequiredService<IMigrationRunner>();
        if (version is { } to)
        {
            runner.MigrateDown(to);
            return;
        }

        runner.MigrateUp();
    }
}

/// <summary>A connection with the tables.</summary>
internal sealed class Db(DataOptions options) : DataConnection(options)
{
    public ITable<EventRow> Events => this.GetTable<EventRow>();

    public ITable<TaskRow> Tasks => this.GetTable<TaskRow>();

    public ITable<ContentRow> Content => this.GetTable<ContentRow>();

    public ITable<TaskPersonRow> People => this.GetTable<TaskPersonRow>();

    public ITable<KeyRow> Keys => this.GetTable<KeyRow>();

    public ITable<SubjectRow> Subjects => this.GetTable<SubjectRow>();

    public ITable<TypeRow> Types => this.GetTable<TypeRow>();

    public ITable<SystemRow> Systems => this.GetTable<SystemRow>();

    public ITable<PersonRow> Persons => this.GetTable<PersonRow>();

    public ITable<PersonGroupRow> PersonGroups => this.GetTable<PersonGroupRow>();

    public ITable<AccountRow> Accounts => this.GetTable<AccountRow>();

    public ITable<SessionRow> Sessions => this.GetTable<SessionRow>();

    public ITable<InvitationRow> Invitations => this.GetTable<InvitationRow>();

    public ITable<AbsenceRow> Absences => this.GetTable<AbsenceRow>();

    public ITable<PeopleLogRow> PeopleLog => this.GetTable<PeopleLogRow>();

    public ITable<ServerKeyRow> ServerKeys => this.GetTable<ServerKeyRow>();

    public ITable<OutboxRow> Outbox => this.GetTable<OutboxRow>();

    /// <summary>Gets a value indicating whether nothing of this transaction is to be kept.</summary>
    public bool GaveUp { get; private set; }

    public T GiveUp<T>(T result)
    {
        this.GaveUp = true;
        return result;
    }
}
