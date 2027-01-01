// <copyright file="MessageRouter.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Messages;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Workflow.Api.Execution;
using Workflow.Core.Abstractions;
using Workflow.Core.Models;
using Workflow.Engine.Messages;
using Workflow.Messaging;
using Workflow.Persistence.Abstractions;

/// <summary>What a rule makes of a message.</summary>
/// <param name="Kind"><c>start</c> or <c>answer</c>.</param>
/// <param name="Target">The workflow's id, or the type of waits.</param>
/// <param name="Name">What people see.</param>
/// <param name="Fits">Whether the message is for it.</param>
/// <param name="Problem">Why it can't be used, or why it doesn't fit.</param>
public sealed record RuleCheck(string Kind, string Target, string Name, bool Fits, string? Problem = null)
{
    /// <summary>A rule that starts a workflow.</summary>
    public const string Start = "start";

    /// <summary>A rule that answers waits.</summary>
    public const string Answer = "answer";

    /// <summary>Gets a value indicating whether an administrator has limited the source to other workflows.</summary>
    public bool Limited { get; init; }

    /// <summary>Gets a value indicating whether the rule has an <c>only if</c> that says it is for this message.</summary>
    public bool SaysSo { get; init; }

    /// <summary>Gets the reference that an answer has.</summary>
    public string? Reference { get; init; }

    /// <summary>Gets the wait that it answers.</summary>
    public ApprovalHolder? Wait { get; init; }

    /// <summary>Gets what the run gets.</summary>
    public JsonElement? Payload { get; init; }
}

/// <summary>What a message does, before it does it.</summary>
/// <param name="MessageId">The sender's id.</param>
/// <param name="Checks">What each rule makes of it.</param>
/// <param name="Problem">Why nobody can use it, so that it is set aside; <c>null</c>: nothing is wrong.</param>
public sealed record MessagePlan(string? MessageId, IReadOnlyList<RuleCheck> Checks, string? Problem);

/// <summary>What a message did.</summary>
/// <param name="Verdict">What to tell the sender.</param>
/// <param name="Outcome">One of <see cref="MessageOutcomes"/>; <c>null</c>: it has to be sent again.</param>
/// <param name="Detail">More about it, for people.</param>
public sealed record MessageResult(MessageVerdict Verdict, string? Outcome, string? Detail);

/// <summary>
/// Decides what a message does, whatever it came by: it starts workflows, or answers a wait
/// (docs/architecture/plans/15a-approvals-and-triggers.md, T3).
/// </summary>
/// <remarks>
/// A message is taken only after the run or the answer is stored. One that comes again has the same id, and finds the run that it started.
/// There is no "answer, or else start": after a run has ended, a repeated answer would start another one.
/// </remarks>
public sealed class MessageRouter
{
    /// <summary>How many messages of each source are kept, besides those that were set aside.</summary>
    public const int Kept = 20;

    /// <summary>How long a message is kept at most.</summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(30);

    /// <summary>
    /// From this delivery on, a message that causes an error is set aside. It takes about 25 minutes until then, which is longer than most
    /// disturbances, and ends what would fail for ever.
    /// </summary>
    public const int TriedEnough = 10;

    private const int LongestId = 200;

    private readonly IMessageSourceStore store;
    private readonly IWaitTypeStore types;
    private readonly MessageSourceService sources;
    private readonly MessageKinds kinds;
    private readonly WaitAnswerService answers;
    private readonly IWorkflowExecutionService runs;
    private readonly IExecutionHistoryRepository history;
    private readonly IExpressionEvaluator expressions;
    private readonly ILogger<MessageRouter> logger;

    /// <summary>Initializes a new instance of the <see cref="MessageRouter"/> class.</summary>
    /// <param name="store">The sources and their messages.</param>
    /// <param name="types">The types of waits.</param>
    /// <param name="sources">Reads sources and who uses them.</param>
    /// <param name="kinds">Know where a message's id is.</param>
    /// <param name="answers">Takes answers.</param>
    /// <param name="runs">Starts runs.</param>
    /// <param name="history">The runs.</param>
    /// <param name="expressions">Evaluates the rules.</param>
    /// <param name="logger">The logger.</param>
    public MessageRouter(
        IMessageSourceStore store,
        IWaitTypeStore types,
        MessageSourceService sources,
        MessageKinds kinds,
        WaitAnswerService answers,
        IWorkflowExecutionService runs,
        IExecutionHistoryRepository history,
        IExpressionEvaluator expressions,
        ILogger<MessageRouter> logger)
    {
        this.store = store;
        this.types = types;
        this.sources = sources;
        this.kinds = kinds;
        this.answers = answers;
        this.runs = runs;
        this.history = history;
        this.expressions = expressions;
        this.logger = logger;
    }

