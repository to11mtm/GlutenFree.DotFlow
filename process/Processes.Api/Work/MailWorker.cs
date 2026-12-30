// <copyright file="MailWorker.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api.Work;

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MailKit;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Logging;
using MimeKit;
using Processes.Core;
using Processes.Store;
using Processes.Templates;

/// <summary>Finds out who has to be told about something, and makes a mail for each of them.</summary>
internal sealed class MailSplitter(ProcessesDatabase database, Settings settings, Bell bell, TimeProvider time, ILogger<MailSplitter> logger) : Worker(settings, bell, logger)
{
    /// <summary>The most people who get a mail about one thing.</summary>
    public const int MostPeople = 1000;

    private readonly PendingWork work = new(database);

    /// <summary>Says who is told about an event: whoever can decide now and couldn't before it. A reminder goes to all who still can.</summary>
    /// <param name="events">The events of the task, up to now.</param>
    /// <param name="message">What happened.</param>
    /// <param name="known">The people who may be asked.</param>
    /// <returns>Those of them who are told.</returns>
    public static IReadOnlyList<KnownPerson> Whom(IReadOnlyList<TaskEvent> events, MailMessage message, IReadOnlyList<(KnownPerson Person, IReadOnlyList<Seat> StandsInFor)> known)
    {
        var now = TaskState.From(events);
        var before = message.Version > 1 && message.Why != "reminded" ? TaskState.From(events.Take(message.Version - 1)) : null;
        return [.. known.Select(k => (k.Person, Actor: new Actor(k.Person.Seat, k.StandsInFor))).Where(k => k.Person.Email is not null && CanDecide(now, k.Actor) && (before is null || !CanDecide(before, k.Actor))).Select(k => k.Person)];
    }

    /// <inheritdoc/>
    public override async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var messages = await this.work.TakeMessagesAsync(TaskMessages.Mail, 50, TimeSpan.FromMinutes(1), now, ct);
        foreach (var message in messages)
        {
            var about = TaskMessages.Read<MailMessage>(message.Json);

            // Without a mail server there is nobody to tell. Keeping these would send old news when one is set up.
            var whom = this.Settings.Mail is null ? [] : await this.WhomAsync(message, about, ct);
            await this.work.SplitAsync(
                message,
                TaskMessages.MailTo,
                [.. whom.Select(p => TaskMessages.Write(new MailToMessage(message.Task, about.Why, p.Seat.Person.Provider, p.Seat.Person.Id)))],
                now,
                ct);
        }

        if (messages.Count > 0)
        {
            this.Bell.Ring();
        }

        return messages.Count;
    }

    private static bool CanDecide(TaskState task, Actor actor)
        => task.Status == Core.TaskStatus.Open
            && task.Rules.Outcomes.Any(o => TaskDecisions.Answer(task, actor, o.Key, "-", DateTimeOffset.UnixEpoch) is { Refused: null, Events.Count: > 0 });

    private async Task<IReadOnlyList<KnownPerson>> WhomAsync(OutgoingMessage message, MailMessage about, CancellationToken ct)
    {
        if (await new TaskStore(database, message.Tenant).ReadAsync(message.Task, ct) is not { Task.HasEnded: false } task)
        {
            return [];
        }

        var people = new PeopleStore(database, message.Tenant);
        var known = await people.OfAsync(task.Task.Who, MostPeople, ct: ct);
        if (known.Count >= MostPeople)
        {
            logger.LogWarning("More than {Most} people are asked about task {Task}. Only the first ones get a mail", MostPeople, message.Task);
        }

        // Whoever stands in for one of them gets one too, once.
        var seats = known.ToDictionary(k => k.Seat.Person, k => k.Seat);
        var deputies = (await people.DeputiesAsync(seats.Keys, time.GetUtcNow(), ct)).ToLookup(d => d.Deputy.Seat.Person);
        var all = known.Concat(deputies.Select(d => d.First().Deputy)).DistinctBy(p => p.Seat.Person)
            .Select(p => (p, (IReadOnlyList<Seat>)[.. deputies[p.Seat.Person].Select(d => seats[d.For])])).ToList();
        return Whom(task.Events, about, all);
    }
}

/// <summary>Sends mails, each to one person.</summary>
internal sealed class MailWorker(ProcessesDatabase database, Settings settings, Bell bell, TypeCatalog catalog, TimeProvider time, ILogger<MailWorker> logger) : Worker(settings, bell, logger)
{
    private static readonly TimeSpan Slowest = TimeSpan.FromSeconds(30);

    private readonly PendingWork work = new(database);
    private readonly MailSettings? mail = settings.Mail;

