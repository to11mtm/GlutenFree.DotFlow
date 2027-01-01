// <copyright file="IMessageSourceStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Abstractions;

using Workflow.Persistence.Models;

/// <summary>Where messages come from, and the last ones that came (docs/architecture/plans/15a-approvals-and-triggers.md, T3).</summary>
public interface IMessageSourceStore
{
    /// <summary>Gets a source.</summary>
    /// <param name="id">Its name, exactly.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The source; <c>null</c> when there is none.</returns>
    Task<MessageSource?> GetAsync(string id, CancellationToken ct = default);

    /// <summary>Lists all sources, by name.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The sources.</returns>
    Task<IReadOnlyList<MessageSource>> ListAsync(CancellationToken ct = default);

    /// <summary>Adds or replaces a source. One from the server's settings is replaced only by another from there.</summary>
    /// <param name="source">The source.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> when the settings have it and <paramref name="source"/> isn't from there; nothing has changed then.</returns>
    Task<bool> SaveAsync(MessageSource source, CancellationToken ct = default);

    /// <summary>Deletes a source and its messages.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="fromSettings">Whether to delete one that is from the server's settings. Others are left alone then, and the other way round.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether it was there.</returns>
    Task<bool> DeleteAsync(string id, bool fromSettings, CancellationToken ct = default);

    /// <summary>Keeps a message and what became of it. One of the same source with the same id is replaced.</summary>
    /// <param name="message">The message.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    Task KeepAsync(SourceMessage message, CancellationToken ct = default);

    /// <summary>Forgets old messages of a source.</summary>
    /// <param name="source">The source.</param>
    /// <param name="keep">How many of the newest to keep. Those that were set aside don't count and stay.</param>
    /// <param name="before">Everything from before this goes, also what was set aside.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    Task ForgetAsync(string source, int keep, DateTimeOffset before, CancellationToken ct = default);

    /// <summary>Lists the messages of a source, the newest first.</summary>
    /// <param name="source">The source.</param>
    /// <param name="onlySetAside">Whether to list only those that were set aside.</param>
    /// <param name="pagination">Which page.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The messages.</returns>
    Task<PagedResult<SourceMessage>> ListMessagesAsync(string source, bool onlySetAside, Pagination pagination, CancellationToken ct = default);

    /// <summary>Gets a message.</summary>
    /// <param name="source">The source.</param>
    /// <param name="id">Our id of it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The message; <c>null</c> when it isn't kept (any more).</returns>
    Task<SourceMessage?> GetMessageAsync(string source, Guid id, CancellationToken ct = default);

    /// <summary>Finds a message by the sender's id.</summary>
    /// <param name="source">The source.</param>
    /// <param name="messageId">The sender's id.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The message; <c>null</c> when it isn't kept (any more).</returns>
    Task<SourceMessage?> FindMessageAsync(string source, string messageId, CancellationToken ct = default);

    /// <summary>Forgets a message.</summary>
    /// <param name="source">The source.</param>
    /// <param name="id">Our id of it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether it was there.</returns>
    Task<bool> DeleteMessageAsync(string source, Guid id, CancellationToken ct = default);

    /// <summary>Counts the messages that were set aside.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number for each source that has any.</returns>
    Task<IReadOnlyDictionary<string, int>> CountSetAsideAsync(CancellationToken ct = default);
}

/// <summary>Where messages come from.</summary>
/// <param name="Id">Its name (<see cref="Workflow.Core.Models.WaitTypeId"/> says what it can look like).</param>
/// <param name="Kind">What it is, such as <c>webhook</c>.</param>
/// <param name="Settings">How to reach it and whom to believe. Encrypt them: they have secrets.</param>
/// <param name="Enabled">Whether its messages are taken.</param>
/// <param name="Workflows">The workflows that it may start; <c>null</c>: all.</param>
/// <param name="FromSettings">Whether the server's settings define it. The UI can't change it then.</param>
public sealed record MessageSource(
    string Id, string Kind, byte[] Settings, bool Enabled = true, IReadOnlyList<Guid>? Workflows = null, bool FromSettings = false);

/// <summary>A message that came.</summary>
/// <param name="Id">Our id of it.</param>
/// <param name="Source">Its source.</param>
/// <param name="MessageId">The sender's id of it; <c>null</c>: it has none.</param>
/// <param name="ReceivedAt">When it came.</param>
/// <param name="Outcome">What became of it, one of <see cref="MessageOutcomes"/>.</param>
/// <param name="Detail">More about that, for people.</param>
/// <param name="Message">The message. Encrypt it: it can have personal data.</param>
public sealed record SourceMessage(Guid Id, string Source, string? MessageId, DateTimeOffset ReceivedAt, string Outcome, string? Detail, byte[] Message);

/// <summary>What can become of a message.</summary>
public static class MessageOutcomes
{
    /// <summary>It started one or more runs.</summary>
    public const string Started = "started";

    /// <summary>It answered a wait.</summary>
    public const string Answered = "answered";

    /// <summary>It came before, or its wait was answered already.</summary>
    public const string Repeated = "repeated";

    /// <summary>The wait it answers is over.</summary>
    public const string TooLate = "tooLate";

    /// <summary>It is for nobody.</summary>
    public const string Ignored = "ignored";

    /// <summary>Somebody has to look at it.</summary>
    public const string SetAside = "setAside";
}
