// <copyright file="TaskType.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Types;

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Processes.Core;
using Processes.Templates;

/// <summary>What a type can't be used for, in words for whoever wrote it or sent the values.</summary>
/// <param name="message">What is wrong.</param>
public sealed class TypeException(string message) : Exception(message);

/// <summary>Something about a type that its author should know.</summary>
/// <param name="Where">Where: <c>type</c>, <c>page line 4</c>, <c>example "Many rows"</c>.</param>
/// <param name="Text">What.</param>
/// <param name="IsWarning">Whether it can be published all the same.</param>
public sealed record TypeProblem(string Where, string Text, bool IsWarning = false);

/// <summary>The parts of a type as they are written, and kept.</summary>
/// <param name="Definition">The definition, as JSON.</param>
/// <param name="Page">The template of its page.</param>
/// <param name="Parts">The shared parts that the page uses, by name.</param>
public sealed record TypeSource(string Definition, string Page, IReadOnlyDictionary<string, string> Parts);

/// <summary>An answer that can be given, with the text on its button.</summary>
/// <param name="Key">Its name for programs.</param>
/// <param name="Text">What the button says.</param>
/// <param name="Agrees">Whether it lets things go on.</param>
/// <param name="NeedsReason">Whether a reason is needed.</param>
public sealed record AnswerButton(string Key, string Text, bool Agrees, bool NeedsReason);

