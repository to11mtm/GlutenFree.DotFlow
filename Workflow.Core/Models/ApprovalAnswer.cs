// <copyright file="ApprovalAnswer.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Core.Models;

using System.Text.Json;

/// <summary>Reads whether the answer to an approval is a yes or a no.</summary>
/// <remarks>
/// The server asks this before it takes an answer, and the engine to choose the way on. So an answer that can't be read never ends an approval.
/// </remarks>
public static class ApprovalAnswer
{
    /// <summary>The field that says it.</summary>
    public const string ApprovedField = "approved";

    /// <summary>The field that says it in answers of the task service.</summary>
    public const string AgreedField = "agreed";

    /// <summary>What an answer needs, for messages.</summary>
    public const string Rule = "an object with \"approved\": true or false";

    /// <summary>Reads an answer.</summary>
    /// <param name="answer">The answer.</param>
    /// <returns>Yes or no; <c>null</c> when it says neither, or both.</returns>
    public static bool? Read(JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        bool? said = null;
        foreach (var name in new[] { ApprovedField, AgreedField })
        {
            if (!answer.TryGetProperty(name, out var value))
            {
                continue;
            }

            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || (said is { } other && other != value.GetBoolean()))
            {
                return null;
            }

            said = value.GetBoolean();
        }

        return said;
    }
}
