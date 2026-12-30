// <copyright file="Words.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api.Pages;

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Processes.Core;
using Processes.Store;
using Processes.Types;

/// <summary>How the pages say things.</summary>
internal static class Words
{
    /// <summary>Says until when something has to be decided.</summary>
    /// <param name="due">When.</param>
    /// <param name="now">The time.</param>
    /// <returns>The text, and whether it is late.</returns>
    public static (string Text, bool IsLate) Due(DateTimeOffset due, DateTimeOffset now) => due <= now ? ($"late since {Length(now - due)}", true) : ($"due in {Length(due - now)}", false);

    /// <summary>Says how long something is, roughly.</summary>
    /// <param name="time">How long.</param>
    /// <returns>The text.</returns>
    public static string Length(TimeSpan time) => time switch
    {
        { TotalMinutes: < 1.5 } => "a minute",
        { TotalMinutes: < 90 } => $"{Math.Round(time.TotalMinutes)} minutes",
        { TotalHours: < 36 } => $"{Math.Round(time.TotalHours)} hours",
        _ => $"{Math.Round(time.TotalDays)} days",
    };

    public static string Status(string status) => status switch
    {
        "open" => "Waits for a decision",
        "queued" => "Waits for another one about the same",
        "decided" => "Decided",
        "withdrawn" => "Not needed any more",
        "replaced" => "Replaced by a newer one",
        _ => status,
    };

    /// <summary>Says what happened.</summary>
    /// <param name="line">The event.</param>
    /// <param name="name">Says who somebody is.</param>
    /// <param name="answer">Says what an answer is called.</param>
    /// <returns>A sentence.</returns>
    public static string History(HistoryLine line, Func<string?, string> name, Func<string?, string> answer) => line.What switch
    {
        "created" => line.By is null ? "Asked for" : $"{name(line.By)} asked for it",
        "opened" => "Ready to be decided",
        "answered" => $"{name(line.By)}{(line.For is null ? string.Empty : $" for {name(line.For)}")}: {answer(line.Outcome)}{(line.Verified == false ? " (without signing in)" : string.Empty)}",
        "commented" => $"{name(line.By)} wrote",
        "handed-over" => $"{name(line.By)} handed it to {name(line.For)}",
        "escalated" => "After the rejection, others are asked",
        "people-refreshed" => $"It was looked up again who decides{(line.By is null ? string.Empty : $", by {name(line.By)}")}",
        "also-asked" => "It is late, so others are asked too",
        "reminded" => "Reminded",
        "decided" => $"Decided: {answer(line.Outcome)}",
        "work-finished" => "The work is done",
        "withdrawn" => "Not needed any more",
        "replaced" => "Replaced by a newer one",
        "caller-told" => line.Text is null ? "The answer reached whoever asked, or nobody waits for it any more" : "The answer couldn't be delivered",
        _ => line.What,
    };

    /// <summary>Says when a day begins somewhere.</summary>
    /// <param name="day">The day.</param>
    /// <param name="zone">Where, as browsers name it. Without one it is UTC.</param>
    /// <returns>When.</returns>
    public static DateTimeOffset Midnight(DateOnly day, string? zone)
    {
        var there = zone is not null && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var known) ? known : TimeZoneInfo.Utc;
        var time = day.ToDateTime(TimeOnly.MinValue);

        // Where the clock changes at midnight, that time doesn't exist.
        time = there.IsInvalidTime(time) ? time.AddHours(1) : time;
        return new DateTimeOffset(time, there.GetUtcOffset(time)).ToUniversalTime();
    }

    public static string Utc(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    /// <summary>Finds out what people are called.</summary>
    /// <param name="store">The people.</param>
    /// <param name="ids">Who.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Says for an id what they are called. Whoever isn't known, or was erased, keeps the id.</returns>
    public static async Task<Func<string?, string>> NamesAsync(PeopleStore store, IEnumerable<string?> ids, CancellationToken ct)
    {
        var people = ids.Distinct().Select(i => Names.TryPerson(i, out var p) ? p : null).OfType<PersonRef>().ToArray();
        var known = people.Length == 0 ? [] : (await store.OfAsync(Audience.Of(people), 1000, true, ct)).ToDictionary(p => Names.Of(p.Seat.Person), p => p.Name);
        return id => id is null ? string.Empty : known.GetValueOrDefault(id, id);
    }
}