    /// <summary>Makes a mail about a task.</summary>
    /// <param name="mail">How mails are sent.</param>
    /// <param name="task">The task.</param>
    /// <param name="page">What it is about.</param>
    /// <param name="why">The event that caused it.</param>
    /// <param name="to">Whom it is to.</param>
    /// <param name="now">The time.</param>
    /// <returns>The mail.</returns>
    public static MimeMessage Make(MailSettings mail, StoredTask task, RenderedPage page, string why, KnownPerson to, DateTimeOffset now)
    {
        var reason = why switch
        {
            "reminded" => "This is a reminder. Your decision is still needed",
            "handed-over" => "Somebody handed this to you, because you can decide it",
            "escalated" => "This was rejected, and now your decision is needed",
            _ => "Your decision is needed",
        };
        var due = task.Task.DueAt is { } at ? at < now ? $" It was due on {at:yyyy-MM-dd HH:mm} UTC." : $" It is due on {at:yyyy-MM-dd HH:mm} UTC." : string.Empty;
        var message = new MimeMessage { Subject = OneLine((why == "reminded" ? "Reminder: " : string.Empty) + task.Title), Date = now };
        message.From.Add(mail.From);
        message.To.Add(new MailboxAddress(to.Name, to.Email!));

        // Answers to it and out-of-office replies help nobody.
        message.Headers.Add("Auto-Submitted", "auto-generated");
        message.Headers.Add("X-Auto-Response-Suppress", "All");
        message.Body = new TextPart("plain")
        {
            Text = $"{reason}.{due}\n\n{(task.Summary.Length > 0 ? task.Summary + "\n\n" : string.Empty)}{PlainText.Write(page)}\n\nLook at it and decide:\n{new Uri(mail.PublicUrl, $"tasks/{task.Id}")}\n\nYou decide after signing in, not by answering this mail.\n",
        };
        return message;
    }

    /// <inheritdoc/>
    public override async Task<int> RunOnceAsync(CancellationToken ct)
    {
        if (this.mail is null)
        {
            return 0;
        }

        // One connection for all of them. Few at a time, so that they are done before they would be handed out again.
        var messages = await this.work.TakeMessagesAsync(TaskMessages.MailTo, 20, TimeSpan.FromMinutes(12), time.GetUtcNow(), ct);
        if (messages.Count == 0)
        {
            return 0;
        }

        using var client = new SmtpClient { Timeout = (int)Slowest.TotalMilliseconds };
        foreach (var message in messages)
        {
            var error = await this.SendAsync(client, message, ct);
            if (error is null)
            {
                await this.work.SentAsync([message.Id], ct);
                continue;
            }

            var again = error.Value.Final ? null : Retry.After(message.Attempt, message.CreatedAt, time.GetUtcNow());
            logger.LogWarning("A mail about task {Task} couldn't be sent: {Error}. {Next}", message.Task, error.Value.Text, again is { } at ? $"Trying again at {at:u}" : "Given up");
            await this.work.FailedAsync(message.Id, error.Value.Text, again, ct);
        }

        if (client.IsConnected)
        {
            await client.DisconnectAsync(true, ct);
        }

        return messages.Count;
    }

    private static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // Null: it was sent, or isn't needed any more. While the mail server was down, somebody can have decided.
    private async Task<(string Text, bool Final)?> SendAsync(SmtpClient client, OutgoingMessage message, CancellationToken ct)
    {
        var to = TaskMessages.Read<MailToMessage>(message.Json);
        var person = new PersonRef(to.Provider, to.Id);
        if (await new TaskStore(database, message.Tenant).ReadAsync(message.Task, ct) is not { Task.HasEnded: false } task
            || task.Task.HasAnswered(person)
            || await new PeopleStore(database, message.Tenant).OfAsync(Audience.Of(person), 1, ct: ct) is not [{ Email: not null } known]
            || await catalog.GetAsync(message.Tenant, task.Task.Type, task.Task.TypeVersion, ct) is not { } type)
        {
            return null;
        }

        if (!MailboxAddress.TryParse(known.Email, out _))
        {
            return ("The person has an address that isn't one.", true);
        }

        try
        {
            if (!client.IsConnected)
            {
                await client.ConnectAsync(this.mail!.Host, this.mail.Port, this.mail.Security, ct);
                if (this.mail.User.Length > 0)
                {
                    await client.AuthenticateAsync(this.mail.User, this.mail.Password, ct);
                }
            }

            using var mail = Make(this.mail!, task, type.Show(System.Text.Json.JsonElement.Parse(task.Content)), to.Why, known, time.GetUtcNow());
            await client.SendAsync(mail, ct);
            return null;
        }
        catch (SmtpCommandException e)
        {
            // 5xx for this address: it won't get better. Others can still be sent.
            return ($"The mail server answered {(int)e.StatusCode}.", e.ErrorCode is SmtpErrorCode.RecipientNotAccepted && (int)e.StatusCode is >= 500 and < 600);
        }
        catch (Exception e) when (e is ProtocolException or MailKit.Security.AuthenticationException or System.IO.IOException or System.Net.Sockets.SocketException or MailKit.Security.SslHandshakeException or TimeoutException)
        {
            return ($"The mail server can't be used ({e.GetType().Name}).", false);
        }
    }
}
