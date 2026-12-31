// <copyright file="WaitTypeId.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Core.Models;

using System.Text.RegularExpressions;

/// <summary>The name of a wait's type, such as <c>refund-approval</c>. Upper and lower case are different.</summary>
public static partial class WaitTypeId
{
    /// <summary>The most characters it can have.</summary>
    public const int MaxLength = 200;

    /// <summary>What it has to look like, for messages.</summary>
    public const string Rule = "letters, digits, '-', '_' and '.', beginning with a letter or digit, and at most 200 characters";

    /// <summary>Whether a text can be the name of a type. It has to fit into a URL and compare the same in every database.</summary>
    /// <param name="id">The text.</param>
    /// <returns>Whether it can.</returns>
    public static bool IsValid(string id) => id.Length <= MaxLength && Pattern().IsMatch(id);

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
