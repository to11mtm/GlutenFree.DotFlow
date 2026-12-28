// <copyright file="Contracts.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Processes.Core;
using Processes.Store;
using Processes.Templates;
using Processes.Types;

/// <summary>What a system sends to ask for a decision.</summary>
/// <param name="Type">The task type.</param>
/// <param name="Key">The system's own name for it. The same name again is the same task.</param>
/// <param name="Values">What people see, and perhaps who decides.</param>
/// <param name="Subject">What it is about, if others can be about the same.</param>
/// <param name="Order">Its place among those: a number that grows.</param>
/// <param name="AskedBy">For whom it is asked, such as <c>local:anna</c>.</param>
/// <param name="AnswerTo">Where the answer goes.</param>
/// <param name="CorrelationId">The system's reference.</param>
internal sealed record AskRequest(string Type, string Key, JsonElement Values, string? Subject = null, long? Order = null, string? AskedBy = null, string? AnswerTo = null, string? CorrelationId = null);

/// <summary>What a system gets for that.</summary>
/// <param name="Id">The task.</param>
/// <param name="Status">Where it is.</param>
/// <param name="Content">The fingerprint of what people see. The answer has it too.</param>
/// <param name="TypeVersion">The version of the type that it uses.</param>
/// <param name="Problems">What the page couldn't show. The task can be decided all the same.</param>
internal sealed record AskResponse(Guid Id, string Status, string Content, int TypeVersion, IReadOnlyList<string> Problems);

/// <summary>A task, for the system that asked.</summary>
internal sealed record TaskForSystem(Guid Id, string Type, int TypeVersion, string Status, string? Outcome, bool Agreed, bool WorkFinished, string Content, string? Subject, long? Order, string? CorrelationId, DateTimeOffset CreatedAt, DateTimeOffset? DueAt, IReadOnlyList<HistoryLine> History)
{
    public static TaskForSystem Of(StoredTask t)
        => new(t.Id, t.Task.Type, t.Task.TypeVersion, Texts.Status(t.Task.Status), t.Task.Outcome, t.Task.Agreed, t.Task.WorkFinished, t.Task.Content, t.Task.Subject, t.Task.Order, t.CorrelationId, t.Task.CreatedAt, t.Task.DueAt, [.. t.Events.Select(HistoryLine.Of)]);
}

/// <summary>A task in a list.</summary>
internal sealed record TaskSummary(Guid Id, string Type, string Title, string Summary, string Status, string? AskedBy, DateTimeOffset CreatedAt, DateTimeOffset? DueAt)
{
    public static TaskSummary Of(TaskLine t) => new(t.Id, t.Type, t.Title, t.Summary, Texts.Status(t.Status), t.Asker is null ? null : Names.Of(t.Asker), t.CreatedAt, t.DueAt);
}

/// <summary>A piece of a list.</summary>
/// <param name="Tasks">The tasks.</param>
/// <param name="Next">Send it as <c>after</c> to get the next piece; <c>null</c>: this is the end.</param>
internal sealed record TaskList(IReadOnlyList<TaskSummary> Tasks, string? Next)
{
    public static TaskList Of(TaskPage page) => new([.. page.Lines.Select(TaskSummary.Of)], page.Next);
}

/// <summary>A task, for somebody who decides about it.</summary>
/// <param name="Id">The task.</param>
/// <param name="Type">Its type.</param>
/// <param name="TypeTitle">What people call the type.</param>
/// <param name="Title">The headline.</param>
/// <param name="Status">Where it is.</param>
/// <param name="AskedBy">Who asked.</param>
/// <param name="CreatedAt">When.</param>
/// <param name="DueAt">When it is late.</param>
/// <param name="Outcome">How it was decided.</param>
/// <param name="Need">How many have to agree.</param>
/// <param name="Agreed">How many did.</param>
/// <param name="Page">What it is about.</param>
/// <param name="Values">The values as they were sent, when the page can't show them all; otherwise <c>null</c>.</param>
/// <param name="Content">The fingerprint of what is shown. Send it with the answer.</param>
/// <param name="Answers">What this person can answer. The page shows these buttons and no others.</param>
/// <param name="WhyNot">Why they can't answer.</param>
/// <param name="History">What happened.</param>
internal sealed record TaskForPerson(
    Guid Id,
    string Type,
    string TypeTitle,
    string Title,
    string Status,
    string? AskedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DueAt,
    string? Outcome,
    int Need,
    int Agreed,
    IReadOnlyList<PageBlock> Page,
    JsonElement? Values,
    string Content,
    IReadOnlyList<AnswerButton> Answers,
    string? WhyNot,
    IReadOnlyList<HistoryLine> History);

