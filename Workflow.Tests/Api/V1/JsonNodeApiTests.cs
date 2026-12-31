// <copyright file="JsonNodeApiTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api.V1;

using System;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

/// <summary>The JSON node, saved and run through the API, with <c>json</c> as the designer's JSON editor stores it.</summary>
public sealed class JsonNodeApiTests : IClassFixture<ExecutionEndpointsTests.EngineApiFactory>
{
    private readonly ExecutionEndpointsTests.EngineApiFactory factory;

    public JsonNodeApiTests(ExecutionEndpointsTests.EngineApiFactory factory)
    {
        this.factory = factory;
    }

    private async Task<(JsonElement Saved, JsonElement Run)> SaveAndRunAsync(string json)
    {
        var client = this.factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/workflows", new
        {
            name = "json-node-" + Guid.NewGuid(),
            version = "1.0.0",
            nodes = new[] { new { id = "data", moduleId = "builtin.json.value", name = "data", properties = new { json = JsonDocument.Parse(json).RootElement } } },
            connections = Array.Empty<object>(),
        });
        var saved = await response.Content.ReadFromJsonAsync<JsonElement>();
        response.StatusCode.Should().Be(HttpStatusCode.Created, saved.ToString());

        var run = await client.PostAsJsonAsync(
            $"/api/v1/workflows/{saved.GetProperty("id").GetGuid()}/execute/sync?timeoutSeconds=30",
            new { inputs = new { sku = "A-1", order = new { id = 7 } } });
        return (saved, await run.Content.ReadFromJsonAsync<JsonElement>());
    }

    [Theory]
    [InlineData("""{"user":{"id":7,"tags":["a",null,true]},"Name":"é \"q\""}""", null)]
    [InlineData("""[1,{"a":2.5}]""", null)]
    [InlineData("{}", null)]
    [InlineData("42", null)]
    [InlineData("1.5", null)]
    [InlineData("true", null)]
    [InlineData("false", null)]
    [InlineData("""{"lines":[{"sku":"{{Variable.sku}}","note":"no. {{Variable.order.id}}"}],"order":"{{Variable.order}}"}""", """{"lines":[{"sku":"A-1","note":"no. 7"}],"order":{"id":7}}""")]
    [InlineData("""{"text":"\\{\\{name}}"}""", """{"text":"{{name}}"}""")]
    [InlineData("""  "{\"a\": 1}"  """, """{"a":1}""")]
    [InlineData("""  "{\"sku\": \"{{Variable.sku}}\", \"id\": {{Variable.order.id}}}"  """, """{"sku":"A-1","id":7}""")]
    [InlineData("""  "{{Variable.order}}"  """, """{"id":7}""")]
    public async Task TheValueArrives(string json, string? expected)
    {
        var (saved, run) = await this.SaveAndRunAsync(json);

        saved.TryGetProperty("warnings", out _).Should().BeFalse();
        run.GetProperty("state").GetString().Should().Be("Completed", run.ToString());
        var value = run.GetProperty("outputs").GetProperty("data.value");
        JsonElement.DeepEquals(value, JsonDocument.Parse(expected ?? json).RootElement).Should().BeTrue(value.ToString());
    }

    [Fact]
    public async Task AReferenceInsideAnObject_ThatCannotBeFilledIn_WarnsOnSave_AndFailsNamingThePlace()
    {
        var (saved, run) = await this.SaveAndRunAsync("""{"lines":[{"sku":"{{ghost.sku}}"}]}""");

        saved.GetProperty("warnings").EnumerateArray().Select(w => w.GetProperty("nodeId").GetString()).Should().Contain("data");
        run.GetProperty("state").GetString().Should().Be("Failed");
        run.GetProperty("error").GetString().Should().Contain("json.lines[0].sku");
    }
}
