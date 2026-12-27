// <copyright file="IndependenceTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests;

using System.IO;
using System.Linq;
using FluentAssertions;

/// <summary>
/// The process solution and DotFlow share a repository but no code: they talk over HTTP, and each can be released and replaced alone
/// (docs/architecture/plans/12-process-engine-solution.md, D9).
/// </summary>
public sealed class IndependenceTests
{
    [Fact]
    public void ProjectsOfBothSides_DontReferenceEachOther()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "Workflow.sln")))
        {
            root = root.Parent;
        }

        var ours = Directory.GetFiles(Path.Combine(root.FullName, "process"), "*.csproj", SearchOption.AllDirectories);
        var theirs = root.GetDirectories("Workflow.*").SelectMany(d => Directory.GetFiles(d.FullName, "*.csproj", SearchOption.AllDirectories)).ToList();

        ours.Should().NotBeEmpty();
        theirs.Should().NotBeEmpty();
        ours.Should().AllSatisfy(file => File.ReadAllText(file).Should().NotContain("Workflow.", because: file));
        theirs.Should().AllSatisfy(file => File.ReadAllText(file).Should().NotContain("Processes.", because: file));
    }
}
