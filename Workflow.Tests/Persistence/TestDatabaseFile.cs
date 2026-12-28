// <copyright file="TestDatabaseFile.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using System;
using System.IO;
using System.Threading;
using Microsoft.Data.Sqlite;

/// <summary>
/// A SQLite database in a file, for tests that need one: write-ahead logging, several connections or several processes. Everything else
/// can use a database in memory, which has no write-ahead log.
/// </summary>
/// <remarks>
/// It has a folder of its own. So <c>-wal</c>, <c>-shm</c> and <c>-journal</c> go with it, and a write that comes too late can't
/// create it again.
/// </remarks>
public sealed class TestDatabaseFile : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("dotflow-test-");

    /// <summary>Initializes a new instance of the <see cref="TestDatabaseFile"/> class.</summary>
    /// <param name="name">The name of the file, without its ending.</param>
    public TestDatabaseFile(string name = "test") => this.FullPath = Path.Combine(this.folder.FullName, name + ".db");

    /// <summary>Gets where the database is.</summary>
    public string FullPath { get; }

    /// <summary>Gets how to connect to it.</summary>
    public string ConnectionString => $"Data Source={this.FullPath}";

    /// <summary>Deletes it. If something still has it open after a few seconds the test fails: otherwise files pile up unnoticed.</summary>
    public void Dispose()
    {
        for (var attempt = 0; this.folder.Exists; attempt++)
        {
            // A closed connection stays in the pool, and keeps the file open.
            SqliteConnection.ClearAllPools();
            try
            {
                this.folder.Delete(recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 100)
            {
                Thread.Sleep(50);
            }

            this.folder.Refresh();
        }
    }
}
