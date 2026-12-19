// <copyright file="ClusterWiringTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using System.Net;
using System.Net.Sockets;
using Akka.Actor;
using FluentAssertions;
using LanguageExt;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Workflow.Api.Cluster;
using Workflow.Api.Security;
using Workflow.Core.Abstractions;
using Workflow.Core.Models;
using Workflow.Engine.Actors;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Modules;
using Workflow.Modules.Abstractions;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Sqlite;
using Workflow.Tests.Modules;
using Xunit;

/// <summary>Phase 4.4 — the host wiring: DI, startup checks, and a real <c>WorkflowExecutor</c> behind the entity.</summary>
[Collection(ClusterCollection.Name)]
public sealed class ClusterWiringTests : IAsyncLifetime
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"wiring-{Guid.NewGuid():N}.db");
    private SqlitePersistenceProvider provider = null!;

    public async Task InitializeAsync()
    {
        this.provider = new SqlitePersistenceProvider($"Data Source={this.path}");
        await this.provider.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await this.provider.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            File.Delete(this.path);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task ARunStartedThroughTheSupervisor_ExecutesWithTheRealExecutor_AndLeavesNoRow()
    {
        await using var host = this.Host(this.provider);
        await host.StartAsync();
        var supervisor = host.System.ActorOf(WorkflowSupervisor.Props(host.Services), "workflow-supervisor");
        await ClusterHarness.Eventually(() => Akka.Cluster.Cluster.Get(host.System).SelfMember.Status == Akka.Cluster.MemberStatus.Up);
        var definition = ClusterHarness.Definition();

        var created = await supervisor.Ask<WorkflowInstanceCreated>(
            new CreateWorkflowInstance(definition.Id, definition, HashMap<string, object?>.Empty),
            TimeSpan.FromSeconds(30));

        await ClusterHarness.Eventually(async () => (await this.provider.ExecutionHistory.GetExecutionAsync(created.ExecutionId))?.State == ExecutionState.Completed, 30, "history completed; rows: " + string.Join(",", (await this.provider.ExecutionOwnership!.ListAsync()).Select(r => r.Owner)) + " state: " + (await this.provider.ExecutionHistory.GetExecutionAsync(created.ExecutionId))?.State);
        await ClusterHarness.Eventually(async () => await this.provider.ExecutionOwnership!.GetAsync(created.ExecutionId) is null, 30);
    }

    [Fact]
    public async Task AProviderWithNoOwnershipStore_RefusesToStartTheHost()
    {
        var bare = new Mock<IPersistenceProvider>();
        bare.SetupGet(p => p.ProviderName).Returns("bare");
        bare.SetupGet(p => p.ExecutionOwnership).Returns((IExecutionOwnershipStore?)null);
        await using var host = this.Host(bare.Object);

        var act = () => host.StartAsync();

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("ownership store");
    }

    [Fact]
    public void TheProtector_RoundTrips_AndItsCiphertextIsBoundToItsPurpose()
    {
        var keys = new EphemeralDataProtectionProvider();
        var protector = new DataProtectionCheckpointProtector(keys);
        var plain = System.Text.Encoding.UTF8.GetBytes("secret variable value");

        var encrypted = protector.Protect(plain);

        encrypted.Should().NotEqual(plain);
        protector.Unprotect(encrypted).Should().Equal(plain);
        var other = () => keys.CreateProtector("some other purpose").Unprotect(encrypted);
        other.Should().Throw<System.Security.Cryptography.CryptographicException>();
        DataProtectionCheckpointProtector.Purpose.Should().Be("DotFlow.ExecutionCheckpoint.v1");
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private TestHost Host(IPersistenceProvider persistence)
    {
        var port = FreePort();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cluster:Enabled"] = "true",
            ["Cluster:Hostname"] = "127.0.0.1",
            ["Cluster:Port"] = port.ToString(),
            ["Cluster:SeedNodes:0"] = $"akka.tcp://dotflow@127.0.0.1:{port}",
            ["Cluster:MinimumMembers"] = "1",
        }).Build();

        var registry = new InMemoryModuleRegistry(skipValidation: true);
        registry.RegisterModule(new StubModule("test.module"));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<WorkflowValidator>();
        services.AddSingleton<IModuleRegistry>(registry);
        services.AddSingleton(new Workflow.Engine.Models.ExecutorLifecycleOptions { TerminalGracePeriod = TimeSpan.Zero });
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton(new DataProtectionKeyStatus(DataProtectionKeyStorage.Folder, "k", null));
        services.AddSingleton(persistence);
        if (persistence.ExecutionHistory is { } history)
        {
            services.AddSingleton(history);
        }

        services.AddSingleton<IHostApplicationLifetime>(new Lifetime());
        services.AddDotFlowActorSystem(configuration);
        return new TestHost(services.BuildServiceProvider());
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }

    private sealed class TestHost : IAsyncDisposable
    {
        private readonly ServiceProvider provider;

        public TestHost(ServiceProvider provider) => this.provider = provider;

        public IServiceProvider Services => this.provider;

        public ActorSystem System => this.provider.GetRequiredService<ActorSystem>();

        public async Task StartAsync()
        {
            foreach (var hosted in this.provider.GetServices<IHostedService>())
            {
                await hosted.StartAsync(CancellationToken.None);
            }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var hosted in this.provider.GetServices<IHostedService>().Reverse())
            {
                try
                {
                    await hosted.StopAsync(CancellationToken.None);
                }
                catch (Exception)
                {
                }
            }

            await this.provider.DisposeAsync();
        }
    }
}
