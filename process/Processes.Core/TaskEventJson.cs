// <copyright file="TaskEventJson.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Core;

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

/// <summary>
/// Writes and reads events. What is stored has to be readable for as long as tasks are kept, so the names here never change. An event that
/// has to mean something else gets a new name, and the old one stays.
/// </summary>
public static class TaskEventJson
{
    private static readonly Dictionary<string, Type> Types = new(StringComparer.Ordinal)
    {
        ["created"] = typeof(TaskCreated),
        ["opened"] = typeof(TaskOpened),
        ["answered"] = typeof(TaskAnswered),
        ["commented"] = typeof(TaskCommented),
        ["handed-over"] = typeof(TaskHandedOver),
        ["escalated"] = typeof(TaskEscalated),
        ["people-refreshed"] = typeof(TaskPeopleRefreshed),
        ["also-asked"] = typeof(TaskAlsoAsked),
        ["reminded"] = typeof(TaskReminded),
        ["decided"] = typeof(TaskDecided),
        ["work-finished"] = typeof(TaskWorkFinished),
        ["withdrawn"] = typeof(TaskWithdrawn),
        ["replaced"] = typeof(TaskReplaced),
        ["caller-told"] = typeof(TaskCallerTold),
    };

    private static readonly Dictionary<Type, string> Names = Types.ToDictionary(t => t.Value, t => t.Key);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                info =>
                {
                    if (info.Type == typeof(AfterRejection))
                    {
                        info.PolymorphismOptions = new JsonPolymorphismOptions
                        {
                            TypeDiscriminatorPropertyName = "do",
                            DerivedTypes =
                            {
                                new JsonDerivedType(typeof(EndIt), "end"),
                                new JsonDerivedType(typeof(EndAs), "end-as"),
                                new JsonDerivedType(typeof(AskOthers), "ask-others"),
                                new JsonDerivedType(typeof(KeepAsking), "keep-asking"),
                            },
                        };
                    }

                    if (info.Type == typeof(Audience))
                    {
                        // Calculated from the others.
                        info.Properties.Remove(info.Properties.Single(p => p.Name == "isEmpty"));
                    }
                },
            },
        },
    };

    /// <summary>Gets the names of all events.</summary>
    public static IReadOnlyCollection<string> AllNames => Types.Keys;

    /// <summary>Writes an event.</summary>
    /// <param name="e">The event.</param>
    /// <returns>Its name and its content.</returns>
    public static (string Name, string Json) Write(TaskEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return (Names[e.GetType()], JsonSerializer.Serialize(e, e.GetType(), Options));
    }

    /// <summary>Reads an event.</summary>
    /// <param name="name">Its name.</param>
    /// <param name="json">Its content.</param>
    /// <returns>The event.</returns>
    /// <exception cref="JsonException">It isn't one. Nothing is guessed: a task with a hole in its history could be decided wrongly.</exception>
    public static TaskEvent Read(string name, string json)
        => !Types.TryGetValue(name, out var type) ? throw new JsonException($"There is no event '{name}'. Was it written by a newer version?")
            : JsonSerializer.Deserialize(json, type, Options) as TaskEvent ?? throw new JsonException($"The event '{name}' is empty.");
}
