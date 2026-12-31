// <copyright file="SignalAddressModuleTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Modules;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Workflow.Core.Models;
using Workflow.Engine.Actors;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Builtin.Flow;
using Workflow.Modules.Validation;
using Workflow.Tests.Findings;
using Xunit;

/// <summary>Plan 14, W6: the node that makes an address, which wait it may name, and hiding addresses.</summary>
public sealed class SignalAddressModuleTests
{
    private const string Token = ISignalAddresses.TokenPrefix + "CfDJ8-ab_c";

    [Fact]
    public async Task ItMakesTheAddress_OfThatWaitOfThisRun()
    {
        var run = Guid.NewGuid();

        var result = await RunAsync(run, "approval", s => s.AddSingleton<ISignalAddresses>(new Addresses()));

        result.Outputs![SignalAddressModule.AddressPort].Should().Be($"https://flow/{run}/approval");
    }

    [Fact]
    public async Task TheAddressIsMade_WithTheTypeOfItsWait()
    {
        var types = new Dictionary<string, string> { ["approval"] = "refund", ["other"] = "payment" };

        var result = await RunAsync(Guid.Empty, "approval", s => s.AddSingleton<ISignalAddresses>(new Addresses()), types);

        result.Outputs![SignalAddressModule.AddressPort].Should().Be($"https://flow/{Guid.Empty}/approvalrefund");
    }

    [Fact]
    public async Task WhatIsMissing_IsSaid()
    {
        (await RunAsync(Guid.NewGuid(), "approval", _ => { })).ErrorMessage.Should().Contain("SQLite or Postgres");
        (await RunAsync(Guid.NewGuid(), " ", _ => { })).ErrorMessage.Should().Contain("Choose the wait");
        (await RunAsync(Guid.NewGuid(), "unset", s => s.AddSingleton<ISignalAddresses>(new Addresses()))).ErrorMessage.Should().Be("no address");
        new SignalAddressModule().ValidateConfiguration(new Dictionary<string, object?>()).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("wait", true)]
    [InlineData("other", false)]
    [InlineData("gone", false)]
    public void AnAddress_MustBeForAWaitOfTheWorkflow(string target, bool allowed)
    {
        var workflow = Workflow(target);

        SignalAddressChecker.Check(workflow).Select(e => e.NodeId).Should().Equal(allowed ? Array.Empty<string>() : new[] { "address" });

        var registry = new global::Workflow.Modules.InMemoryModuleRegistry();
        registry.RegisterModule(new WaitModule());
        registry.RegisterModule(new SignalAddressModule());
        new ModuleAwareWorkflowValidator(registry).Validate(workflow).Errors.Any(e => e.Code == SignalAddressChecker.Code).Should().Be(!allowed);
    }

    [Fact]
    public void AnAddressThatNamesNoWaitYet_CanBeChecked()
    {
        var workflow = FindingDefs.Definition(new[]
        {
            FindingDefs.Node("unset", SignalAddressModule.Id),
            FindingDefs.Node("cleared", SignalAddressModule.Id, new[] { (SignalAddressModule.ForProperty, (object?)null) }),
        });

        SignalAddressChecker.Check(workflow).Should().BeEmpty("the module itself says that the setting is missing");
    }

    [Fact]
    public void AddressesAreHidden_WhereverTheyAre_InAWorkflowThatMakesThem()
    {
        var secrets = SecretRedactor.For(Workflow("wait"), null);
        var text = $"POST https://flow/api/v1/signals/{Token}?x=1 failed";
        var json = JsonSerializer.SerializeToElement(new { a = new[] { text }, b = 1 });

        secrets.Text(text).Should().Be($"POST https://flow/api/v1/signals/{SecretRedactor.Mask}?x=1 failed");
        JsonSerializer.Serialize(secrets.Map(new Dictionary<string, object?> { ["deep"] = new List<object?> { new Dictionary<string, object?> { ["x"] = text } }, ["json"] = json }))
            .Should().NotContain(ISignalAddresses.TokenPrefix);
        secrets.With("any", "value").Text(text).Should().NotContain(ISignalAddresses.TokenPrefix);
        SecretRedactor.For(FindingDefs.Definition(new[] { FindingDefs.Node("a", "x") }), null).Should().BeSameAs(SecretRedactor.None, "nothing changes for the others");
    }

    private static WorkflowDefinition Workflow(string target) => FindingDefs.Definition(new[]
    {
        FindingDefs.Node("address", SignalAddressModule.Id, new[] { (SignalAddressModule.ForProperty, (object?)target) }),
        FindingDefs.Node("wait", WaitModule.Id, new[] { ("deadline", (object?)"1h") }),
        FindingDefs.Node("other", "x"),
    });

    private static Task<ModuleResult> RunAsync(Guid run, string target, Action<IServiceCollection> configure, IReadOnlyDictionary<string, string>? types = null)
    {
        var services = new ServiceCollection();
        configure(services);
        return new SignalAddressModule().ExecuteAsync(new ModuleExecutionContext
        {
            Inputs = new Dictionary<string, object?>(),
            Properties = new Dictionary<string, object?> { [SignalAddressModule.ForProperty] = target },
            Variables = new Dictionary<string, object?>(),
            Logger = NullLogger.Instance,
            Services = services.BuildServiceProvider(),
            ExecutionId = run,
            NodeId = "address",
            WaitTypes = types,
        });
    }

    private sealed class Addresses : ISignalAddresses
    {
        public async Task<string> CreateAsync(Guid executionId, string waitNodeId, string? waitType, System.Threading.CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return waitNodeId == "unset" ? throw new InvalidOperationException("no address") : $"https://flow/{executionId}/{waitNodeId}{waitType}";
        }
    }
}
