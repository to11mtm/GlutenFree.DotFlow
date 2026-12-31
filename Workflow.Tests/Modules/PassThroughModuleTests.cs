// <copyright file="PassThroughModuleTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Modules;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Workflow.Core.Models;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Builtin;
using Xunit;

/// <summary>What <c>builtin.passthrough</c> hands on, for both values of <c>passOn</c>.</summary>
public class PassThroughModuleTests
{
    private static readonly Dictionary<string, object?> Inputs = new()
    {
        ["input"] = "body",
        ["orderId"] = 7,
        ["item"] = "a",
        ["http.body"] = "body",
        ["http.statusCode"] = 200,
        ["__incomingBranches__"] = new List<Dictionary<string, object?>> { new() { ["body"] = "body" } },
        ["__incomingBranchMeta__"] = new List<Dictionary<string, object?>> { new() { ["sourceNodeId"] = "http" } },
    };

    [Theory]
    [InlineData(null)]
    [InlineData("all")]
    [InlineData("")]
    public async Task All_DropsOnlyTheEnginesEntriesAndTheNodePortCopies(string? passOn)
    {
        var result = await new PassThroughModule().ExecuteAsync(Context(Inputs, passOn));

        result.Outputs.Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["input"] = "body",
            ["output"] = "body",
            ["orderId"] = 7,
            ["item"] = "a",
        });
    }

    [Theory]
    [InlineData("inputOnly")]
    [InlineData("INPUTONLY")]
    public async Task InputOnly_HandsOnInputAndOutputAlone(string passOn)
    {
        var result = await new PassThroughModule().ExecuteAsync(Context(Inputs, passOn));

        result.Outputs.Should().BeEquivalentTo(new Dictionary<string, object?> { ["input"] = "body", ["output"] = "body" });
    }

    [Theory]
    [InlineData("all", true)]
    [InlineData("inputOnly", true)]
    [InlineData("none", false)]
    public void ValidateConfiguration_KnowsThePassOnValues(string passOn, bool valid)
    {
        IWorkflowModule module = new PassThroughModule();

        module.ValidateConfiguration(new Dictionary<string, object?> { ["passOn"] = passOn }).IsValid.Should().Be(valid);
    }

    private static ModuleExecutionContext Context(Dictionary<string, object?> inputs, string? passOn) => new()
    {
        Inputs = inputs,
        Properties = passOn is null ? new Dictionary<string, object?>() : new Dictionary<string, object?> { ["passOn"] = passOn },
        Variables = new Dictionary<string, object?>(),
        Logger = NullLogger.Instance,
        Services = new ServiceCollection().BuildServiceProvider(),
        ExecutionId = Guid.NewGuid(),
        NodeId = "p",
    };
}