/// <summary>Something that happened.</summary>
/// <param name="At">When.</param>
/// <param name="What">What: the name of the event.</param>
/// <param name="By">Who.</param>
/// <param name="For">For whom, or to whom.</param>
/// <param name="Outcome">The answer or the decision.</param>
/// <param name="Text">A comment or a reason.</param>
/// <param name="Verified">Whether they had signed in, for answers.</param>
internal sealed record HistoryLine(DateTimeOffset At, string What, string? By = null, string? For = null, string? Outcome = null, string? Text = null, bool? Verified = null)
{
    public static HistoryLine Of(TaskEvent e)
    {
        var line = new HistoryLine(e.At, TaskEventJson.Write(e).Name);
        return e switch
        {
            TaskCreated c => line with { By = c.Asker is null ? null : Names.Of(c.Asker) },
            TaskAnswered a => line with { By = Names.Of(a.By), For = a.For == a.By ? null : Names.Of(a.For), Outcome = a.Outcome, Text = a.Comment, Verified = a.Verified },
            TaskCommented c => line with { By = Names.Of(c.By), Text = c.Text },
            TaskHandedOver h => line with { By = Names.Of(h.By), For = Names.Of(h.To) },
            TaskPeopleRefreshed r => line with { By = r.By is null ? null : Names.Of(r.By), Text = JsonNamingPolicy.CamelCase.ConvertName(r.Reason.ToString()) },
            TaskDecided d => line with { Outcome = d.Outcome },
            TaskWithdrawn w => line with { By = w.By is null ? null : Names.Of(w.By), Text = w.Reason },
            _ => line,
        };
    }
}

/// <summary>What somebody answers.</summary>
/// <param name="Outcome">The answer's key.</param>
/// <param name="Content">The fingerprint of what they saw.</param>
/// <param name="Comment">Their reason.</param>
/// <param name="OnBehalfOf">For whom, if they stand in for somebody.</param>
internal sealed record AnswerRequest(string Outcome, string Content, string? Comment = null, string? OnBehalfOf = null);

/// <summary>A comment, or why something is withdrawn.</summary>
/// <param name="Text">The text.</param>
internal sealed record TextRequest(string Text);

/// <summary>Who gets somebody's place.</summary>
/// <param name="To">The person, such as <c>local:tom</c>.</param>
internal sealed record HandOverRequest(string To);

/// <summary>Values that say who decides now.</summary>
/// <param name="Values">The values; <c>null</c>: those the task was made with.</param>
internal sealed record RefreshRequest(JsonElement? Values = null);

/// <summary>A task type to check or publish.</summary>
/// <param name="Definition">The definition, as JSON.</param>
/// <param name="Page">The template of its page.</param>
/// <param name="Parts">The shared parts that it uses.</param>
/// <param name="UseForOpenTasks">Whether tasks that are open get the new people. What they show stays.</param>
internal sealed record PublishRequest(JsonElement Definition, string Page, IReadOnlyDictionary<string, string>? Parts = null, bool UseForOpenTasks = false)
{
    public TypeSource Source => new(this.Definition.GetRawText(), this.Page, this.Parts ?? new Dictionary<string, string>());
}

/// <summary>What came of publishing.</summary>
/// <param name="Name">The type.</param>
/// <param name="Version">Its current version.</param>
/// <param name="IsNew">Whether this changed something.</param>
/// <param name="Problems">Warnings.</param>
/// <param name="OpenTasksChanged">How many open tasks have other people now.</param>
internal sealed record PublishResponse(string Name, int Version, bool IsNew, IReadOnlyList<TypeProblem> Problems, int OpenTasksChanged);

/// <summary>A task type.</summary>
internal sealed record TypeResponse(string Name, int Version, DateTimeOffset PublishedAt, string PublishedBy, JsonElement Definition, string Page, IReadOnlyDictionary<string, string> Parts);

/// <summary>A part of a page. The text is plain: whoever shows it has to encode it.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(TextPart), "text")]
[JsonDerivedType(typeof(NotePart), "note")]
[JsonDerivedType(typeof(LinkPart), "link")]
[JsonDerivedType(typeof(BarPart), "bar")]
[JsonDerivedType(typeof(FiguresPart), "figures")]
[JsonDerivedType(typeof(FactsPart), "facts")]
[JsonDerivedType(typeof(TablePart), "table")]
[JsonDerivedType(typeof(SectionPart), "section")]
internal abstract record PageBlock
{
    public static IReadOnlyList<PageBlock> Of(IReadOnlyList<Block> blocks) => [.. blocks.Select(Of)];

    private static PageBlock Of(Block block) => block switch
    {
        TextBlock b => new TextPart(b.Text),
        NoteBlock b => new NotePart(b.Text),
        LinkBlock b => new LinkPart(b.Text, b.To.AbsoluteUri),
        BarBlock b => new BarPart(b.Label, b.Share, b.ShareText),
        FiguresBlock b => new FiguresPart(b.Items),
        FactsBlock b => new FactsPart(b.Items),
        TableBlock b => new TablePart(b.Headings, b.Rows, b.More),
        SectionBlock b => new SectionPart(b.Title, Of(b.Blocks)),
        _ => throw new InvalidOperationException($"{block.GetType().Name} has no form for the API."),
    };
}

internal sealed record TextPart(string Text) : PageBlock;

internal sealed record NotePart(string Text) : PageBlock;

internal sealed record LinkPart(string Text, string To) : PageBlock;

internal sealed record BarPart(string Label, decimal Share, string ShareText) : PageBlock;

internal sealed record FiguresPart(IReadOnlyList<LabelledValue> Items) : PageBlock;

internal sealed record FactsPart(IReadOnlyList<LabelledValue> Items) : PageBlock;

internal sealed record TablePart(IReadOnlyList<string> Headings, IReadOnlyList<IReadOnlyList<string>> Rows, int More) : PageBlock;

internal sealed record SectionPart(string Title, IReadOnlyList<PageBlock> Blocks) : PageBlock;

/// <summary>Names that programs read.</summary>
internal static class Texts
{
    public static string Status(TaskStatus status) => JsonNamingPolicy.CamelCase.ConvertName(status.ToString());
}
