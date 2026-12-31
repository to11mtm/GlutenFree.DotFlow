// <copyright file="Settings.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using MailKit.Security;
using Microsoft.Extensions.Configuration;
using MimeKit;
using Processes.Store;

/// <summary>Reads the settings, and refuses what can't work.</summary>
internal sealed class Settings(IConfiguration configuration)
{
    /// <summary>Gets whose tasks these are. One for now; the tables are ready for more.</summary>
    public string Tenant => configuration["Tenant"] is { Length: > 0 } tenant ? tenant : "default";

    /// <summary>Gets where people find this service.</summary>
    public Uri? PublicUrl => Uri.TryCreate(configuration["PublicUrl"], UriKind.Absolute, out var url) ? url : null;

    /// <summary>Gets the folder with task types that are published at the start.</summary>
    public string? TypesFolder => configuration["Types:Folder"] is { Length: > 0 } folder ? Path.GetFullPath(folder, AppContext.BaseDirectory) : null;

    /// <summary>Gets where answers may be sent.</summary>
    public AllowedAddresses Answers { get; } = new(configuration.GetSection("Answers:Allowed").GetChildren().Select(c => c.Value ?? string.Empty));

    /// <summary>Gets how mails are sent; <c>null</c>: they aren't.</summary>
    public MailSettings? Mail { get; } = MailSettings.Read(configuration);

    /// <summary>Gets a value indicating whether this server sends and reminds. Another one can do it instead.</summary>
    public bool Works => configuration.GetValue("Work:Enabled", true);

    /// <summary>Gets how long to wait before looking for work again.</summary>
    public TimeSpan WorkEvery => TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Work:EverySeconds", 2.0), 0.05, 300));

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

/// <summary>How mails are sent.</summary>
/// <param name="Host">The mail server.</param>
/// <param name="Port">Its port.</param>
/// <param name="Security">How the connection is protected.</param>
/// <param name="From">Whom they are from.</param>
/// <param name="User">The user; empty: the server doesn't ask.</param>
/// <param name="Password">The password.</param>
/// <param name="PublicUrl">Where people find this service, for the link.</param>
internal sealed record MailSettings(string Host, int Port, SecureSocketOptions Security, MailboxAddress From, string User, string Password, Uri PublicUrl)
{
    public static MailSettings? Read(IConfiguration configuration)
    {
        if (configuration["Mail:Host"] is not { Length: > 0 } host)
        {
            return null;
        }

        var security = configuration["Mail:Security"]?.ToUpperInvariant() switch
        {
            "STARTTLS" or null or "" => SecureSocketOptions.StartTls,
            "TLS" => SecureSocketOptions.SslOnConnect,
            "NONE" => SecureSocketOptions.None,
            var other => throw new InvalidOperationException($"Mail:Security is '{other}'. It can be startTls, tls or none."),
        };
        var user = configuration["Mail:User"] ?? string.Empty;
        return new MailSettings(
            host,
            configuration.GetValue("Mail:Port", 587),
            security == SecureSocketOptions.None && user.Length > 0 ? throw new InvalidOperationException("Mail:Security is none, so Mail:Password would be sent readable for everybody. Use startTls or tls.") : security,
            MailboxAddress.TryParse(configuration["Mail:From"], out var from) ? from : throw new InvalidOperationException("Mail:From has to be an address, such as Approvals <approvals@example.com>."),
            user,
            configuration["Mail:Password"] ?? string.Empty,
            Uri.TryCreate(configuration["PublicUrl"], UriKind.Absolute, out var url) && url.Scheme is "https" or "http" ? url : throw new InvalidOperationException("Set PublicUrl to where people find this service. Mails have a link to it."));
    }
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
