// <copyright file="SignInProblems.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api.SignIn;

using Processes.Store;

/// <summary>Why signing in didn't work, as it is written into an address. The address only has the name, so nobody can put words into our mouth.</summary>
internal static class SignInProblems
{
    public const string Failed = "failed";
    public const string Off = "off";
    public const string Groups = "groups";
    public const string Unknown = "unknown";

    public static string? Text(string? problem) => problem switch
    {
        null => null,
        Off => "You can't sign in here any more. Ask an administrator.",
        Groups => "You are in too many groups for the sign-in server to send them. An administrator can limit them to those of this application.",
        Unknown => "The sign-in server didn't say who you are. An administrator has to look at the settings.",
        _ => "Signing in didn't work. Try again; the log of the server says why.",
    };

    public static string Page(string problem) => "/sign-in?problem=" + problem;
}

/// <summary>The people of this installation, for whoever isn't signed in yet.</summary>
internal sealed class PeopleStoreOf(ProcessesDatabase database, Settings settings)
{
    public PeopleStore Here { get; } = new(database, settings.Tenant);
}
