// <copyright file="TemplateExamplesTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using Processes.Templates;

/// <summary>The examples that the engine in the browser has to pass too (docs/architecture/mockups/process/template.examples.json).</summary>
public sealed class TemplateExamplesTests
{
    private static readonly JsonElement[] Examples = JsonElement.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "template.examples.json"))).EnumerateArray().ToArray();

    public static TheoryData<string> Names() => new(Examples.Select(e => e.GetProperty("name").GetString()!));

    [Theory]
    [MemberData(nameof(Names))]
    public void Example_ShowsTheSameAsInTheBrowser(string name)
    {
        var example = Examples.Single(e => e.GetProperty("name").GetString() == name);
        var parts = example.TryGetProperty("parts", out var p) ? p.EnumerateObject().ToDictionary(x => x.Name, x => Template.Read(x.Value.GetString()!)) : [];

        var page = Template.Read(example.GetProperty("template").GetString()!).Render(example.GetProperty("data"), parts);

        PlainText.Write(page).Should().Be(example.GetProperty("text").GetString());
        page.Title.Should().Be(example.TryGetProperty("title", out var title) ? title.GetString() : string.Empty);
        page.Summary.Should().Be(example.TryGetProperty("summary", out var summary) ? summary.GetString() : string.Empty);
        var expected = example.TryGetProperty("problems", out var problems) ? problems.EnumerateArray().Select(x => x.GetString()!).ToList() : [];
        page.Problems.Should().HaveCount(expected.Count);
        foreach (var text in expected)
        {
            page.Problems.Should().Contain(x => x.Text.Contains(text));
        }

        if (example.TryGetProperty("line", out var line))
        {
            page.Problems[0].Line.Should().Be(line.GetInt32());
        }
    }
}
