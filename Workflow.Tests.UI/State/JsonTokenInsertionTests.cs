// <copyright file="JsonTokenInsertionTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.UI.State;

using FluentAssertions;
using Workflow.UI.Client.Designer.State;
using Xunit;

/// <summary>A token goes to the cursor (<c>|</c>) of a JSON editor, and the text stays JSON.</summary>
public sealed class JsonTokenInsertionTests
{
    [Theory]
    [InlineData("""{"a": "Hi |"}""", "{{x}}", """{"a": "Hi {{x}}"}""")]
    [InlineData("""{"a": "\"|"}""", "{{x}}", """{"a": "\"{{x}}"}""")]
    [InlineData("""{"a": |}""", "{{x}}", """{"a": "{{x}}"}""")]
    [InlineData("""{"a": |1|}""", "{{x}}", """{"a": "{{x}}"}""")]
    [InlineData("""{"a": |, "b": }""", "{{x}}", """{"a": "{{x}}", "b": }""")]
    [InlineData("""[1, |]""", "{{x == \"é\"}}", """[1, "{{x == \"é\"}}"]""")]
    [InlineData("|null", "{{x}}", "\"{{x}}\"")]
    [InlineData("|", "{{x}}", "\"{{x}}\"")]
    public void TheTokenFitsWhereTheCursorIs(string marked, string token, string expected)
        => Apply(marked, token).Should().Be(expected);

    [Theory]
    [InlineData("""|{"a": 1}""")]
    [InlineData("""{"a": 1|}""")]
    [InlineData("""{"a": 1}|""")]
    public void WhereNoValueCanStand_NothingIsInserted(string marked)
        => Apply(marked, "{{x}}").Should().BeNull();

    private static string? Apply(string marked, string token)
    {
        var start = marked.IndexOf('|');
        var json = marked.Remove(start, 1);
        var second = json.IndexOf('|');
        var end = second < 0 ? start : second;
        json = json.Replace("|", string.Empty);
        return JsonTokenInsertion.At(json, start, end, token) is { } edit ? json[..edit.Start] + edit.Text + json[edit.End..] : null;
    }
}
