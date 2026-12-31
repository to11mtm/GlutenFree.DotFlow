// <copyright file="HttpTemplateTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Modules.Http;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Binding;
using Workflow.Modules.Builtin.Http;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Xunit;

/// <summary>What the receiver gets when the body and headers of an HTTP request have <c>{{…}}</c> in them.</summary>
public sealed class HttpTemplateTests : IDisposable
{
    private readonly HttpRequestModule module = new();
    private readonly WireMockServer server = WireMockServer.Start();
    private readonly ServiceProvider services;

    public HttpTemplateTests()
    {
        var collection = new ServiceCollection();
        collection.AddHttpModules();
        collection.AddSingleton<Workflow.Core.Http.IOutboundHttpPolicyProvider>(Workflow.Core.Http.StaticOutboundHttpPolicyProvider.Unrestricted);
        this.services = collection.BuildServiceProvider();
        this.server.Given(Request.Create()).RespondWith(Response.Create().WithStatusCode(200));
    }

    public void Dispose()
    {
        this.server.Dispose();
        this.services.Dispose();
    }

    private async Task<ModuleResult> SendAsync(object? data, params (string Name, object? Value)[] settings)
    {
        var raw = settings.ToDictionary(s => s.Name, s => s.Value);
        raw["url"] = this.server.Url;
        raw["method"] = "POST";
        var context = new PropertyBindingContext(
            new Dictionary<string, object?> { ["data"] = data },
            new Dictionary<string, IReadOnlyDictionary<string, object?>> { ["http-1"] = new Dictionary<string, object?> { ["body"] = data } });
        var bound = await new PropertyBinder().BindModulePropertiesAsync(raw, this.module.Schema.Properties, context);
        bound.Success.Should().BeTrue(string.Join(' ', bound.Errors));
        return await this.module.ExecuteAsync(new ModuleExecutionContext
        {
            Inputs = new Dictionary<string, object?>(),
            Properties = new Dictionary<string, object?>(bound.BoundValues),
            Variables = new Dictionary<string, object?>(),
            Logger = NullLogger.Instance,
            Services = this.services,
            ExecutionId = Guid.NewGuid(),
            NodeId = "http",
        });
    }

    [Fact]
    public async Task BodyAndHeaders_ArriveFilledIn()
    {
        await this.SendAsync(
            7,
            ("body", new Dictionary<string, object?> { ["order"] = new Dictionary<string, object?> { ["id"] = "{{Variable.data}}", ["from"] = "{{http-1.body}}" } }),
            ("headers", new Dictionary<string, object?> { ["X-Order"] = "no. {{Variable.data}}" }));

        var request = this.server.LogEntries.Single().RequestMessage!;
        request.Body.Should().Be("""{"order":{"id":7,"from":7}}""");
        request.Headers!["X-Order"].Should().ContainSingle().Which.Should().Be("no. 7");
    }

    [Fact]
    public async Task EachSwitch_SendsItsOwnFieldAsWritten()
    {
        await this.SendAsync(
            7,
            ("body", new Dictionary<string, object?> { ["text"] = "Hi {{name}}" }),
            ("headers", new Dictionary<string, object?> { ["X-Order"] = "{{Variable.data}}" }),
            (HttpRequestModule.SendBodyAsWritten, true));

        var request = this.server.LogEntries.Single().RequestMessage!;
        request.Body.Should().Be("""{"text":"Hi {{name}}"}""");
        request.Headers!["X-Order"].Should().ContainSingle().Which.Should().Be("7");
    }

    [Theory]
    [InlineData("X-Order")]
    [InlineData("Content-Language")]
    public async Task DataWithALineBreak_CannotAddAHeader(string header)
    {
        var result = await this.SendAsync(
            "a\r\nX-Injected: yes",
            ("body", "text"),
            ("headers", new Dictionary<string, object?> { [header] = "{{Variable.data}}" }));

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain($"'{header}'").And.NotContain("X-Injected");
        this.server.LogEntries.Should().BeEmpty();
    }

    [Fact]
    public async Task AnApiKeyWithALineBreak_CannotAddAHeaderEither()
    {
        var result = await this.SendAsync("a\r\nX-Injected: yes", ("authType", "apikey"), ("apiKey", "{{Variable.data}}"));

        result.Success.Should().BeFalse();
        this.server.LogEntries.Should().BeEmpty();
    }
}
