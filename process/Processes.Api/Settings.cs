// <copyright file="Settings.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Processes.Store;

/// <summary>Reads the settings, and refuses what can't work.</summary>
internal sealed class Settings(IConfiguration configuration)
{
    /// <summary>Gets whose tasks these are. One for now; the tables are ready for more.</summary>
    public string Tenant => configuration["Tenant"] is { Length: > 0 } tenant ? tenant : "default";

    /// <summary>Gets the folder with task types that are published at the start.</summary>
    public string? TypesFolder => configuration["Types:Folder"] is { Length: > 0 } folder ? Path.GetFullPath(folder, AppContext.BaseDirectory) : null;

    /// <summary>Gets where answers may be sent.</summary>
    public AllowedAddresses Answers { get; } = new(configuration.GetSection("Answers:Allowed").GetChildren().Select(c => c.Value ?? string.Empty));

    /// <summary>Gets where the tasks are kept, without a password, for the log.</summary>
    public string DatabaseName => configuration["Database:Kind"]?.ToUpperInvariant() == "SQLITE" ? $"SQLite, {this.File}. For one server" : "Postgres";

    private string File => Path.GetFullPath(configuration["Database:File"] is { Length: > 0 } file ? file : "processes.db", AppContext.BaseDirectory);

    /// <summary>Opens the database that the settings name.</summary>
    /// <returns>The database.</returns>
    public ProcessesDatabase Database() => configuration["Database:Kind"]?.ToUpperInvariant() switch
    {
        "SQLITE" => ProcessesDatabase.Sqlite(this.File),
        "POSTGRES" => ProcessesDatabase.Postgres(configuration["Database:ConnectionString"] is { Length: > 0 } to ? to : throw new InvalidOperationException("Set Database:ConnectionString.")),
        var other => throw new InvalidOperationException($"Database:Kind is '{other}'. It can be sqlite or postgres."),
    };
}

/// <summary>
/// The beginnings of addresses that answers may be sent to. Without them, whoever may ask could make this server call anything it can reach.
/// </summary>
internal sealed class AllowedAddresses
{
    private readonly List<Uri> allowed;

    public AllowedAddresses(IEnumerable<string> beginnings)
    {
        this.allowed = [.. beginnings.Where(b => b.Length > 0).Select(b =>
            Uri.TryCreate(b.EndsWith('/') ? b : b + "/", UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0 && uri.Query.Length == 0
                ? uri
                : throw new InvalidOperationException($"Answers:Allowed has '{b}'. Write the beginning of an address, such as https://dotflow.example/api/v1/signals/."))];
    }

    /// <summary>Says whether an answer may go to an address.</summary>
    /// <param name="address">The address.</param>
    /// <returns>Whether it may.</returns>
    public bool Allows(string address)
        => Uri.TryCreate(address, UriKind.Absolute, out var to)
            && to.UserInfo.Length == 0 && to.Fragment.Length == 0

            // The parts that were read, not the text: "https://good.example.evil.example/" begins like "https://good.example".
            && this.allowed.Exists(a => a.Scheme == to.Scheme && a.Port == to.Port && string.Equals(a.IdnHost, to.IdnHost, StringComparison.OrdinalIgnoreCase)
                && to.AbsolutePath.StartsWith(a.AbsolutePath, StringComparison.Ordinal) && !to.AbsolutePath.Contains("%2f", StringComparison.OrdinalIgnoreCase) && !to.AbsolutePath.Contains("%5c", StringComparison.OrdinalIgnoreCase));
}
