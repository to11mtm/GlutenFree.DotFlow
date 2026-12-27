// <copyright file="LiteralBraceValidationTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Modules;

using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Workflow.Core.Models;
using Workflow.Modules;
using Workflow.Modules.Builtin.Http;
using Workflow.Modules.Validation;
using Workflow.Tests.Findings;
using Xunit;

/// <summary>What saving a workflow says about braces in the body and headers of an HTTP request.</summary>
public sealed class LiteralBraceValidationTests
{
    private static IReadOnlyList<ValidationWarning> Warnings(object? body, object? headers = null, bool bodyAsWritten = false, bool headersAsWritten = false)
    {
        var registry = new InMemoryModuleRegistry(skipValidation: true);
        registry.RegisterModule(new HttpRequestModule());
        registry.RegisterModule(new PassModule("lb.pass"));
        var workflow = FindingDefs.Definition(
            nodes: new[]
            {
                FindingDefs.Node("up", "lb.pass"),
                FindingDefs.Node("later", "lb.pass"),
                FindingDefs.Node("http", "builtin.http.request", properties: new (string, object?)[]
                {
                    ("url", "https://example.com"), ("body", body), ("headers", headers),
                    (HttpRequestModule.SendBodyAsWritten, bodyAsWritten), (HttpRequestModule.SendHeadersAsWritten, headersAsWritten),
                }),
            },
            connections: new[] { FindingDefs.Edge("up", "output", "http", "input"), FindingDefs.Edge("http", "body", "later", "input") });
        var result = new ModuleAwareWorkflowValidator(registry).Validate(workflow);
        result.Errors.Should().BeEmpty();
        return result.Warnings.ToList();
    }

    [Theory]
    [InlineData("Hi {{name}}")]
    [InlineData("{{#items}}")]
    [InlineData("{{/items}}")]
    [InlineData("{{> footer}}")]
    [InlineData("{{user.name}}")]
    [InlineData("{{request-9.statusCode == 200}}")]
    public void ATemplateForAnotherSystem_WarnsWhenSaved(string text)
    {
        var warning = Warnings(new { mail = new[] { new { text } } }).Should().ContainSingle().Subject;

        warning.Code.Should().Be(LiteralBraceChecker.Code);
        warning.NodeId.Should().Be("http");
        warning.Message.Should().StartWith("'body': ").And.Contain(@"write \{\{").And.Contain(HttpRequestModule.SendBodyAsWritten);
    }

    [Theory]
    [InlineData("{{input}} {{input.a}} {{up.output.x}} {{Variable.maybeGlobal}}")]
    [InlineData("{{Variable.count > 5}} {{true}} {{/a/.test(Variable.x)}} {{Math.max(1, 2)}}")]
    [InlineData("{{Variable.a-Variable.b}} {{Variable.a-1.5}} {{'request-9.x' + Variable.a}}")]
    [InlineData(@"\{\{name}}")]
    public void WhatCanBeFilledInOrIsEscaped_DoesNotWarn(string text)
        => Warnings(new { text }, new Dictionary<string, string> { ["X-A"] = text }).Should().BeEmpty();

    [Fact]
    public void ANodeWithOtherMetadata_CanBeChecked()
    {
        var registry = new InMemoryModuleRegistry(skipValidation: true);
        registry.RegisterModule(new HttpRequestModule());
        var node = FindingDefs.Node("http", "builtin.http.request", properties: new (string, object?)[] { ("url", "https://example.com/{{name}}") })
            with { Metadata = LanguageExt.HashMap.create(("x", "1")) };
        var workflow = FindingDefs.Definition(nodes: new[] { node }, connections: System.Array.Empty<ConnectionDefinition>());

        new ModuleAwareWorkflowValidator(registry).Validate(workflow).Warnings.Should().ContainSingle().Which.Code.Should().Be(LiteralBraceChecker.Code);
    }

    [Fact]
    public void EachSwitch_SilencesItsOwnFieldOnly()
    {
        var (body, headers) = (new { a = "{{name}}" }, new { b = "{{name}}" });

        Warnings(body, headers).Should().HaveCount(2);
        Warnings(body, headers, bodyAsWritten: true).Should().ContainSingle().Which.Message.Should().StartWith("'headers'");
        Warnings(body, headers, headersAsWritten: true).Should().ContainSingle().Which.Message.Should().StartWith("'body'");
        Warnings(body, headers, true, true).Should().BeEmpty();
    }

    [Fact]
    public void ANodeThatIsNotUpstream_IsFoundInsideAnObject()
        => Warnings(new { a = new[] { "{{later.output}}" } }).Should().ContainSingle().Which.Code.Should().Be(NodeReferenceChecker.Code);
}
