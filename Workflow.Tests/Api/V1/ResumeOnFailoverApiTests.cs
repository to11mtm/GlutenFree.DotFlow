// <copyright file="ResumeOnFailoverApiTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Api.V1;

using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

/// <summary>
/// Cluster only: <c>ResumeOnFailover</c> is created, returned and updated like any other definition field,
/// and a client that omits it gets <c>false</c>.
/// </summary>
public sealed class ResumeOnFailoverApiTests : IClassFixture<ExecutionEndpointsTests.EngineApiFactory>
{
    private readonly ExecutionEndpointsTests.EngineApiFactory factory;

    public ResumeOnFailoverApiTests(ExecutionEndpointsTests.EngineApiFactory factory)
    {
        this.factory = factory;
    }

    [Fact]
    public async Task Api_CreateGetUpdate_KeepsTheFlag()
    {
        var client = this.factory.CreateClient();
        var name = Guid.NewGuid().ToString("N");

        var create = await client.PostAsync("/api/v1/workflows", Body(Definition(name, "true")));
        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        var id = (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        (await GetAsync(client, id)).GetProperty("resumeOnFailover").GetBoolean().Should().BeTrue();

        var update = await client.PutAsync($"/api/v1/workflows/{id}", Body(Definition(name, "false")));
        update.StatusCode.Should().Be(HttpStatusCode.OK, await update.Content.ReadAsStringAsync());

        (await GetAsync(client, id)).GetProperty("resumeOnFailover").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Api_CreateWithoutTheProperty_ReadsAsFalse()
    {
        var client = this.factory.CreateClient();

        var create = await client.PostAsync("/api/v1/workflows", Body(Definition(Guid.NewGuid().ToString("N"), null)));
        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        var id = (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        (await GetAsync(client, id)).GetProperty("resumeOnFailover").GetBoolean().Should().BeFalse();
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, Guid id)
        => await client.GetFromJsonAsync<JsonElement>($"/api/v1/workflows/{id}");

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static string Definition(string name, string? resume)
    {
        var flag = resume is null ? string.Empty : $"\"resumeOnFailover\": {resume}, ";
        return $$"""
            { {{flag}}"name": "{{name}}", "version": "1.0.0",
              "nodes": [ { "id": "a", "moduleId": "builtin.passthrough", "name": "A", "properties": {} } ],
              "connections": [], "variables": {} }
            """;
    }
}
