// <copyright file="SignInSettings.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api.SignIn;

using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Processes.Core;
using Processes.Store;
using Processes.Types;

/// <summary>A server that signs people in with OpenID Connect, such as Entra ID or Keycloak.</summary>
/// <param name="Name">Our name for it. The ids of its people and groups start with it.</param>
/// <param name="Text">What people read on the button.</param>
/// <param name="Authority">Where it is.</param>
/// <param name="ClientId">Who we are there.</param>
/// <param name="ClientSecret">The proof of it.</param>
/// <param name="IdClaim">What holds somebody's id. It must never change and never be given to somebody else.</param>
/// <param name="GroupsClaim">What holds their groups.</param>
/// <param name="Scopes">What else to ask for.</param>
internal sealed record SsoSettings(string Name, string Text, Uri Authority, string ClientId, string ClientSecret, string IdClaim, string GroupsClaim, IReadOnlyList<string> Scopes)
{
    public string Scheme => "sso-" + this.Name;

    public string CallbackPath => "/sign-in/callback/" + this.Name;
}

/// <summary>How people can sign in, and who may do more than others.</summary>
internal sealed class SignInSettings
{
    /// <summary>The names of the ways that aren't a provider of the settings. They are kept in each session.</summary>
    public const string NoneWay = "none";
    public const string PasswordWay = "password";
    public const string WindowsWay = "windows";

    /// <summary>The provider of people and groups of Active Directory.</summary>
    public const string WindowsProvider = "ad";

    private static readonly HashSet<string> Taken = [SignInStore.Local, WindowsProvider, NoneWay, PasswordWay, WindowsWay];

    private readonly Dictionary<GroupRef, List<GroupRef>> alsoIn = [];

    public SignInSettings(IConfiguration configuration)
    {
        var here = configuration.GetSection("SignIn");
        this.None = here.GetValue("None:Enabled", false);
        this.NoneFromAnywhere = here.GetValue("None:AllowRemote", false);

        // Both would let anybody choose to be somebody who has a password.
        this.Accounts = here.GetValue("Accounts:Enabled", true) && !this.None;
        this.Windows = here.GetValue("Windows:Enabled", false);
        this.Hours = Math.Clamp(here.GetValue("Hours", 12.0), 0.01, 24 * 30);
        this.TriesPerMinute = Math.Max(1, here.GetValue("TriesPerMinute", 30));
        this.Sso = [.. here.GetSection("Sso").GetChildren().Select(ReadSso)];
        this.PublicUrl = configuration["PublicUrl"] switch
        {
            null or "" => null,
            var text when Uri.TryCreate(text.EndsWith('/') ? text : text + "/", UriKind.Absolute, out var url) && url.Scheme is "https" or "http" && url.Query.Length == 0 => url,
            var text => throw new InvalidOperationException($"PublicUrl is '{text}'. Write the whole address, such as https://approvals.example.com."),
        };
        if (this.None && (this.Windows || this.Sso.Count > 0))
        {
            throw new InvalidOperationException("SignIn:None can't be combined with another way: anybody could choose to be somebody who signs in there.");
        }

        if (!this.None && !this.Accounts && !this.Windows && this.Sso.Count == 0)
        {
            throw new InvalidOperationException("Nobody could sign in. Switch on SignIn:Accounts, SignIn:Windows, SignIn:Sso or, to try it out, SignIn:None.");
        }

        if (this.Windows && !OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException("SignIn:Windows needs a server on Windows. Elsewhere use SignIn:Sso, for example with AD FS or Keycloak in front of the directory.");
        }

        if (this.Sso.Count > 0 && this.PublicUrl is null)
        {
            throw new InvalidOperationException("Set PublicUrl to where people find this service. The sign-in server sends them back there.");
        }

        this.Administrators = Groups(configuration, "Access:Administrators");
        this.Auditors = Groups(configuration, "Access:Auditors");
        foreach (var group in configuration.GetSection("Groups").GetChildren())
        {
            foreach (var member in Groups(configuration, group.Path))
            {
                if (member.Provider == SignInStore.Local)
                {
                    throw new InvalidOperationException($"{group.Path} has '{Names.Of(member)}'. Name groups of another provider there, such as ad:S-1-5-21-…");
                }

                (this.alsoIn.TryGetValue(member, out var known) ? known : this.alsoIn[member] = []).Add(new GroupRef(SignInStore.Local, group.Key));
            }
        }
    }

    public bool None { get; }

    public bool NoneFromAnywhere { get; }

    public bool Accounts { get; }

    public bool Windows { get; }

    public double Hours { get; }

    public int TriesPerMinute { get; }

    public IReadOnlyList<SsoSettings> Sso { get; }

    public Uri? PublicUrl { get; }

    public IReadOnlyList<GroupRef> Administrators { get; }

    public IReadOnlyList<GroupRef> Auditors { get; }

    /// <summary>Says whether a session that was started some way still counts. Otherwise one without a proof would outlive the switch to real sign-in.</summary>
    /// <param name="way">The way.</param>
    /// <returns>Whether it does.</returns>
    public bool Knows(string way) => way switch
    {
        NoneWay => this.None,
        PasswordWay => this.Accounts,
        WindowsWay => this.Windows,
        _ => this.Sso.Any(s => s.Name == way),
    };

    /// <summary>Adds our own groups that the settings connect with those of a provider.</summary>
    /// <param name="groups">The provider's.</param>
    /// <returns>All of them.</returns>
    public IReadOnlyCollection<GroupRef> WithOurs(IEnumerable<GroupRef> groups)
    {
        var theirs = groups.ToHashSet();
        return [.. theirs.Concat(theirs.SelectMany(g => this.alsoIn.TryGetValue(g, out var ours) ? ours : [])).Distinct()];
    }

    private static List<GroupRef> Groups(IConfiguration configuration, string path)
        => [.. configuration.GetSection(path).GetChildren().Where(c => c.Value is { Length: > 0 }).Select(c => Names.TryGroup(c.Value, out var g) ? g : throw new InvalidOperationException($"{path} has '{c.Value}'. Write provider:id, such as local:administrators."))];

    private static SsoSettings ReadSso(IConfigurationSection section)
    {
        string Need(string name) => section[name] is { Length: > 0 } value ? value : throw new InvalidOperationException($"Set {section.Path}:{name}.");
        if (!Names.TryPerson(section.Key + ":x", out _) || Taken.Contains(section.Key))
        {
            throw new InvalidOperationException($"{section.Path}: choose another name, with small letters, digits and '-'. It can't be one of {string.Join(", ", Taken.Order())}.");
        }

        var authority = Uri.TryCreate(Need("Authority"), UriKind.Absolute, out var uri) && (uri.Scheme == "https" || (uri.Scheme == "http" && uri.IsLoopback))
            ? uri
            : throw new InvalidOperationException($"{section.Path}:Authority has to start with https://. Otherwise somebody in between could sign in as anybody.");
        return new SsoSettings(
            section.Key,
            section["Text"] is { Length: > 0 } text ? text : section.Key,
            authority,
            Need("ClientId"),
            Need("ClientSecret"),
            section["IdClaim"] is { Length: > 0 } id ? id : "sub",
            section["GroupsClaim"] is { Length: > 0 } groups ? groups : "groups",
            [.. (section["Scopes"] ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries)]);
    }
}
