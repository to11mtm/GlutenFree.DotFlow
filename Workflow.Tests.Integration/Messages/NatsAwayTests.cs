// <copyright file="NatsAwayTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Messages;

using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using FluentAssertions;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Testcontainers.Nats;
using Workflow.Tests.Persistence;
using Xunit;

/// <summary>Plan 15a, T4: NATS that isn't there, comes back, doesn't let us in, or has no JetStream.</summary>
[Trait("Category", "Integration")]
public sealed class NatsAwayTests : IDisposable
{
    private readonly TestDatabaseFile database = new("away");

    /// <inheritdoc/>
    public void Dispose() => this.database.Dispose();

    [Fact]
    public async Task NatsIsAwayAtTheStart_ComesBack_AndGoesAgain()
    {
        var port = FreePort();
        await using var container = new NatsBuilder().WithImage("nats:2.10-alpine").WithCommand("-js", "-sd", "/data").WithPortBinding(port, 4222).Build();
        await using var server = this.Start($"nats://127.0.0.1:{port}");
        (await server.GetAsync("health")).GetProperty("status").GetString().Should().Be("Healthy", "the server starts, and works without NATS");
        await server.PutAsync("message-sources/orders", new { kind = "nats", connection = "events", stream = "ORDERS" });
        var workflow = await server.CreateAsync(NatsServer.Started("orders"));
        await NatsServer.EventuallyAsync(async () => await server.SourceAsync("orders") is { State: "waiting", Problem: not null }, "it says that NATS is away");
        (await server.GetAsync("status")).GetProperty("messageSources")[0].GetProperty("state").GetString().Should().BeOneOf("waiting", "connecting");

        await container.StartAsync();
        await PublishAsync(port, 1, create: true);
        await NatsServer.EventuallyAsync(async () => await server.RunsAsync(workflow) == 1, "the first message is taken", 90);

        await container.StopAsync();
        await NatsServer.EventuallyAsync(async () => (await server.SourceAsync("orders")).State != "listening", "it notices that NATS is gone");
        await container.StartAsync();
        await PublishAsync(port, 2, create: false);
        await NatsServer.EventuallyAsync(async () => await server.RunsAsync(workflow) == 2, "messages come again", 90);
        (await server.RunsAsync(workflow)).Should().Be(2);
    }

    [Fact]
    public async Task WithoutJetStream_ItSaysSo()
    {
        // Not the NatsBuilder: that always turns JetStream on.
        await using var container = new ContainerBuilder().WithImage("nats:2.10-alpine").WithPortBinding(4222, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server is ready")).Build();
        await container.StartAsync();
        await using var server = this.Start($"nats://127.0.0.1:{container.GetMappedPublicPort(4222)}");
        await server.PutAsync("message-sources/orders", new { kind = "nats", connection = "events", stream = "ORDERS" });
        await NatsServer.EventuallyAsync(async () => (await server.SourceAsync("orders")).Problem?.Contains("no JetStream", StringComparison.Ordinal) == true, "the source says so");
        (await TestAsync(server)).Should().Match<(bool Works, string Detail)>(t => !t.Works && t.Detail.Contains("no JetStream"));
    }

    [Theory]
    [InlineData("user", true)]
    [InlineData("token", true)]
    [InlineData("user", false)]
    public async Task TheSignIn_IsUsed_AndARefusalIsSaid(string how, bool right)
    {
        var command = how == "user" ? new[] { "-js", "--user", "flow", "--pass", "s3cret" } : new[] { "-js", "--auth", "s3cret" };
        await using var container = new NatsBuilder().WithImage("nats:2.10-alpine").WithUsername(string.Empty).WithPassword(string.Empty).WithCommand(command).Build();
        await container.StartAsync();
        await using var server = this.Start("nats://127.0.0.1:1", locked: false);
        var secret = right ? "s3cret" : "wrong";
        await server.PutAsync("message-connections/events", new { kind = "nats", url = $"nats://127.0.0.1:{container.GetMappedPublicPort(4222)}", signIn = how, user = "flow", password = secret, token = secret });

        var (works, detail) = await TestAsync(server);

        works.Should().Be(right, detail);
        detail.Should().Contain(right ? "JetStream is on" : "doesn't accept the sign-in").And.NotContain(secret);
    }

    internal static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task PublishAsync(int port, int number, bool create)
    {
        await using var nats = new NatsConnection(new NatsOpts { Url = $"nats://127.0.0.1:{port}" });
        var stream = new NatsJSContext(nats);
        if (create)
        {
            await stream.CreateStreamAsync(new StreamConfig("ORDERS", new[] { "orders" }));
        }

        (await stream.PublishAsync("orders", JsonSerializer.Serialize(new { number }), opts: new NatsJSPubOpts { MsgId = "m-" + number, RetryAttempts = 20, RetryWaitBetweenAttempts = TimeSpan.FromMilliseconds(500) })).EnsureSuccess();
    }

    private static async Task<(bool Works, string Detail)> TestAsync(NatsServer server)
    {
        var said = await (await server.Client.PostAsync("/api/v1/message-connections/events/test", null)).Content.ReadFromJsonAsync<JsonElement>();
        return (said.GetProperty("works").GetBoolean(), said.GetProperty("detail").GetString()!);
    }

    private NatsServer Start(string url, bool locked = true)
    {
        var settings = new Dictionary<string, string?> { ["Persistence:Provider"] = "sqlite", ["Persistence:ConnectionString"] = this.database.ConnectionString };
        if (locked)
        {
            settings["Messages:Connections:events:Kind"] = "nats";
            settings["Messages:Connections:events:Url"] = url;
        }

        return new NatsServer(settings);
    }
}