    /// <summary>Finds out what a message does, without doing it.</summary>
    /// <param name="source">The source.</param>
    /// <param name="message">The message.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The plan.</returns>
    public async Task<MessagePlan> PlanAsync(MessageSource source, IncomingMessage message, CancellationToken ct = default)
    {
        var variables = message.ToVariables();
        var settings = this.sources.SettingsOf(source);
        var id = Shorten(settings is null ? null : await this.IdOfAsync(source, settings, variables, ct).ConfigureAwait(false) ?? message.Id);
        var checks = new List<RuleCheck>();
        foreach (var workflow in await this.sources.WorkflowsOfAsync(source.Id, ct).ConfigureAwait(false))
        {
            var check = new RuleCheck(RuleCheck.Start, workflow.Id.ToString(), workflow.Name, Fits: false);
            if (source.Workflows is { } allowed && !allowed.Contains(workflow.Id))
            {
                checks.Add(check with { Limited = true, Problem = "An administrator has limited the source to other workflows." });
                continue;
            }

            var onlyIf = MessageTrigger.SettingOf(MessageTrigger.StepOf(workflow)!, MessageTrigger.OnlyIfProperty);
            checks.Add(await this.FitsAsync(check, onlyIf, variables, ct).ConfigureAwait(false));
        }

        foreach (var type in await this.types.ListAsync(ct).ConfigureAwait(false))
        {
            foreach (var rule in type.Answers.Where(a => a.Source == source.Id))
            {
                var check = await this.FitsAsync(new RuleCheck(RuleCheck.Answer, type.Id, type.DisplayName ?? type.Id, Fits: false), rule.OnlyIf, variables, ct).ConfigureAwait(false);
                checks.Add(check.Fits ? await this.AnswerOfAsync(check, rule, variables, ct).ConfigureAwait(false) : check);
            }
        }

        // One source can carry requests and answers. What has no reference is no answer, if it is something else. With nothing else it stays
        // one, so that an answer whose reference got lost is noticed.
        if (checks.Exists(c => c is { Kind: RuleCheck.Start, Fits: true }))
        {
            checks = checks.Select(c => c is { Kind: RuleCheck.Answer, Fits: true, Reference: null, SaysSo: false } ? c with { Fits = false, Problem = null } : c).ToList();
        }

        return new MessagePlan(id, checks, ProblemOf(checks));
    }

