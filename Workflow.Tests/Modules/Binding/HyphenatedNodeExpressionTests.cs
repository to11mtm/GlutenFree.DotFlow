// <copyright file="HyphenatedNodeExpressionTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Modules.Binding;

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LanguageExt;
using Microsoft.Extensions.Logging.Abstractions;
using Workflow.Core.Models;
using Workflow.Engine.Services;
using Workflow.Modules.Binding;
using Xunit;

/// <summary>Node ids as the designer gives them (<c>request-1</c>) in expressions and conditions, next to real subtraction.</summary>
public sealed class HyphenatedNodeExpressionTests
{
    private readonly PropertyBinder binder = new(new JintExpressionEvaluator(NullLogger<JintExpressionEvaluator>.Instance));

    private static Dictionary<string, object?> Map(params (string Key, object? Value)[] items)
        => items.ToDictionary(i => i.Key, i => i.Value);

    private static PropertyBindingContext Context() => new(
        Map(("a", 10), ("b", 4), ("count", 7), ("text", "request-1.statusCode")),
        new Dictionary<string, IReadOnlyDictionary<string, object?>>
        {
            ["request-1"] = Map(("statusCode", 200), ("count", 3), ("body", Map(("id", 5))), ("none", null)),
            ["request_1"] = Map(("count", 1000)),
            ["signal-address-2"] = Map(("count", 1)),
            ["fetch"] = Map(("count", 2)),
        });

    private async Task<PropertyBindingResult> Bind(string text, PropertyBindingContext? context = null)
        => await this.binder.BindModulePropertiesAsync(
            Map(("p", text)),
            Arr.create(new ModulePropertyDefinition("p", "P", typeof(string), SupportsTemplates: true)),
            context ?? Context());

    [Theory]
    [InlineData("{{request-1.statusCode == 200}}", true)]
    [InlineData("{{Request-1.statusCode == 200}}", true)]
    [InlineData("{{signal-address-2.count + 1}}", 2)]
    [InlineData("{{request-1.body.id * 2}}", 10)]
    [InlineData("{{request-1.none == null}}", true)]
    [InlineData("{{`n: ${request-1.count}`}}", "n: 3")]
    [InlineData("{{`it's ${request-1.count}, isn't it`}}", "it's 3, isn't it")]
    public async Task ANodeWithAHyphen_IsReadAsANode(string text, object expected)
    {
        var result = await this.Bind(text);

        result.Errors.ToArray().Should().BeEmpty();
        result.BoundValues["p"]!.ToString().Should().Be(expected.ToString());
    }

    [Theory]
    [InlineData("{{Variable.a-Variable.b}}", 6)]
    [InlineData("{{Variable.count-1.5}}", 5.5)]
    [InlineData("{{Variable.a-fetch.count}}", 8)]
    [InlineData("{{Variable.a-request-1.count}}", 7)]
    [InlineData("{{request-1.count-1}}", 2)]
    [InlineData("{{request-1.count-1.5}}", 1.5)]
    [InlineData("{{request-1.count-signal-address-2.count}}", 2)]
    [InlineData("{{10-request-1.count}}", 7)]
    [InlineData("{{[10].map(x=>x-Variable.b)[0]}}", 6)]
    [InlineData("{{[10].map(x=>x-request-1.count)[0]}}", 7)]
    [InlineData("{{[10].map(x=>x-1.5)[0]}}", 8.5)]
    public async Task AMinus_StaysASubtraction(string text, double expected)
    {
        var result = await this.Bind(text);

        result.Errors.ToArray().Should().BeEmpty();
        System.Convert.ToDouble(result.BoundValues["p"]).Should().Be(expected);
    }

    [Fact]
    public async Task NamesThatDifferOnlyInTheHyphen_KeepTheirOwnValues()
        => (await this.Bind("{{request-1.count + request_1.count}}")).BoundValues["p"].Should().Be(1003);

    [Fact]
    public async Task InsideQuotes_ItIsText()
        => (await this.Bind("{{Variable.text == \"request-1.statusCode\"}}")).BoundValues["p"].Should().Be(true);

    [Fact]
    public async Task TheSameExpression_IsReadByTheNodesOfEachRun()
    {
        const string Text = "{{[10].map(x => x-b.count)[0]}}";
        PropertyBindingContext With(string node) => new(Map(), new Dictionary<string, IReadOnlyDictionary<string, object?>> { [node] = Map(("count", 3)) });

        System.Convert.ToDouble((await this.Bind(Text, With("b"))).BoundValues["p"]).Should().Be(7);
        System.Convert.ToDouble((await this.Bind(Text, With("x-b"))).BoundValues["p"]).Should().Be(3);
    }

    [Fact]
    public async Task ANodeThatCannotBeRead_IsExplained()
    {
        var context = Context() with { ExplainMissingNode = id => $"node '{id}' isn't upstream" };

        (await this.Bind("{{request-9.statusCode == 200}}", context)).Errors.Single().Should().Contain("node 'request-9' isn't upstream");
        (await this.Bind("{{request-1.typo == 200}}", context)).Errors.Single().Should().Contain("output 'typo' not found on node 'request-1'");
        (await this.Bind("{{nope-Variable.b}}", Context())).Errors.Single().Should().NotContain("node 'nope-Variable'");
    }

    [Theory]
    [InlineData("request-1.statusCode == 200", true)]
    [InlineData("{{ request-1.statusCode != 200 }}", false)]
    [InlineData("value-request-1.count == 7", true)]
    [InlineData("value-1.5 == 8.5", true)]
    [InlineData("value-Variable.b == 6", true)]
    [InlineData("request-1.count + request_1.count == 1003", true)]
    public async Task Conditions_ReadThemToo(string condition, bool expected)
    {
        var result = await this.binder.EvaluateConditionAsync(condition, Context(), 10);

        result.Failure.Should().BeNull();
        result.Value.Should().Be(expected);
    }

    [Fact]
    public async Task AConditionOnAnUnknownNode_IsExplained()
        => (await this.binder.EvaluateConditionAsync("request-9.ok == true", Context(), null)).Failure.Should().Contain("node 'request-9' not found");
}
