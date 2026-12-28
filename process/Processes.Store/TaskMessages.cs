// <copyright file="TaskMessages.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Store;

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Processes.Core;

/// <summary>Something that has to be sent because of what happened to a task.</summary>
/// <param name="Kind"><see cref="TaskMessages.Answer"/> or <see cref="TaskMessages.Mail"/>.</param>
/// <param name="Json">Its content.</param>
public sealed record TaskMessage(string Kind, string Json);

/// <summary>What a caller is told when a task has ended.</summary>
/// <param name="TaskId">The task.</param>
/// <param name="Outcome">The outcome, <c>withdrawn</c> or <c>replaced</c>.</param>
/// <param name="Agreed">Whether to go on.</param>
/// <param name="Content">The fingerprint of what was decided about.</param>
/// <param name="By">Who answered with that outcome, in the last round.</param>
/// <param name="Comment">The last reason given with it.</param>
public sealed record AnswerMessage(Guid TaskId, string Outcome, bool Agreed, string Content, IReadOnlyList<AnsweredBy> By, string? Comment);

/// <summary>Who answered.</summary>
/// <param name="Person">Who.</param>
/// <param name="For">For whom; <c>null</c>: themselves.</param>
/// <param name="At">When.</param>
/// <param name="Verified">Whether they had signed in.</param>
public sealed record AnsweredBy(PersonRef Person, PersonRef? For, DateTimeOffset At, bool Verified);

/// <summary>That something happened which people are told about. Who, is looked up when it is sent: groups change.</summary>
/// <param name="TaskId">The task.</param>
/// <param name="Why">The event that caused it.</param>
/// <param name="Version">How many events the task had with it.</param>
public sealed record MailMessage(Guid TaskId, string Why, int Version);

/// <summary>A mail to one person. Each has their own, so that one bad address holds nobody up.</summary>
/// <param name="TaskId">The task.</param>
/// <param name="Why">The event that caused it.</param>
/// <param name="Provider">Where the person's id comes from.</param>
/// <param name="Id">The person's id.</param>
public sealed record MailToMessage(Guid TaskId, string Why, string Provider, string Id);

/// <summary>Says what has to be sent. It is stored with the events, so nothing that happened is forgotten and nothing is sent for what didn't.</summary>
public static class TaskMessages
{
    /// <summary>The caller is told how it ended.</summary>
    public const string Answer = "answer";

    /// <summary>People are told that they are asked.</summary>
    public const string Mail = "mail";

    /// <summary>One of them is told.</summary>
    public const string MailTo = "mail-to";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Says what has to be sent.</summary>
    /// <param name="id">The task.</param>
    /// <param name="after">The task after the events.</param>
    /// <param name="all">All of its events.</param>
    /// <param name="fresh">How many of them are new, at the end.</param>
    /// <param name="hasCaller">Whether somebody waits for the answer.</param>
    /// <returns>The messages.</returns>
    public static IReadOnlyList<TaskMessage> From(Guid id, TaskState after, IReadOnlyList<TaskEvent> all, int fresh, bool hasCaller)
    {
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(all);
        var messages = new List<TaskMessage>();
        for (var i = all.Count - fresh; i < all.Count; i++)
        {
            var e = all[i];
            if (!after.HasEnded && e is TaskOpened or TaskEscalated or TaskHandedOver or TaskAlsoAsked or TaskReminded or TaskPeopleRefreshed { Reason: not RefreshReason.Schedule })
            {
                messages.Add(new TaskMessage(Mail, JsonSerializer.Serialize(new MailMessage(id, TaskEventJson.Write(e).Name, i + 1), Options)));
            }
            else if (hasCaller && e is TaskDecided or TaskWithdrawn or TaskReplaced)
            {
                messages.Add(new TaskMessage(Answer, JsonSerializer.Serialize(Ending(id, after, all, e), Options)));
            }
        }

        // Asking others and reminding happen together. The last one goes to all of them.
        return messages.Count(m => m.Kind == Mail) < 2 ? messages : [messages.Last(m => m.Kind == Mail), .. messages.Where(m => m.Kind != Mail)];
    }

    /// <summary>Writes the content of a message.</summary>
    /// <typeparam name="T">Its type.</typeparam>
    /// <param name="message">The message.</param>
    /// <returns>The content.</returns>
    public static string Write<T>(T message)
        where T : class
        => JsonSerializer.Serialize(message, Options);

    /// <summary>Reads the content of a message.</summary>
    /// <typeparam name="T">Its type.</typeparam>
    /// <param name="json">The content.</param>
    /// <returns>The message.</returns>
    public static T Read<T>(string json)
        where T : class
        => JsonSerializer.Deserialize<T>(json, Options) ?? throw new JsonException("The message is empty.");

    private static AnswerMessage Ending(Guid id, TaskState after, IReadOnlyList<TaskEvent> all, TaskEvent e)
    {
        if (e is not TaskDecided decided)
        {
            return new AnswerMessage(id, e is TaskReplaced ? "replaced" : "withdrawn", false, after.Content, [], (e as TaskWithdrawn)?.Reason);
        }

        // Those who made it so: who agreed, or who rejected it (the outcome can have another name then).
        var answers = all.OfType<TaskAnswered>().Where(a => after.Counting.Any(c => c.By == a.By && c.For == a.For && c.Outcome == a.Outcome)
            && after.Rules.Outcomes.Any(o => o.Key == a.Outcome && o.Agrees == decided.Agrees)).ToList();
        return new AnswerMessage(
            id,
            decided.Outcome,
            decided.Agrees,
            after.Content,
            [.. answers.Select(a => new AnsweredBy(a.By, a.For == a.By ? null : a.For, a.At, a.Verified))],
            answers.LastOrDefault(a => a.Comment is not null)?.Comment);
    }
}
