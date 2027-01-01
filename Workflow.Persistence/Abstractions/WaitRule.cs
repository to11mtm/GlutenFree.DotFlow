// <copyright file="WaitRule.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Abstractions;

using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>Who answers a wait, and in which way. The store checks this against the wait's type, and keeps it with the answer.</summary>
public sealed record Answerer
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private Answerer(string way) => this.Way = way;

    /// <summary>Gets whoever has the wait's secret address. Nobody knows more about them.</summary>
    public static Answerer ByAddress { get; } = new(WaitWays.Address);

    /// <summary>Gets the way, one of <see cref="WaitWays"/>.</summary>
    public string Way { get; }

    /// <summary>Gets the caller's id; <c>null</c> when it isn't known.</summary>
    public string? Caller { get; private init; }

    /// <summary>Gets the caller's roles.</summary>
    public IReadOnlyList<string> Roles { get; private init; } = Array.Empty<string>();

    /// <summary>Gets a value indicating whether the server asks nobody to sign in, so that <see cref="Caller"/> is only what somebody claims.</summary>
    public bool SignInIsOff { get; private init; }

    /// <summary>Gets the person the caller says it answers for. This gives no rights.</summary>
    public string? OnBehalfOf { get; private init; }

    /// <summary>A message of a source. The source has checked who sent it, as far as it can.</summary>
    /// <param name="source">The source.</param>
    /// <returns>The answerer.</returns>
    public static Answerer ByMessage(string source) => new(AnswerRule.WayOf(source));

    /// <summary>A caller of the API who has signed in.</summary>
    /// <param name="caller">Its id; <c>null</c> when the sign-in has none.</param>
    /// <param name="roles">Its roles.</param>
    /// <param name="onBehalfOf">For whom it answers.</param>
    /// <returns>The answerer.</returns>
    public static Answerer SignedIn(string? caller, IEnumerable<string> roles, string? onBehalfOf = null)
        => new(WaitWays.Api) { Caller = caller, Roles = roles.Distinct(StringComparer.Ordinal).ToList(), OnBehalfOf = onBehalfOf };

    /// <summary>A caller of the API of a server where nobody has to sign in.</summary>
    /// <param name="claimed">Who it says it is.</param>
    /// <param name="onBehalfOf">For whom it answers.</param>
    /// <returns>The answerer.</returns>
    public static Answerer WithoutSignIn(string? claimed, string? onBehalfOf = null)
        => new(WaitWays.Api) { Caller = claimed, SignInIsOff = true, OnBehalfOf = onBehalfOf };

    /// <summary>Gets what is kept with the answer.</summary>
    /// <returns>A small JSON object: <c>way</c>, and if known <c>caller</c>, <c>verified</c> and <c>onBehalfOf</c>.</returns>
    public string ToJson() => JsonSerializer.Serialize(
        new { way = this.Way, caller = this.Caller, verified = this.Caller is null ? (bool?)null : !this.SignInIsOff, onBehalfOf = this.OnBehalfOf },
        Json);
}

/// <summary>Decides who may answer a wait. Every store uses it, in the transaction that saves the answer.</summary>
public static class WaitRule
{
    /// <summary>The role that may answer every wait whose type names nobody, and nothing else.</summary>
    public const string ResponderRole = "Responder";

    /// <summary>Gets the roles that may answer a wait without a type, or whose type names nobody.</summary>
    public static IReadOnlyList<string> ServerWideRoles { get; } = new[] { ResponderRole, "Admin" };

    /// <summary>Whether somebody may answer waits whose type names nobody.</summary>
    /// <param name="by">Who answers through the API.</param>
    /// <returns>Whether they may.</returns>
    public static bool IsServerWide(Answerer by) => by.SignInIsOff || by.Roles.Any(ServerWideRoles.Contains);

    /// <summary>Checks an answer.</summary>
    /// <param name="typeId">The type that the wait names; <c>null</c>: none.</param>
    /// <param name="type">That type as it is now; <c>null</c>: there is none.</param>
    /// <param name="by">Who answers, and how.</param>
    /// <returns>Why not; <c>null</c> when it is allowed.</returns>
    public static WaitRefusal? Check(string? typeId, WaitType? type, Answerer by)
    {
        if (typeId is not null && type is null)
        {
            // Not "names nobody": a typing error or a deleted type would let everybody in.
            return WaitRefusal.UnknownType;
        }

        if (!(type?.Ways ?? WaitType.DefaultWays(namesSomebody: false)).Contains(by.Way, StringComparer.Ordinal))
        {
            return WaitRefusal.WayIsOff;
        }

        if (by.Way != WaitWays.Api)
        {
            return null;
        }

        if (type is null or { Responders.Count: 0 })
        {
            return IsServerWide(by) ? null : WaitRefusal.NotNamed;
        }

        if (by.SignInIsOff)
        {
            return WaitRefusal.SignInIsOff;
        }

        return type.Responders.Any(r => r.Kind switch
        {
            WaitResponderKinds.Role => by.Roles.Contains(r.Value, StringComparer.Ordinal),
            WaitResponderKinds.Caller => string.Equals(r.Value, by.Caller, StringComparison.Ordinal),
            _ => false,
        })
            ? null
            : WaitRefusal.NotNamed;
    }
}

/// <summary>Why an answer isn't allowed.</summary>
public enum WaitRefusal
{
    /// <summary>The wait names a type that doesn't exist.</summary>
    UnknownType,

    /// <summary>The type doesn't allow answers in this way.</summary>
    WayIsOff,

    /// <summary>The type names who may answer, and this server asks nobody who they are.</summary>
    SignInIsOff,

    /// <summary>The caller isn't one of those who may.</summary>
    NotNamed,
}