    /// <summary>Takes a message.</summary>
    /// <param name="source">The source.</param>
    /// <param name="message">The message.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What became of it.</returns>
    public async Task<MessageResult> HandleAsync(MessageSource source, IncomingMessage message, CancellationToken ct = default)
    {
        if (message.Size > IncomingMessage.MaxBytes)
        {
            var large = new MessageResult(MessageVerdict.SetAside, MessageOutcomes.SetAside, $"It has {message.Size} bytes. A message can have {IncomingMessage.MaxBytes}.");
            return await this.KeepAsync(source, Shorten(message.Id), message, large, ct).ConfigureAwait(false);
        }

        MessagePlan plan;
        MessageResult result;
        try
        {
            plan = await this.PlanAsync(source, message, ct).ConfigureAwait(false);
            result = plan.Problem is not null
                ? await this.UnusableAsync(source, plan, ct).ConfigureAwait(false)
                : plan.Checks.FirstOrDefault(c => c is { Kind: RuleCheck.Answer, Fits: true, Wait: not null }) is { } answer
                ? await this.AnswerAsync(source, answer, ct).ConfigureAwait(false)
                : await this.StartAsync(source, plan, message, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            this.logger.LogError(ex, "A message of {Source} could not be dealt with. It has to be sent again", source.Id);
            return message.Attempt < TriedEnough
                ? new MessageResult(MessageVerdict.Later, null, null)
                : await this.KeepAsync(
                    source, Shorten(message.Id), message, new MessageResult(MessageVerdict.SetAside, MessageOutcomes.SetAside, $"It failed {message.Attempt} times: {ex.Message}"), ct).ConfigureAwait(false);
        }

        return result.Outcome is null ? result : await this.KeepAsync(source, plan.MessageId, message, result, ct).ConfigureAwait(false);
    }

    // Why it can't be told what to do; null: it can.
    private static string? ProblemOf(IReadOnlyList<RuleCheck> checks)
    {
        var fitting = checks.Where(c => c.Fits).ToList();
        if (fitting.Count == 0)
        {
            // A mistake in a rule must not make messages disappear.
            return checks.FirstOrDefault(c => c.Problem is not null && !c.Limited) is { } wrong ? $"{Named(wrong)} can't be checked. {wrong.Problem}" : null;
        }

        var answers = fitting.Where(c => c.Kind == RuleCheck.Answer).ToList();
        if (answers.Count == 0)
        {
            return null;
        }

        if (answers.Count < fitting.Count)
        {
            return $"It fits the start of '{fitting.First(c => c.Kind == RuleCheck.Start).Name}' and the answer to '{answers[0].Target}'. Use 'only if' to tell starts and answers apart.";
        }

        // Several types can share a source: the reference belongs to a wait of one of them.
        return answers.Count(c => c.Wait is not null) switch
        {
            0 => answers[0].Problem,
            1 => answers.First(c => c.Wait is not null).Problem,
            _ => $"It answers waits of several types: {string.Join(", ", answers.Where(c => c.Wait is not null).Select(c => c.Target))}.",
        };
    }

    private static string? Shorten(string? id) => id is { Length: > LongestId } ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))) : id;

    private static string Named(RuleCheck check) => check.Kind == RuleCheck.Start ? $"The start of '{check.Name}'" : $"The answer to '{check.Target}'";

    private static string? TextOf(object? value) => value switch
    {
        null => null,
        string text => text.Trim() is { Length: > 0 } some ? some : null,
        bool => null,
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => null,
    };

    private async Task<string?> IdOfAsync(MessageSource source, KindSettings settings, IReadOnlyDictionary<string, object?> variables, CancellationToken ct)
    {
        if ((settings[MessageFields.IdFrom] ?? this.kinds.Source(source.Kind)?.IdFrom(settings)) is not { } where)
        {
            return null;
        }

        try
        {
            return TextOf(await this.expressions.EvaluateAsync(where, variables, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is ExpressionParseException or ExpressionRuntimeException)
        {
            return null;
        }
    }

    private async Task<RuleCheck> FitsAsync(RuleCheck check, string? onlyIf, IReadOnlyDictionary<string, object?> variables, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(onlyIf))
        {
            return check with { Fits = true };
        }

        var (said, problem) = await this.AskAsync(onlyIf, "only if", variables, ct).ConfigureAwait(false);
        return check with { Fits = said == true, SaysSo = said == true, Problem = problem };
    }

    // Yes, no, or why it is neither.
    private async Task<(bool? Said, string? Problem)> AskAsync(string expression, string name, IReadOnlyDictionary<string, object?> variables, CancellationToken ct)
    {
        try
        {
            return await this.expressions.EvaluateAsync(expression, variables, ct).ConfigureAwait(false) is bool said
                ? (said, null)
                : (null, $"'{name}' has to be true or false.");
        }
        catch (Exception ex) when (ex is ExpressionParseException or ExpressionRuntimeException)
        {
            return (null, $"'{name}': {ReasonOf(ex)}");
        }
    }

    private static string ReasonOf(Exception ex) => ex switch
    {
        ExpressionParseException parse => parse.Reason,
        ExpressionRuntimeException run => run.Reason,
        _ => ex.Message,
    };

    private async Task<RuleCheck> AnswerOfAsync(RuleCheck check, AnswerRule rule, IReadOnlyDictionary<string, object?> variables, CancellationToken ct)
    {
        string? reference;
        try
        {
            reference = TextOf(await this.expressions.EvaluateAsync(rule.ReferenceFrom, variables, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is ExpressionParseException or ExpressionRuntimeException)
        {
            return check with { Problem = $"The reference can't be read: {ReasonOf(ex)}" };
        }

        if (reference is null)
        {
            return check with { Problem = $"It has no reference at '{rule.ReferenceFrom}'." };
        }

        var wait = await this.answers.FindAsync(check.Target, reference, ct).ConfigureAwait(false);
        check = check with { Reference = reference, Wait = wait, Problem = wait is null ? $"Nobody waits for the reference '{reference}'." : null };
        try
        {
            var answer = await this.expressions.EvaluateObjectAsync(string.IsNullOrWhiteSpace(rule.AnswerFrom) ? "body" : rule.AnswerFrom, variables, ct).ConfigureAwait(false);
            if (rule.YesIf is null || rule.NoIf is null)
            {
                return check with { Payload = answer };
            }

            var (yes, wrongYes) = await this.AskAsync(rule.YesIf, "yes if", variables, ct).ConfigureAwait(false);
            var (no, wrongNo) = await this.AskAsync(rule.NoIf, "no if", variables, ct).ConfigureAwait(false);
            if ((wrongYes ?? wrongNo) is { } wrong)
            {
                return check with { Problem = check.Problem ?? wrong };
            }

            return yes == no
                ? check with { Problem = check.Problem ?? (yes == true ? "It is a yes and a no at once." : "It is neither a yes nor a no.") }
                : check with { Payload = Decided(answer, yes!.Value) };
        }
        catch (Exception ex) when (ex is ExpressionParseException or ExpressionRuntimeException)
        {
            return check with { Problem = check.Problem ?? $"The answer can't be read: {ReasonOf(ex)}" };
        }
    }

    // What was sent, with a yes or no that everybody understands.
    private static JsonElement Decided(JsonElement answer, bool yes)
    {
        var all = new Dictionary<string, object?> { [ApprovalAnswer.ApprovedField] = yes };
        if (answer.ValueKind != JsonValueKind.Object)
        {
            all["answer"] = answer;
            return JsonSerializer.SerializeToElement(all);
        }

        foreach (var property in answer.EnumerateObject().Where(p => p.Name is not (ApprovalAnswer.ApprovedField or ApprovalAnswer.AgreedField)))
        {
            all[property.Name] = property.Value;
        }

        return JsonSerializer.SerializeToElement(all);
    }

    // Before somebody has to look: a message that did its work already, or whose run is over, is no mystery.
    private async Task<MessageResult> UnusableAsync(MessageSource source, MessagePlan plan, CancellationToken ct)
    {
        var lost = plan.Checks.FirstOrDefault(c => c is { Kind: RuleCheck.Answer, Fits: true, Wait: null, Reference: not null });
        if (lost is not null && plan.Checks.All(c => !c.Fits || c.Kind == RuleCheck.Answer))
        {
            if (plan.MessageId is not null
                && await this.store.FindMessageAsync(source.Id, plan.MessageId, ct).ConfigureAwait(false) is { Outcome: MessageOutcomes.Answered or MessageOutcomes.Repeated } before)
            {
                return new MessageResult(MessageVerdict.Done, MessageOutcomes.Repeated, before.Detail);
            }

            var slash = lost.Reference!.IndexOf('/', StringComparison.Ordinal);
            if (slash > 0 && Guid.TryParse(lost.Reference.AsSpan(0, slash), out var run)
                && await this.history.GetExecutionSummaryAsync(run, ct).ConfigureAwait(false) is { State: ExecutionState.Completed or ExecutionState.Failed or ExecutionState.Cancelled })
            {
                return new MessageResult(MessageVerdict.Done, MessageOutcomes.TooLate, $"Run {run} is over.");
            }
        }

        return new MessageResult(MessageVerdict.SetAside, MessageOutcomes.SetAside, plan.Problem);
    }

    private async Task<MessageResult> AnswerAsync(MessageSource source, RuleCheck answer, CancellationToken ct)
    {
        var wait = answer.Wait!;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(answer.Payload);
        var result = await this.answers.AnswerAsync(wait.ExecutionId, wait.NodeId, bytes, Answerer.ByMessage(source.Id), ct).ConfigureAwait(false);
        var where = $"'{wait.NodeId}' of run {wait.ExecutionId}";
        return result.Status switch
        {
            AnswerStatus.Stored => new MessageResult(MessageVerdict.Done, MessageOutcomes.Answered, $"It answered {where}."),
            AnswerStatus.AlreadyAnswered => new MessageResult(MessageVerdict.Done, MessageOutcomes.Repeated, $"There already was an answer to {where}."),
            AnswerStatus.TimedOut or AnswerStatus.RunOver or AnswerStatus.Replaced => new MessageResult(MessageVerdict.Done, MessageOutcomes.TooLate, $"{result.Reason} It was for {where}."),
            AnswerStatus.StoreDown => new MessageResult(MessageVerdict.Later, null, null),
            _ => new MessageResult(MessageVerdict.SetAside, MessageOutcomes.SetAside, $"{result.Reason} It was for {where}."),
        };
    }

    private async Task<MessageResult> StartAsync(MessageSource source, MessagePlan plan, IncomingMessage message, CancellationToken ct)
    {
        var fitting = plan.Checks.Where(c => c is { Kind: RuleCheck.Start, Fits: true }).ToList();
        if (fitting.Count == 0)
        {
            return new MessageResult(MessageVerdict.Done, MessageOutcomes.Ignored, plan.Checks.Count == 0 ? "No workflow and no type uses this source." : "No rule is for it.");
        }

        var variables = message.ToVariables();
        var inputs = new Dictionary<string, object?>
        {
            [MessageTrigger.InputKey] = new Dictionary<string, object?>(variables) { ["id"] = plan.MessageId, ["source"] = source.Id, ["receivedAt"] = message.ReceivedAt },
        };
        var (started, known, failed, later) = (new List<string>(), new List<string>(), new List<string>(), false);
        foreach (var check in fitting)
        {
            // One key for each workflow: they all start from the message, each of them once.
            var reference = new StartReference(check.Target, plan.MessageId is null ? null : $"{plan.MessageId}/{check.Target}", plan.MessageId) { KeyIsEnough = true };
            var result = await this.runs.StartAsync(Guid.Parse(check.Target), inputs, new ExecutionStartOptions($"source:{source.Id}"), null, reference, ct).ConfigureAwait(false);
            later |= result.Unavailable;
            if (!result.Success && !result.Unavailable)
            {
                failed.Add($"'{check.Name}' could not be started: {string.Join("; ", result.Errors)}");
            }
            else if (result.Success)
            {
                (result.Replayed ? known : started).Add($"'{check.Name}', run {result.ExecutionId}");
            }
        }

        // Without an id, sending it again would start those that did start once more.
        if (later && (plan.MessageId is not null || started.Count == 0))
        {
            return new MessageResult(MessageVerdict.Later, null, null);
        }

        if (later)
        {
            failed.Add("Another workflow could not be started now.");
        }

        var what = new List<string>();
        if (started.Count > 0)
        {
            what.Add($"Started {string.Join("; ", started)}.");
        }

        if (known.Count > 0)
        {
            what.Add($"Had started before: {string.Join("; ", known)}.");
        }

        what.AddRange(failed);
        var detail = string.Join(" ", what);
        return failed.Count > 0
            ? new MessageResult(MessageVerdict.SetAside, MessageOutcomes.SetAside, detail)
            : new MessageResult(MessageVerdict.Done, started.Count > 0 ? MessageOutcomes.Started : MessageOutcomes.Repeated, detail);
    }

    private async Task<MessageResult> KeepAsync(MessageSource source, string? messageId, IncomingMessage message, MessageResult result, CancellationToken ct)
    {
        try
        {
            await this.store.KeepAsync(
                new SourceMessage(Guid.NewGuid(), source.Id, messageId, message.ReceivedAt, result.Outcome!, result.Detail, this.sources.Seal(message)), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            this.logger.LogWarning(ex, "A message of {Source} could not be kept. What became of it: {Outcome}", source.Id, result.Outcome);

            // Nobody would know of it. What it did otherwise is done, and sending it again could do it twice.
            return result.Verdict == MessageVerdict.SetAside ? new MessageResult(MessageVerdict.Later, null, null) : result;
        }

        try
        {
            await this.store.ForgetAsync(source.Id, Kept, DateTimeOffset.UtcNow - KeptFor, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            this.logger.LogDebug(ex, "Old messages of {Source} could not be removed now; the next message tries again", source.Id);
        }

        if (result.Verdict == MessageVerdict.SetAside)
        {
            this.logger.LogWarning("A message of {Source} was set aside: {Detail}", source.Id, result.Detail);
        }

        return result;
    }
}