/// <summary>A task type that was read. It never changes, so it can be kept and used by many at once.</summary>
public sealed partial class TaskType
{
    /// <summary>The longest definition, page or part, in characters.</summary>
    public const int LongestText = 100_000;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        // A setting that is spelled wrong would otherwise be ignored, and nobody would notice before it matters.
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        AllowOutOfOrderMetadataProperties = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        RespectNullableAnnotations = true,
    };

    private readonly Template page;
    private readonly Dictionary<string, Template> parts;
    private readonly Dictionary<string, Template> buttons;

    private TaskType(TypeSource source, TypeDefinition definition)
    {
        this.Source = source;
        this.Definition = definition;
        this.page = Template.Read(source.Page);
        this.parts = source.Parts.ToDictionary(p => p.Key, p => Template.Read(p.Value), StringComparer.Ordinal);

        // A button's text is a small template with the values of the page.
        var inputs = string.Concat(this.page.Inputs.Select(i => $"input {i.Key} {(i.Value == InputKind.YesNo ? "yes/no" : i.Value.ToString().ToLowerInvariant())}\n"));
        this.buttons = definition.Answers.DistinctBy(a => a.Key).ToDictionary(a => a.Key, a => Template.Read($"{inputs}title {a.Text.ReplaceLineEndings(" ")}"), StringComparer.Ordinal);
    }

    /// <summary>Gets how it was written.</summary>
    public TypeSource Source { get; }

    /// <summary>Gets the definition.</summary>
    public TypeDefinition Definition { get; }

    /// <summary>Reads a type.</summary>
    /// <param name="source">How it is written.</param>
    /// <returns>The type. <see cref="Check"/> says whether it can be used.</returns>
    /// <exception cref="TypeException">The definition can't be read.</exception>
    public static TaskType Read(TypeSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Parts.Values.Append(source.Definition).Append(source.Page).Any(t => t.Length > LongestText))
        {
            throw new TypeException($"A definition, page or part can have {LongestText} characters.");
        }

        try
        {
            return new TaskType(source, JsonSerializer.Deserialize<TypeDefinition>(source.Definition, Options) ?? throw new TypeException("The definition is empty."));
        }
        catch (JsonException e)
        {
            // Says where, and names a setting that doesn't exist. The type names of the program help nobody.
            throw new TypeException($"The definition can't be read{(e.LineNumber is { } line ? $", line {line + 1}" : string.Empty)}: {Plain(e.Message.Split(" Path:")[0])}");
        }
    }

    /// <summary>Looks for everything that would go wrong with a task of this type.</summary>
    /// <returns>What is wrong; only warnings when it can be published.</returns>
    public IReadOnlyList<TypeProblem> Check()
    {
        var problems = new List<TypeProblem>();
        if (!NamePattern().IsMatch(this.Definition.Name))
        {
            problems.Add(new("type", "The name has small letters, digits and hyphens, starts with a letter, and has at most 60 characters."));
        }

        problems.AddRange(this.page.Check(this.parts).Select(p => new TypeProblem($"page line {p.Line}", p.Text)));
        foreach (var (name, part) in this.parts)
        {
            problems.AddRange(part.Check(this.parts).Select(p => new TypeProblem($"part {name} line {p.Line}", p.Text)));
        }

        foreach (var (key, button) in this.buttons)
        {
            problems.AddRange(button.Check().Select(p => new TypeProblem($"answer {key}", p.Text)));
        }

        if (this.Definition.Examples.Count == 0)
        {
            problems.Add(new("type", "There are no examples, so the page and who decides couldn't be tried.", IsWarning: true));
        }

        var rules = new List<TypeProblem>();
        foreach (var example in this.Definition.Examples)
        {
            var where = $"example \"{example.Name}\"";
            problems.AddRange(this.Show(example.Values).Problems.Select(p => new TypeProblem(where, p.Line == 0 ? p.Text : $"line {p.Line}: {p.Text}")));
            try
            {
                rules.AddRange(TaskRulesCheck.Check(this.RulesFor(example.Values)).Select(p => new TypeProblem("type", p.Text, p.IsWarning)));
            }
            catch (TypeException e)
            {
                problems.Add(new(where, e.Message));
            }
        }

        if (this.Definition.Examples.Count == 0)
        {
            try
            {
                rules.AddRange(TaskRulesCheck.Check(this.RulesFor(default)).Select(p => new TypeProblem("type", p.Text, p.IsWarning)));
            }
            catch (TypeException e)
            {
                rules.Add(new("type", e.Message, IsWarning: this.Everybody().Any(w => w.FromValue is not null)));
            }
        }

        return [.. problems.Concat(rules).Distinct()];
    }

    /// <summary>Makes what people see.</summary>
    /// <param name="values">What the caller sent.</param>
    /// <returns>The page.</returns>
    public RenderedPage Show(JsonElement values) => this.page.Render(values, this.parts);

    /// <summary>Makes the buttons.</summary>
    /// <param name="values">What the caller sent.</param>
    /// <returns>The answers there are.</returns>
    public IReadOnlyList<AnswerButton> Buttons(JsonElement values)
        => [.. this.Definition.Answers.Select(a => new AnswerButton(a.Key, this.buttons[a.Key].Render(values).Title, a.Agrees, a.NeedsReason))];

    /// <summary>Makes the rules for a task, with the people that the values name.</summary>
    /// <param name="values">What the caller sent.</param>
    /// <returns>The rules.</returns>
    /// <exception cref="TypeException">A time, a person or a rule can't be read, or a person is missing.</exception>
    public TaskRules RulesFor(JsonElement values)
    {
        var d = this.Definition;
        return new TaskRules
        {
            First = new Asked(Who(d.Who, values), d.Need.Count, Time(d.Within, "within")),
            Outcomes = [.. d.Answers.Select(a => new Outcome(a.Key, a.Agrees, a.NeedsReason))],
            NotTheAsker = d.NotTheAsker,
            AfterRejection = d.AfterRejection switch
            {
                EndAsDefinition e => new EndAs(e.Outcome),
                AskOthersDefinition o => new AskOthers([.. o.Levels.Select(l => new Asked(Who(l.Who, values), l.Need.Count, Time(l.Within, "within")))]),
                KeepAskingDefinition => new KeepAsking(),
                _ => new EndIt(),
            },
            Late = new WhenLate(
                d.WhenLate?.AlsoAsk is { } also ? Who(also, values) : null,
                d.WhenLate?.RemindEvery is { } remind ? Time(remind, "remindEvery") : null),
            SameSubject = d.SameSubject is { } same
                ? new SameSubject(
                    same.Rule switch
                    {
                        "newest-only" => SubjectRule.NewestOnly,
                        "in-order" => SubjectRule.InOrder,
                        "one-at-a-time" => SubjectRule.OneAtATime,
                        "side-by-side" => SubjectRule.SideBySide,
                        _ => throw new TypeException($"sameSubject: there is no rule \"{same.Rule}\". There are: newest-only, in-order, one-at-a-time, side-by-side."),
                    },
                    same.WaitForTheWork,
                    same.StopAfterRejection)
                : new SameSubject(),
            RefreshEvery = d.RefreshEvery is { } often ? Time(often, "refreshEvery") : null,
            RecheckAnswers = d.RecheckAnswers,
        };
    }

    /// <summary>Makes the fingerprint of what people see.</summary>
    /// <param name="values">What the caller sent, as it was sent.</param>
    /// <returns>The fingerprint.</returns>
    public string FingerprintOf(string values) => Fingerprint.Of(System.Text.Encoding.UTF8.GetBytes(values), this.Source.Page, this.Source.Parts);

    private static string Plain(string message)
        => UnknownPattern().Match(message) is { Success: true } unknown ? $"there is no setting \"{unknown.Groups[1].Value}\". Is it spelled right?"
            : MissingPattern().Match(message) is { Success: true } missing ? $"{missing.Groups[1].Value.Replace('\'', '"')} is missing."
            : RulePattern().Match(message) is { Success: true } rule ? $"there is no \"do\": \"{rule.Groups[1].Value}\". There are: end, end-as, ask-others, keep-asking."
            : ClrPattern().Replace(message, string.Empty);

    private static TimeSpan Time(string text, string setting)
        => Names.TryTime(text, out var time) ? time : throw new TypeException($"{setting}: \"{text}\" isn't a time. Write 30m, 12h, 2d or 2d 6h.");

    private static Audience Who(WhoDefinition who, JsonElement values)
    {
        var people = who.People.Select(p => Names.TryPerson(p, out var person) ? person : throw new TypeException($"\"{p}\" isn't a person. Write local:anna.")).ToList();
        var groups = who.Groups.Select(g => Names.TryGroup(g, out var group) ? group : throw new TypeException($"\"{g}\" isn't a group. Write ad:approvers.")).ToList();
        if (who.FromValue is { } name)
        {
            var value = values.ValueKind == JsonValueKind.Object && values.TryGetProperty(name, out var found) ? found : default;
            var named = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : [value];
            people.AddRange(named.Select(v => v.ValueKind == JsonValueKind.String && Names.TryPerson(v.GetString(), out var person)
                ? person
                : throw new TypeException($"The value \"{name}\" says who decides. It has to be a person such as local:anna, or a list of them.")));
        }

        return new Audience([.. people.Distinct()], [.. groups.Distinct()]);
    }

    private IEnumerable<WhoDefinition> Everybody()
        => (this.Definition.AfterRejection as AskOthersDefinition)?.Levels.Select(l => l.Who).Append(this.Definition.Who) ?? [this.Definition.Who];

    [GeneratedRegex(@"\A[a-z][a-z0-9-]{0,59}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"The JSON property '([^']{1,100})' could not be mapped", RegexOptions.CultureInvariant)]
    private static partial Regex UnknownPattern();

    [GeneratedRegex(@"missing required properties(?:,)? including: ([^.]{1,300})\.", RegexOptions.CultureInvariant)]
    private static partial Regex MissingPattern();

    [GeneratedRegex(@"type discriminator id '([^']{1,100})'", RegexOptions.CultureInvariant)]
    private static partial Regex RulePattern();

    [GeneratedRegex(@" (on|for|of|to) (type |the type )?'?Processes\.[^' ]*'?|, member 'Processes[^']*'", RegexOptions.CultureInvariant)]
    private static partial Regex ClrPattern();
}
