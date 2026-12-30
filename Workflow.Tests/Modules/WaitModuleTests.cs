// <copyright file="WaitModuleTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Modules;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LanguageExt;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Workflow.Core.Models;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Builtin;
using Workflow.Modules.Builtin.Flow;
using Workflow.Modules.Validation;
using Workflow.Tests.Findings;
using Xunit;

/// <summary>Plan 14, W3: the settings of the wait node, and where it may be.</summary>
public sealed class WaitModuleTests
{
    [Theory]
    [InlineData("90s", 90)]
    [InlineData("30m", 1800)]
    [InlineData("2d 6h", 194400)]
    [InlineData("1D12H30M5S", 131405)]
    [InlineData("1.5h", 5400)]
    [InlineData(" 0s ", 0)]
    public async Task ADuration_IsCountedFromNow(string text, int seconds)
    {
        var result = await RunAsync(("deadline", text));

        result.Wait!.Deadline.Should().BeCloseTo(DateTimeOffset.UtcNow.AddSeconds(seconds), TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("2027-01-31T17:00:00+01:00", "2027-01-31T16:00:00Z")]
    [InlineData("2027-01-31T17:00Z", "2027-01-31T17:00:00Z")]
    public async Task ATime_NeedsItsTimeZone(string text, string expected)
        => (await RunAsync(("deadline", text))).Wait!.Deadline.Should().Be(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    public async Task NoDeadline_HasToBeChosen()
    {
        (await RunAsync(("noDeadline", true))).Wait!.Deadline.Should().BeNull();
        (await RunAsync()).ErrorMessage.Should().Contain("Set a deadline");
    }

    [Theory]
    [InlineData("")]
    [InlineData("soon")]
    [InlineData("5")]
    [InlineData("-1d")]
    [InlineData("6h 2d")]
    [InlineData("2027-01-31")]
    [InlineData("2027-01-31T17:00:00")]
    [InlineData("99999999999999d")]
    [InlineData("3000000d")]
    public async Task AnythingElse_IsRefused_WhenItIsSavedAndWhenItRuns(string text)
    {
        new WaitModule().ValidateConfiguration(Settings(("deadline", text))).IsValid.Should().BeFalse();
        (await RunAsync(("deadline", text))).Success.Should().BeFalse();
    }

    [Theory]
    [InlineData("refund-approval", true)]
    [InlineData(" Refund.Approval_2 ", true)]
    [InlineData("", true)]
    [InlineData("two words", false)]
    [InlineData("{{Variable.type}}", false)]
    [InlineData("a/b", false)]
    public void ATypeIsAName_AndNotAnExpression(string type, bool allowed)
    {
        new WaitModule().ValidateConfiguration(Settings(("deadline", "1h"), ("type", type))).IsValid.Should().Be(allowed);
        WaitModule.TypeOf(FindingDefs.Node("wait", WaitModule.Id, new[] { ("type", (object?)type) })).Should().Be(type.Trim().Length == 0 ? null : type.Trim());
        WaitModule.TypeOf(FindingDefs.Node("wait", WaitModule.Id)).Should().BeNull();
        WaitModule.TypeOf(FindingDefs.Node("other", "x", new[] { ("type", (object?)type) })).Should().BeNull("only waits have one");
    }

    [Fact]
    public void BothADeadlineAndNone_IsRefused()
        => new WaitModule().ValidateConfiguration(Settings(("deadline", "1h"), ("noDeadline", true))).IsValid.Should().BeFalse();

    [Theory]
    [InlineData("builtin.loop.foreach", "loopBody", false)]
    [InlineData("builtin.loop.while", "loopBody", false)]
    [InlineData("builtin.parallel", "left", false)]
    [InlineData("builtin.fanout", "branch", false)]
    [InlineData("builtin.trycatch", "try", false)]
    [InlineData("builtin.trycatch", "catch", false)]
    [InlineData("builtin.trycatch", "finally", false)]
    [InlineData("builtin.database.transaction", "transactionBody", false)]
    [InlineData("builtin.loop.foreach", "done", true)]
    [InlineData("builtin.parallel", "done", true)]
    [InlineData("builtin.trycatch", "done", true)]
    [InlineData("builtin.database.transaction", "committed", true)]
    [InlineData("builtin.condition", "true", true)]
    public void AWait_IsAllowedAfterAConstruct_ButNotInItsBody(string module, string port, bool allowed)
    {
        // Two steps into the body, so that it isn't only the first node that is looked at.
        var workflow = FindingDefs.Definition(
            new[] { FindingDefs.Node("construct", module), FindingDefs.Node("step", "x"), FindingDefs.Node("wait", WaitModule.Id) },
            new[] { FindingDefs.Edge("construct", port, "step", "input"), FindingDefs.Edge("step", "output", "wait", "input") });

        var errors = WaitPlacementChecker.Check(workflow);

        errors.Select(e => e.NodeId).Should().Equal(allowed ? Array.Empty<string>() : new[] { "wait" });
        WaitPlacementChecker.Check(workflow with { Nodes = workflow.Nodes.Map(n => n.Id == "wait" ? n with { ModuleId = ApprovalModule.Id } : n) })
            .Select(e => e.NodeId).Should().Equal(errors.Select(e => e.NodeId), "an approval waits too");
    }

    [Fact]
    public void AParallelBlockWithARenamedDonePort_IsUnderstood()
    {
        var workflow = FindingDefs.Definition(
            new[] { FindingDefs.Node("par", "builtin.parallel", new[] { ("donePort", (object?)"joined") }), FindingDefs.Node("wait", WaitModule.Id), FindingDefs.Node("wait2", WaitModule.Id) },
            new[] { FindingDefs.Edge("par", "joined", "wait", "input"), FindingDefs.Edge("par", "done", "wait2", "input") });

        WaitPlacementChecker.Check(workflow).Select(e => e.NodeId).Should().Equal("wait2");
    }

    [Fact]
    public void AWaitOnAnErrorHandlerPath_IsRefused_ButNotAfterTheMainPathJoins()
    {
        var workflow = FindingDefs.Definition(
            new[]
            {
                FindingDefs.Node("work", "x", errorHandling: new ErrorHandling(ErrorBehavior.UseErrorHandler, "handler")),
                FindingDefs.Node("handler", "x"), FindingDefs.Node("ask", WaitModule.Id), FindingDefs.Node("joined", WaitModule.Id),
            },
            new[]
            {
                FindingDefs.Edge("handler", "output", "ask", "input"),
                FindingDefs.Edge("ask", "received", "joined", "input"), FindingDefs.Edge("work", "output", "joined", "input"),
            });

        WaitPlacementChecker.Check(workflow).Select(e => e.NodeId).Should().Equal("ask");
    }

    [Fact]
    public void TheValidatorOfTheApi_UsesTheRule()
    {
        var registry = new Workflow.Modules.InMemoryModuleRegistry();
        registry.RegisterModule(new WaitModule());
        registry.RegisterModule(new ForEachModule());
        var workflow = FindingDefs.Definition(
            new[] { FindingDefs.Node("loop", "builtin.loop.foreach"), FindingDefs.Node("wait", WaitModule.Id, new[] { ("deadline", (object?)"1h") }) },
            new[] { FindingDefs.Edge("loop", "loopBody", "wait", "input") });

        new ModuleAwareWorkflowValidator(registry).Validate(workflow).Errors.Should().ContainSingle(e => e.Code == WaitPlacementChecker.Code);
    }

    [Fact]
    public void ItIsOffered() => BuiltinModules.GetAll().Should().ContainSingle(m => m.ModuleId == WaitModule.Id);

    private static Dictionary<string, object?> Settings(params (string Key, object? Value)[] settings) => settings.ToDictionary(s => s.Key, s => s.Value);

    private static Task<ModuleResult> RunAsync(params (string Key, object? Value)[] settings) => new WaitModule().ExecuteAsync(new ModuleExecutionContext
    {
        Inputs = new Dictionary<string, object?>(),
        Properties = Settings(settings),
        Variables = new Dictionary<string, object?>(),
        Logger = NullLogger.Instance,
        Services = new ServiceCollection().BuildServiceProvider(),
        ExecutionId = Guid.NewGuid(),
        NodeId = "wait",
    });
}
