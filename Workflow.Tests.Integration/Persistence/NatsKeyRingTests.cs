// <copyright file="NatsKeyRingTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Persistence;

using System.Xml.Linq;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Api.Security;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Nats;
using Xunit;

/// <summary>
/// An API host that keeps its blobs in NATS finds its Data Protection keys again after a restart. Without them every stored
/// secret is unreadable.
/// </summary>
[Trait("Category", "Integration")]
public sealed class NatsKeyRingTests : IClassFixture<NatsRevisionServer>
{
    private readonly NatsRevisionServer server;

    public NatsKeyRingTests(NatsRevisionServer server) => this.server = server;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_keys_survive_a_restart(bool composite)
    {
        string secret;
        await using (var first = this.Host(composite))
        {
            first.Services.GetRequiredService<IBlobStore>().IsInMemory.Should().BeFalse();
            first.Services.GetRequiredService<DataProtectionKeyStatus>().Warning.Should().BeNull();
            secret = Protector(first).Protect("hunter2");
        }

        // Not only that the second host can read it: on a developer's machine both import the same old keys from the profile.
        var keys = await this.KeyIdsAsync();
        keys.Should().NotBeEmpty();

        await using (var second = this.Host(composite))
        {
            Protector(second).Unprotect(secret).Should().Be("hunter2");
        }

        (await this.KeyIdsAsync()).Should().Equal(keys, "the second host uses the keys of the first");
    }

    private static IDataProtector Protector(WebApplicationFactory<Program> host)
        => host.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test");

    // Read past the API, from the server itself.
    private async Task<IReadOnlyList<string>> KeyIdsAsync()
    {
        await using var provider = new NatsPersistenceProvider(this.server.Url);
        await provider.InitializeAsync();
        await using var stream = await provider.Blobs!.GetAsync(DataProtectionKeys.BlobKey);
        stream.Should().NotBeNull("the key ring is in NATS");
        return XElement.Load(stream!).Elements("key").Select(k => (string)k.Attribute("id")!).ToList();
    }

    private ApiHost Host(bool composite) => new(composite
        ? new Dictionary<string, string>
        {
            ["Persistence:Provider"] = "composite",
            ["Persistence:Composite:Workflows:Provider"] = "sqlite",
            ["Persistence:Composite:Workflows:ConnectionString"] = ":memory:",
            ["Persistence:Composite:ExecutionHistory:Provider"] = "nats",
            ["Persistence:Composite:ExecutionHistory:ConnectionString"] = this.server.Url,
            ["Persistence:Composite:Variables:Provider"] = "nats",
            ["Persistence:Composite:Variables:ConnectionString"] = this.server.Url,
            ["Persistence:Composite:Blobs:Provider"] = "nats",
            ["Persistence:Composite:Blobs:ConnectionString"] = this.server.Url,
        }
        : new Dictionary<string, string>
        {
            ["Persistence:Provider"] = "nats",
            ["Persistence:ConnectionString"] = this.server.Url,
        });

    private sealed class ApiHost(Dictionary<string, string> settings) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // UseSetting: Program.cs reads the persistence settings while it registers services.
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }
        }
    }
}
