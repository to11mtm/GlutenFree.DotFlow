// <copyright file="TypeDefinition.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Types;

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>A task type as it is written. What it means is in <see cref="TaskType"/>.</summary>
public sealed record TypeDefinition
{
    /// <summary>Gets its name, such as <c>import-approval</c>.</summary>
    public required string Name { get; init; }

    /// <summary>Gets what people call it.</summary>
    public required string Title { get; init; }

    /// <summary>Gets who decides.</summary>
    public required WhoDefinition Who { get; init; }

    /// <summary>Gets how many have to agree: a number or <c>"all"</c>.</summary>
    [JsonConverter(typeof(NeedConverter))]
    public Need Need { get; init; } = new(1);

    /// <summary>Gets how long they have, such as <c>2d</c>.</summary>
    public required string Within { get; init; }

    /// <summary>Gets a value indicating whether whoever asked can't decide.</summary>
    public bool NotTheAsker { get; init; } = true;

    /// <summary>Gets the answers.</summary>
    public required IReadOnlyList<AnswerDefinition> Answers { get; init; }

    /// <summary>Gets what a rejection does; <c>null</c>: it ends the task.</summary>
    public RejectionDefinition? AfterRejection { get; init; }

    /// <summary>Gets what happens when it is late.</summary>
    public LateDefinition? WhenLate { get; init; }

    /// <summary>Gets what to do with several about the same subject.</summary>
    public SubjectDefinition? SameSubject { get; init; }

    /// <summary>Gets how often who decides is looked up again.</summary>
    public string? RefreshEvery { get; init; }

    /// <summary>Gets a value indicating whether a refresh checks answers that were given.</summary>
    public bool RecheckAnswers { get; init; }

    /// <summary>Gets values to try it with. They are checked before it is published.</summary>
    public IReadOnlyList<ExampleDefinition> Examples { get; init; } = [];
}

/// <summary>Who decides.</summary>
public sealed record WhoDefinition
{
    /// <summary>Gets people, such as <c>local:anna</c>.</summary>
    public IReadOnlyList<string> People { get; init; } = [];

    /// <summary>Gets groups, such as <c>ad:release-approvers</c>.</summary>
    public IReadOnlyList<string> Groups { get; init; } = [];

    /// <summary>Gets the name of a value that the caller sends, with one person or a list of them, such as the manager of whoever asked.</summary>
    public string? FromValue { get; init; }
}

/// <summary>How many have to agree.</summary>
/// <param name="Count">How many; <c>null</c>: all.</param>
public readonly record struct Need(int? Count);

/// <summary>An answer.</summary>
public sealed record AnswerDefinition
{
    /// <summary>Gets its name for programs.</summary>
    public required string Key { get; init; }

    /// <summary>Gets what the button says. It can have values in it, such as <c>Load {{rows | number}} rows</c>.</summary>
    public required string Text { get; init; }

    /// <summary>Gets a value indicating whether it lets things go on.</summary>
    public required bool Agrees { get; init; }

    /// <summary>Gets a value indicating whether a reason is needed.</summary>
    public bool NeedsReason { get; init; }
}

/// <summary>What a rejection does.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "do")]
[JsonDerivedType(typeof(EndDefinition), "end")]
[JsonDerivedType(typeof(EndAsDefinition), "end-as")]
[JsonDerivedType(typeof(AskOthersDefinition), "ask-others")]
[JsonDerivedType(typeof(KeepAskingDefinition), "keep-asking")]
public abstract record RejectionDefinition;

/// <summary>It ends the task.</summary>
public sealed record EndDefinition : RejectionDefinition;

/// <summary>It ends the task with another outcome.</summary>
public sealed record EndAsDefinition : RejectionDefinition
{
    /// <summary>Gets the outcome.</summary>
    public required string Outcome { get; init; }
}

/// <summary>Others decide instead.</summary>
public sealed record AskOthersDefinition : RejectionDefinition
{
    /// <summary>Gets who, level by level.</summary>
    public required IReadOnlyList<LevelDefinition> Levels { get; init; }
}

/// <summary>The others can still agree.</summary>
public sealed record KeepAskingDefinition : RejectionDefinition;

/// <summary>Who decides after a rejection.</summary>
public sealed record LevelDefinition
{
    /// <summary>Gets who.</summary>
    public required WhoDefinition Who { get; init; }

    /// <summary>Gets how many have to agree.</summary>
    [JsonConverter(typeof(NeedConverter))]
    public Need Need { get; init; } = new(1);

    /// <summary>Gets how long they have.</summary>
    public required string Within { get; init; }
}

/// <summary>What happens when it is late.</summary>
public sealed record LateDefinition
{
    /// <summary>Gets who is asked too.</summary>
    public WhoDefinition? AlsoAsk { get; init; }

    /// <summary>Gets how often to remind.</summary>
    public string? RemindEvery { get; init; }
}

/// <summary>What to do with several about the same subject.</summary>
public sealed record SubjectDefinition
{
    /// <summary>Gets the rule: <c>newest-only</c>, <c>in-order</c>, <c>one-at-a-time</c> or <c>side-by-side</c>.</summary>
    public required string Rule { get; init; }

    /// <summary>Gets a value indicating whether the next one waits until the caller's work is finished.</summary>
    public bool WaitForTheWork { get; init; }

    /// <summary>Gets a value indicating whether a rejection withdraws those behind it.</summary>
    public bool StopAfterRejection { get; init; }
}

/// <summary>Values to try a type with.</summary>
public sealed record ExampleDefinition
{
    /// <summary>Gets what it shows.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the values.</summary>
    public required JsonElement Values { get; init; }
}

/// <summary>Reads <c>2</c> or <c>"all"</c>.</summary>
public sealed class NeedConverter : JsonConverter<Need>
{
    /// <inheritdoc/>
    public override Need Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.TokenType == JsonTokenType.String && reader.GetString() == "all" ? new Need(null)
            : reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var count) ? new Need(count)
            : throw new JsonException("Write a number or \"all\".");

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, Need value, JsonSerializerOptions options)
    {
        if (value.Count is { } count)
        {
            writer.WriteNumberValue(count);
        }
        else
        {
            writer.WriteStringValue("all");
        }
    }
}
