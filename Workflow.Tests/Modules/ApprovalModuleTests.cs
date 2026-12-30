// <copyright file="ApprovalModuleTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Modules;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Workflow.Core.Models;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Builtin.Flow;
using Workflow.Modules.Validation;
using Workflow.Tests.Findings;
using Xunit;

/// <summary>Plan 15a, T2: the parts of the approval step that need no server. The rest is in <c>ApprovalApiTests</c>.</summary>
public sealed class ApprovalModuleTests
{
    [Theory]
    [InlineData("""{ "approved": true }""", true)]
    [InlineData("""{ "approved": false, "comment": "x" }""", false)]
    [InlineData("""{ "agreed": true, "outcome": "approve" }""", true)]
    [InlineData("""{ "agreed": false }""", false)]
    [InlineData("""{ "approved": true, "agreed": true }""", true)]
    [InlineData("""{ "approved": true, "agreed": false }""", null)]
    [InlineData("""{ "approved": true, "agreed": "yes" }""", null)]
    [InlineData("""{ "Approved": true }""", null)]
    [InlineData("""{ "approved": 1 }""", null)]
    [InlineData("""{ "approved": null }""", null)]
    [InlineData("true", null)]
    [InlineData("null", null)]
    public void OnlyAClearYesOrNo_Counts(string answer, bool? expected) => ApprovalAnswer.Read(JsonElement.Parse(answer)).Should().Be(expected);

    [Fact]
    public async Task ItWaits_UntilTheDeadline_AndAsksForTheTypeAndValuesItWasGiven()
    {
        var approvals = new Opened();
        var values = new Dictionary<string, object?> { ["amount"] = 120 };

        var result = await RunAsync(approvals, ("type", " refund "), ("question", "Refund?"), ("values", values), ("deadline", "2h"));

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.Wait!.Deadline.Should().BeCloseTo(DateTimeOffset.UtcNow.AddHours(2), TimeSpan.FromMinutes(1));
        approvals.All.Should().Equal(("refund", new ApprovalQuestion("Refund?", values)));
    }

    [Fact]
    public async Task ItSaysWhatIsMissing()
    {
        (await RunAsync(null, ("type", "refund"), ("question", "x"), ("deadline", "1h"))).ErrorMessage.Should().Contain("can't take answers");
        (await RunAsync(new Opened { Error = "The run has ended." }, ("type", "refund"), ("question", "x"), ("deadline", "1h"))).ErrorMessage.Should().Be("The run has ended.");
        (await RunAsync(new Opened(), ("type", "refund"), ("question", new string('x', 2001)), ("deadline", "1h"))).ErrorMessage.Should().Contain("2001 characters");
        (await RunAsync(new Opened(), ("type", "refund"), ("question", " "), ("deadline", "1h"))).ErrorMessage.Should().Contain("Write what people are asked", "a template can come out empty");
        (await RunAsync(new Opened(), ("type", "refund"), ("question", "x"), ("deadline", "1h"), ("askBy", "task"), ("url", "http://x"))).ErrorMessage.Should().Contain("task service answers at an address");
    }

    [Fact]
    public void AnAddressCannotBeMadeForIt_BecauseItMakesItsOwn()
        => SignalAddressChecker.Check(FindingDefs.Definition(new[]
        {
            FindingDefs.Node("ask", ApprovalModule.Id), FindingDefs.Node("address", SignalAddressModule.Id, new[] { ("for", (object?)"ask") }),
        })).Should().ContainSingle(e => e.NodeId == "address");

    private static Task<ModuleResult> RunAsync(Opened? approvals, params (string Key, object? Value)[] settings)
    {
        var services = new ServiceCollection();
        if (approvals is not null)
        {
            services.AddSingleton<IApprovals>(approvals);
        }

        return new ApprovalModule().ExecuteAsync(new ModuleExecutionContext
        {
            Inputs = new Dictionary<string, object?>(),
            Properties = settings.ToDictionary(s => s.Key, s => s.Value),
            Variables = new Dictionary<string, object?>(),
            Logger = NullLogger.Instance,
            Services = services.BuildServiceProvider(),
            ExecutionId = Guid.NewGuid(),
            NodeId = "ask",
        });
    }

    private sealed class Opened : IApprovals
    {
        public string? Error { get; init; }

        public List<(string Type, ApprovalQuestion Question)> All { get; } = new();

        public Task<string?> OpenAsync(Guid executionId, string nodeId, string type, ApprovalQuestion question, string? reference = null, CancellationToken cancellationToken = default)
        {
            this.All.Add((type, question));
            return this.Error is null ? Task.FromResult<string?>(null) : throw new InvalidOperationException(this.Error);
        }

        public Task RemindAsync(Guid executionId, string nodeId, DateTimeOffset at, IReadOnlyDictionary<string, object?> request, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
