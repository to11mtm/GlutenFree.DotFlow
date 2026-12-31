// <copyright file="WriteAheadLog.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Sqlite.Data;

using LinqToDB.Data;
using Microsoft.Data.Sqlite;

/// <summary>
/// Switches the write-ahead log of a database file on or off. With it, reading and writing don't wait for each other, and a commit writes less.
/// It is a setting of the file and stays with it. It adds two files beside it, <c>-wal</c> and <c>-shm</c>, while the database is open.
/// </summary>
public static class WriteAheadLog
{
    /// <summary>Switches it on, or off if it isn't wanted or can't work there. Does nothing for a database in memory.</summary>
    /// <param name="factory">The database.</param>
    /// <param name="wanted">Whether to use it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Why it isn't as wanted; <c>null</c> if it is. The database works either way.</returns>
    public static async Task<string?> SetAsync(WorkflowDataConnectionFactory factory, bool wanted, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (factory.IsInMemory)
        {
            return null;
        }

        // Its processes share memory through one of the files, which computers can't do, and the database could be damaged.
        var onNetwork = factory.FilePath is { } path && IsOnNetworkDrive(Path.GetFullPath(path));
        var use = wanted && !onNetwork;
        var problem = wanted && onNetwork ? "it is on a network drive" : null;
        try
        {
            await using var db = await factory.CreateForWritingAsync(ct).ConfigureAwait(false);
            db.CommandTimeout = 5; // seconds, if another process has it locked; the next start tries again

            // SQL, because these are settings of the file and not queries.
            var mode = await db.ExecuteAsync<string>("PRAGMA journal_mode;", ct).ConfigureAwait(false);
            if (IsWal(mode) == use)
            {
                return problem;
            }

            mode = await db.ExecuteAsync<string>(use ? "PRAGMA journal_mode=WAL;" : "PRAGMA journal_mode=DELETE;", ct).ConfigureAwait(false);
            return IsWal(mode) == use ? problem : $"SQLite left the journal mode at '{mode}'";
        }
        catch (SqliteException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Whether a file is on another computer, as far as the operating system tells.</summary>
    /// <param name="fullPath">The full path.</param>
    /// <returns><c>false</c> also if it can't be found out.</returns>
    public static bool IsOnNetworkDrive(string fullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        if (OperatingSystem.IsWindows())
        {
            // \\server\share, also as \\?\UNC\server\share, but not \\?\C:\ or \\.\pipe
            if (fullPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
                || (fullPath.StartsWith(@"\\", StringComparison.Ordinal) && fullPath.Length > 2 && fullPath[2] is not ('?' or '.')))
            {
                return true;
            }
        }

        try
        {
            var place = OperatingSystem.IsWindows() ? Path.GetPathRoot(fullPath) : Path.GetDirectoryName(fullPath);
            return !string.IsNullOrEmpty(place) && new DriveInfo(place).DriveType == DriveType.Network;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsWal(string? mode) => string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase);
}
