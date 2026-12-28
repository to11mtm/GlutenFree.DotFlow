// <copyright file="WorkflowDataConnectionFactory.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Data;

using System.Collections.Concurrent;
#if DEBUG
using System.Data.Common;
#endif
using LinqToDB;
using LinqToDB.Data;
#if DEBUG
using LinqToDB.Interceptors;
#endif
using LinqToDB.Mapping;

/// <summary>
/// 🏭 Creates <see cref="WorkflowDataConnection"/> instances from a connection string~ ✨💖
/// </summary>
/// <remarks>
/// CopilotNote: Call <see cref="EnsureProviderRegistered"/> once at startup before creating
/// any connections — it registers the SQLite linq2db provider with the runtime~ 🪶
/// </remarks>
public sealed class WorkflowDataConnectionFactory
{
    // Says for all entities that their texts have no length. Without it, linq2db takes 255 characters for the length in one place, BulkCopy
    // with parameters, and cuts off the rest without an error. One for all connections, because linq2db caches queries by it.
    private static readonly MappingSchema Mapping = TextsOfAnyLength();

    // SQLite lets one connection write at a time, and one that finds the database locked tries again only after a pause. With several that is
    // most of the time, so writers of this process queue up here. By file, because several providers can have the same one open.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Writers = new(StringComparer.Ordinal);

    private readonly string _connectionString;
    private readonly SemaphoreSlim _writer;

    /// <summary>
    /// Initializes a new instance of the <see cref="WorkflowDataConnectionFactory"/> class~ 🔌.
    /// </summary>
    /// <param name="connectionString">The SQLite connection string.</param>
    public WorkflowDataConnectionFactory(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
        _writer = Writers.GetOrAdd(FilePath is { } path ? Path.GetFullPath(path) : connectionString, _ => new SemaphoreSlim(1, 1));
    }

    /// <summary>Gets the file with the database, as the connection string has it; <c>null</c> if it isn't in a file.</summary>
    public string? FilePath
    {
        get
        {
            if (IsInMemory)
            {
                return null;
            }

            try
            {
                var source = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(_connectionString).DataSource;
                return source.Length == 0 || source.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? null : source;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether the database lives in memory (<c>:memory:</c>,
    /// <c>Mode=Memory</c>, or a <c>file:…?mode=memory</c> URI) — gone when the process ends~ 🧠.
    /// </summary>
    public bool IsInMemory
    {
        get
        {
            if (string.Equals(_connectionString.Trim(), ":memory:", StringComparison.Ordinal))
            {
                return true;
            }

            try
            {
                var builder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(_connectionString);
                return builder.Mode == Microsoft.Data.Sqlite.SqliteOpenMode.Memory
                       || string.Equals(builder.DataSource, ":memory:", StringComparison.Ordinal)
                       || builder.DataSource.Contains("mode=memory", StringComparison.OrdinalIgnoreCase);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Ensures the SQLite linq2db provider is registered with the runtime.
    /// Call this once at application startup~ ✅.
    /// </summary>
    public static void EnsureProviderRegistered()
    {
        // CopilotNote: linq2db 6.x no longer needs ResolveSQLite() — the provider registers
        // automatically when UseSQLite() is called on DataOptions. This method is kept as a
        // no-op so callers don't need to change~ 🪶
    }

    /// <summary>
    /// Creates a new <see cref="WorkflowDataConnection"/> for reading~ 🗄️. In a debug build it refuses to write:
    /// use <see cref="CreateForWritingAsync"/>.
    /// </summary>
    /// <returns>The connection.</returns>
    public WorkflowDataConnection Create()
    {
        var options = Options();
#if DEBUG
        options = options.UseInterceptor(ReadsOnly.Instance);
#endif
        return new WorkflowDataConnection(options);
    }

    /// <summary>
    /// Creates a connection that may write, once no other of this process does. The next writer waits until it is disposed, so dispose
    /// it soon, and don't ask for a second one meanwhile: that would wait for ever.
    /// </summary>
    /// <param name="ct">Cancels the wait.</param>
    /// <returns>The connection.</returns>
    public async Task<WorkflowDataConnection> CreateForWritingAsync(CancellationToken ct = default)
    {
        await _writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return new WorkflowDataConnection(Options(), () => _writer.Release());
        }
        catch (Exception)
        {
            _writer.Release();
            throw;
        }
    }

    private DataOptions Options() => new DataOptions()
        .UseSQLite(_connectionString)
        .UseMappingSchema(Mapping);

    private static MappingSchema TextsOfAnyLength()
    {
        var mapping = new MappingSchema();
        mapping.SetDataType(typeof(string), DataType.Text);
        return mapping;
    }

#if DEBUG
    // Makes every test find a store that writes without waiting for its turn. It would still work, but be slow under load.
    private sealed class ReadsOnly : CommandInterceptor
    {
        public static readonly ReadsOnly Instance = new();

        public override DbCommand CommandInitialized(CommandEventData eventData, DbCommand command)
        {
            var sql = command.CommandText.TrimStart();
            return sql.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
                || sql.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                || sql.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
                ? throw new InvalidOperationException($"To write, use {nameof(CreateForWritingAsync)}: {sql}")
                : command;
        }
    }
#endif
}



