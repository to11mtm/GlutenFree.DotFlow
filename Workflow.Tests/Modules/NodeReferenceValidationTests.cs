// <copyright file="NodeReferenceValidationTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Modules;

using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Workflow.Core.Models;
using Workflow.Modules;
using Workflow.Modules.Validation;
using Workflow.Tests.Findings;
using Xunit;

/// <summary>
/// §10.1 — the save-time validator warns when <c>{{nodeId.port}}</c> names a node that isn't upstream
/// of the referencing node; ancestors (any connection path in) are fine.
/// </summary>
public sealed class NodeReferenceValidationTests
{
    private static IReadOnlyList<ValidationWarning> Warnings(string template, params (string From, string To)[] edges)
    {
        var registry = new InMemoryModuleRegistry(skipValidation: true);
        registry.RegisterModule(new PassModule("nr.pass"));
        registry.RegisterModule(new CaptureModule("nr.sink", templatedProperties: new[] { "p" }));
        var workflow = FindingDefs.Definition(
            nodes: new[]
            {
                FindingDefs.Node("a", "nr.pass"),
                FindingDefs.Node("b", "nr.pass"),
                FindingDefs.Node("c", "nr.pass"),
                FindingDefs.Node("sink", "nr.sink", properties: new (string, object?)[] { ("p", template) }),
            },
            connections: edges.Select(e => FindingDefs.Edge(e.From, "output", e.To, "input")).ToArray());
        return new ModuleAwareWorkflowValidator(registry).Validate(workflow).Warnings
            .Where(w => w.Code == NodeReferenceChecker.Code).ToList();
    }

    [Fact]
    public void Ancestors_AnyNumberOfHopsBack_AreFine()
    {
        Warnings("{{a.output}} {{b.output.x}} {{c.output}}", ("a", "b"), ("b", "c"), ("c", "sink")).Should().BeEmpty();
    }

    [Fact]
    public void ASiblingBranch_IsNotUpstream_AndWarns()
    {
        var warnings = Warnings("{{b.output}}", ("a", "b"), ("a", "sink"));

        warnings.Should().ContainSingle().Which.NodeId.Should().Be("sink");
        warnings[0].Message.Should().Contain("reads node 'b', which isn't upstream of this node");
    }

    [Theory]
    [InlineData("{{b-1.output == 200}}", true)]
    [InlineData("{{Variable.n-b-1.output}}", true)]
    [InlineData("{{a-1.output == 200}}", false)]
    [InlineData("{{Variable.n-1.5}} {{Math.max(1, 2)}}", false)]
    [InlineData("{{'b-1.output' + Variable.n}}", false)]
    [InlineData("{{[1].map(b => b-1.5)}}", false)]
    public void AHyphenatedNodeInAnExpression_IsCheckedToo(string template, bool warns)
    {
        var registry = new InMemoryModuleRegistry(skipValidation: true);
        registry.RegisterModule(new PassModule("nr.pass"));
        registry.RegisterModule(new CaptureModule("nr.sink", templatedProperties: new[] { "p" }));
        var workflow = FindingDefs.Definition(
            nodes: new[]
            {
                FindingDefs.Node("a-1", "nr.pass"),
                FindingDefs.Node("b-1", "nr.pass"),
                FindingDefs.Node("sink", "nr.sink", properties: new (string, object?)[] { ("p", template) }),
            },
            connections: new[] { FindingDefs.Edge("a-1", "output", "b-1", "input"), FindingDefs.Edge("a-1", "output", "sink", "input") });

        var warnings = new ModuleAwareWorkflowValidator(registry).Validate(workflow).Warnings;

        warnings.Select(w => w.Code).Should().Equal(warns ? new[] { NodeReferenceChecker.Code } : System.Array.Empty<string>());
    }

    [Fact]
    public void ReservedRoots_UnknownNodes_AndEscapedTokens_AreLeftToOtherChecks()
    {
        Warnings("{{Variable.x}} {{input.y}} {{item.z}} {{ghost.output}} \\{{b.output}}", ("a", "sink")).Should().BeEmpty();
    }
}
