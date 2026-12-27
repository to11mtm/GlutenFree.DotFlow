// <copyright file="ValueTextTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Modules.Binding;

using System;
using System.Collections.Generic;
using System.Globalization;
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

/// <summary>What a value looks like when a reference puts it inside a longer text.</summary>
public sealed class ValueTextTests
{
    private sealed record Person(string Name, int Age);

    public static TheoryData<object?, string> Values => new()
    {
        { new Dictionary<string, object?> { ["id"] = 5, ["name"] = "Zoë <b>", ["ok"] = true, ["none"] = null }, """{"id":5,"name":"Zoë <b>","ok":true,"none":null}""" },
        { new List<object?> { 1, "a", new Dictionary<string, object?> { ["b"] = 1.5 } }, """[1,"a",{"b":1.5}]""" },
        { JsonDocument.Parse("""{ "a" : [ 1, true ] }""").RootElement, """{"a":[1,true]}""" },
        { new Person("Ann", 7), """{"Name":"Ann","Age":7}""" },
        { true, "true" },
        { JsonDocument.Parse("false").RootElement, "false" },
        { 1.5, "1.5" },
        { 1234.5m, "1234.5" },
        { JsonDocument.Parse("2.5").RootElement, "2.5" },
        { new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc), "2026-12-27T10:00:00Z" },
        { new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.FromHours(1)), "2026-12-27T10:00:00+01:00" },
        { new DateOnly(2026, 12, 27), "2026-12-27" },
        { new Uri("https://example.com/a"), "https://example.com/a" },
        { new byte[] { 1, 2, 3 }, "AQID" },
        { "plain \"text\"", "plain \"text\"" },
        { JsonDocument.Parse("\"text\"").RootElement, "text" },
        { null, string.Empty },
        { JsonDocument.Parse("null").RootElement, string.Empty },
    };

    private static async Task<PropertyBindingResult> Bind(string text, object? value)
        => await new PropertyBinder(new JintExpressionEvaluator(NullLogger<JintExpressionEvaluator>.Instance)).BindModulePropertiesAsync(
            new Dictionary<string, object?> { ["p"] = text },
            Arr.create(new ModulePropertyDefinition("p", "P", typeof(string), SupportsTemplates: true)),
            PropertyBindingContext.Empty with { Variables = new Dictionary<string, object?> { ["v"] = value } });

    [Theory]
    [MemberData(nameof(Values))]
    public async Task InsideText_AValueLooksTheSameOnEveryServer(object? value, string expected)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            (await Bind("v: {{Variable.v}}!", value)).BoundValues["p"].Should().Be($"v: {expected}!");
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public async Task AnExpressionInsideText_FollowsTheSameRules()
        => (await Bind("ok: {{Variable.v > 1}}", 2)).BoundValues["p"].Should().Be("ok: true");

    [Fact]
    public void ASqlParameter_FollowsTheSameRules()
    {
        var result = Workflow.Modules.Database.Internal.SqlParameterTemplateResolver.Resolve(
            new Dictionary<string, object?> { ["a"] = "v: {{Variable.v}}", ["b"] = "v: {{Variable.on}}" },
            new Dictionary<string, object?>(),
            new Dictionary<string, object?> { ["v"] = new List<object?> { 1, 2 }, ["on"] = true });

        (result["a"], result["b"]).Should().Be(("v: [1,2]", "v: true"));
    }

    [Fact]
    public async Task OnItsOwn_AValueKeepsItsType()
    {
        var map = new Dictionary<string, object?> { ["id"] = 5 };

        (await Bind("{{Variable.v}}", map)).BoundValues["p"].Should().BeSameAs(map);
        (await Bind("{{Variable.v}}", true)).BoundValues["p"].Should().Be(true);
    }

    [Fact]
    public async Task AnObjectThatContainsItself_FailsWithTheReference()
    {
        var map = new Dictionary<string, object?>();
        map["self"] = map;

        (await Bind("v: {{Variable.v}}", map)).Errors.Single().Should().StartWith("Property 'p': {{Variable.v}}").And.Contain("can't be written into a text");
    }
}
