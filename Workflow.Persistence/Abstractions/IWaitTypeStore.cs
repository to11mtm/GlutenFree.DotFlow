// <copyright file="IWaitTypeStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Abstractions;

/// <summary>
/// The types of waits: who may answer a wait, and in which ways (docs/architecture/plans/15-answer-triggers.md). They are in one
/// database with the waits, because <see cref="IRunWaitStore.SignalAsync"/> checks them in the transaction that saves the answer.
/// </summary>
public interface IWaitTypeStore
{
    /// <summary>Gets a type.</summary>
    /// <param name="id">Its name, exactly.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The type; <c>null</c> when there is none.</returns>
    Task<WaitType?> GetAsync(string id, CancellationToken ct = default);

    /// <summary>Lists all types, by name.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The types.</returns>
    Task<IReadOnlyList<WaitType>> ListAsync(CancellationToken ct = default);

    /// <summary>
    /// Adds or replaces a type. It counts for every answer from now on, also for waits that are open. One from the server's settings
    /// is replaced only by another from there.
    /// </summary>
    /// <param name="type">The type.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> when the settings have it and <paramref name="type"/> isn't from there; nothing has changed then.</returns>
    Task<bool> SaveAsync(WaitType type, CancellationToken ct = default);

    /// <summary>Deletes a type. Nobody can answer its open waits then, until there is a type of that name again.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="fromSettings">Whether to delete one that is from the server's settings. Others are left alone then, and the other way round.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether it was there.</returns>
    Task<bool> DeleteAsync(string id, bool fromSettings, CancellationToken ct = default);

    /// <summary>Counts the waits that aren't over, by type. Types that don't exist (any more) are counted too.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number for each type that has any.</returns>
    Task<IReadOnlyDictionary<string, int>> CountWaitsAsync(CancellationToken ct = default);
}

/// <summary>The type of a wait.</summary>
/// <param name="Id">Its name (<see cref="Workflow.Core.Models.WaitTypeId"/>).</param>
/// <param name="DisplayName">What people see; <c>null</c>: the name.</param>
/// <param name="Responders">Who may answer through the API. When it names nobody, <see cref="WaitRule.ServerWideRoles"/> may.</param>
/// <param name="Ways">The ways an answer can come (<see cref="WaitWays"/>).</param>
/// <param name="FromSettings">Whether the server's settings define it. The UI can't change it then.</param>
public sealed record WaitType(
    string Id,
    string? DisplayName,
    IReadOnlyList<WaitResponder> Responders,
    IReadOnlyList<string> Ways,
    bool FromSettings = false)
{
    /// <summary>Gets a value indicating whether a new approval takes the reference of an older one, which then ends as replaced. Otherwise the new one fails.</summary>
    public bool Replaces { get; init; }

    /// <summary>Gets how messages answer its waits.</summary>
    public IReadOnlyList<AnswerRule> Answers { get; init; } = Array.Empty<AnswerRule>();

    /// <summary>
    /// Gets the ways for a type that doesn't say any: an address works for whoever has it, so it is off as soon as somebody is named.
    /// </summary>
    /// <param name="namesSomebody">Whether the type names a role or a caller.</param>
    /// <returns>The ways.</returns>
    public static IReadOnlyList<string> DefaultWays(bool namesSomebody)
        => namesSomebody ? new[] { WaitWays.Api } : new[] { WaitWays.Address, WaitWays.Api };

    /// <summary>Whether another type has the same rules. Its display name doesn't matter.</summary>
    /// <param name="other">The other type.</param>
    /// <returns>Whether they do the same for every wait.</returns>
    public bool HasSameRulesAs(WaitType other)
        => this.Responders.ToHashSet().SetEquals(other.Responders) && this.Ways.ToHashSet(StringComparer.Ordinal).SetEquals(other.Ways)
            && this.Replaces == other.Replaces
            && this.Answers.ToHashSet().SetEquals(other.Answers);
}

/// <summary>Somebody who may answer the waits of a type.</summary>
/// <param name="Kind">One of <see cref="WaitResponderKinds"/>.</param>
/// <param name="Value">The role or the caller's id, compared exactly.</param>
public sealed record WaitResponder(string Kind, string Value);

/// <summary>What a <see cref="WaitResponder"/> can name.</summary>
public static class WaitResponderKinds
{
    /// <summary>Everybody with a role.</summary>
    public const string Role = "role";

    /// <summary>One caller.</summary>
    public const string Caller = "caller";
}

/// <summary>The ways an answer can come. They are stored as text, because later ones have names of their own.</summary>
public static class WaitWays
{
    /// <summary>The secret address. Whoever has it can answer.</summary>
    public const string Address = "address";

    /// <summary>The API, signed in.</summary>
    public const string Api = "api";

    /// <summary>What the way of a message source begins with; its name follows.</summary>
    public const string SourcePrefix = "source:";
}
