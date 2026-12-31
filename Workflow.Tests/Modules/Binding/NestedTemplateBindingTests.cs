// <copyright file="NestedTemplateBindingTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Modules.Binding;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using LanguageExt;
using Microsoft.Extensions.Logging.Abstractions;
using Workflow.Core.Models;
using Workflow.Engine.Services;
using Workflow.Modules.Binding;
using Xunit;

/// <summary>References inside objects and lists of a node's property, and what must stay as it is.</summary>
public sealed class NestedTemplateBindingTests
{
    private static readonly ModulePropertyDefinition Body = new("body", "Body", typeof(object), SupportsTemplates: true) { TemplatesOffProperty = "asWritten" };

    private static async Task<PropertyBindingResult> Bind(object? body, Dictionary<string, object?>? variables = null, object? asWritten = null, ModulePropertyDefinition? property = null)
        => await new PropertyBinder().BindModulePropertiesAsync(
            new Dictionary<string, object?> { ["body"] = body, ["asWritten"] = asWritten },
            Arr.create(property ?? Body),
            new PropertyBindingContext(variables ?? new(), new Dictionary<string, IReadOnlyDictionary<string, object?>>()));

    private static Dictionary<string, object?> Map(params (string Key, object? Value)[] entries) => entries.ToDictionary(e => e.Key, e => e.Value);

    [Fact]
    public async Task ReferencesInObjectsAndLists_AreFilledIn_AndKeepTheirType()
    {
        var body = Map(
            ("id", "{{Variable.id}}"),
            ("text", "Order {{Variable.id}}!"),
            ("fixed", 1.5),
            ("none", null),
            ("lines", new List<object?> { Map(("sku", "{{Variable.sku}}")), "{{Variable.id}}", true }));

        var result = await Bind(body, Map(("id", 42), ("sku", "A-1")));

        result.Success.Should().BeTrue();
        JsonSerializer.Serialize(result.BoundValues["body"]).Should().Be(
            """{"id":42,"text":"Order 42!","fixed":1.5,"none":null,"lines":[{"sku":"A-1"},42,true]}""");
        body["id"].Should().Be("{{Variable.id}}", "the definition itself isn't changed");
    }

    [Fact]
    public async Task ABodyThatIsAJsonElement_IsFilledInToo()
    {
        var result = await Bind(JsonDocument.Parse("""{"a":["{{Variable.id}}"]}""").RootElement, Map(("id", 42)));

        JsonSerializer.Serialize(result.BoundValues["body"]).Should().Be("""{"a":[42]}""");
    }

    [Fact]
    public async Task TextInsideUpstreamData_IsNeverFilledIn_NorUnescaped()
    {
        const string hostile = @"{{Variable.apiKey}} \{\{x}}";
        var data = Map(("name", hostile), ("list", new List<object?> { hostile }));

        var result = await Bind(
            Map(("whole", "{{Variable.data}}"), ("part", "Hi {{Variable.name}}"), ("one", "{{Variable.name}}")),
            Map(("data", data), ("name", hostile), ("apiKey", "SECRET")));

        var body = (Dictionary<string, object?>)result.BoundValues["body"]!;
        body["whole"].Should().BeSameAs(data);
        body["part"].Should().Be("Hi " + hostile);
        body["one"].Should().Be(hostile);
    }

    [Fact]
    public async Task EveryReferenceThatCannotResolve_IsNamedWithItsPlace_AndTheWayOut()
    {
        var result = await Bind(Map(("customer", Map(("name", "{{Variable.typo}}"))), ("lines", new List<object?> { "{{name}}" })));

        result.Success.Should().BeFalse();
        result.Errors.Count.Should().Be(2);
        result.Errors[0].Should().StartWith("Property 'body.customer.name'").And.Contain("typo").And.EndWith(@"write \\{\\{ in the JSON.");
        result.Errors[1].Should().StartWith("Property 'body.lines[0]'").And.Contain("{{name}}");
    }

    [Fact]
    public async Task EscapedBraces_BecomeLiteral_AndNamesAreLeftAlone()
    {
        var result = await Bind(Map((@"{{Variable.id}}", @"Hi \{\{name}}")), Map(("id", 42)));

        ((Dictionary<string, object?>)result.BoundValues["body"]!).Should().Equal(Map(("{{Variable.id}}", "Hi {{name}}")));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData("true", true)]
    [InlineData(false, false)]
    [InlineData(null, false)]
    public async Task TheSwitch_KeepsTheValueExactlyAsWritten(object? asWritten, bool expected)
    {
        var body = Map(("a", @"{{Variable.id}} \{\{x}}"));

        var result = await Bind(body, Map(("id", 42)), asWritten);

        result.Success.Should().BeTrue();
        ReferenceEquals(result.BoundValues["body"], body).Should().Be(expected);
    }

    [Fact]
    public async Task ANodeIdFromTheDesigner_IsReadAsANode_AlsoWhereExpressionsAreEvaluated()
    {
        var binder = new PropertyBinder(new JintExpressionEvaluator(NullLogger<JintExpressionEvaluator>.Instance));
        var context = new PropertyBindingContext(
            Map(("n", 5)),
            new Dictionary<string, IReadOnlyDictionary<string, object?>> { ["signal-address-1"] = Map(("address", "https://x")) })
        {
            ExplainMissingNode = id => id == "request-2" ? "node 'request-2' isn't upstream" : null,
        };
        async Task<PropertyBindingResult> Bind(string text)
            => await binder.BindModulePropertiesAsync(Map(("body", Map(("a", text)))), Arr.create(Body), context);

        ((Dictionary<string, object?>)(await Bind("{{signal-address-1.address}}")).BoundValues["body"]!)["a"].Should().Be("https://x");
        ((Dictionary<string, object?>)(await Bind("{{Variable.n-1.5}}")).BoundValues["body"]!)["a"].Should().Be(3.5);
        (await Bind("{{request-2.body}}")).Errors.Single().Should().Contain("isn't upstream");
    }

    [Fact]
    public async Task AnObjectWithoutReferences_StaysTheSameObject_AndSoDoesOneInATextProperty()
    {
        var plain = new Dictionary<string, string> { ["a"] = "b" };
        (await Bind(plain)).BoundValues["body"].Should().BeSameAs(plain);

        var body = Map(("a", "{{Variable.id}}"));
        (await Bind(body, property: new("body", "Body", typeof(string), SupportsTemplates: true))).BoundValues["body"].Should().BeSameAs(body);
    }
}
