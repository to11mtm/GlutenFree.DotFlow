// <copyright file="PassThroughHistoryTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Akka.Actor;
using Akka.TestKit.Xunit2;
using FluentAssertions;
using LanguageExt;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Core.Abstractions;
using Workflow.Core.Models;
using Workflow.Engine.Actors;
using Workflow.Engine.Messages;
using Workflow.Modules;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Builtin;
using Workflow.Modules.Builtin.Flow;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Workflow.Tests.Persistence;
using Xunit;

/// <summary>
/// What <c>builtin.passthrough</c> hands on inside a run: its value reaches the next node through
/// <c>output</c>, and the stored history doesn't grow with each step in a row or each loop round.
/// </summary>
public class PassThroughHistoryTests : TestKit
{
    [Theory]
    [InlineData(null)]
    [InlineData("inputOnly")]
    public void Chain_DeliversTheValue_AndEachStepStoresTheSameAmount(string? passOn)
    {
        const int length = 8;
        var nodes = new List<NodeDefinition> { Node("src", "builtin.json.value", ("json", "\"hello\"")) };
        var edges = new List<ConnectionDefinition>();
        for (var i = 1; i <= length; i++)
        {
            nodes.Add(passOn is null ? Node($"p{i}", "builtin.passthrough") : Node($"p{i}", "builtin.passthrough", ("passOn", passOn)));
            edges.Add(new ConnectionDefinition(i == 1 ? "src" : $"p{i - 1}", i == 1 ? "value" : "output", $"p{i}", "input"));
        }

        var (outputs, records) = this.Run(nodes, edges);

        outputs[$"p{length}.output"]!.ToString().Should().Be("hello", because: "the value travels the chain through the declared ports");
        var sizes = Enumerable.Range(2, length - 1).Select(i => Size(records.Single(r => r.NodeId == $"p{i}"))).ToList();
        sizes.Should().AllBeEquivalentTo(sizes[0], because: "a step stores its own value, not what the steps before it stored");
    }

    [Fact]
    public void LoopBody_KeepsItemAndIndex_AndEachRoundHandsOnTheSameAmount()
    {
        var (_, records) = this.Run(
            new[] { Node("loop", "builtin.loop.foreach", ("collection", new[] { "a", "b", "c", "d" })), Node("body", "builtin.passthrough") },
            new[] { new ConnectionDefinition("loop", "loopBody", "body", "input") });

        var rounds = records.Where(r => r.NodeId == "body").OrderBy(r => r.LoopIteration).Select(r => r.Outputs!).ToList();
        rounds.Select(o => o["item"]!.ToString()).Should().Equal("a", "b", "c", "d");
        rounds.Should().AllSatisfy(o => o.Keys.Should().BeEquivalentTo("input", "output", "orderId", "item", "index"));
    }

    private static int Size(NodeExecutionRecord record)
        => JsonSerializer.Serialize(record.Inputs).Length + JsonSerializer.Serialize(record.Outputs).Length;

    private static NodeDefinition Node(string id, string moduleId, params (string Key, object Value)[] properties)
        => new(id, moduleId, id, properties.Aggregate(
            HashMap<string, JsonElement>.Empty,
            (map, p) => map.AddOrUpdate(p.Key, JsonSerializer.SerializeToElement(p.Value))));

    private (IReadOnlyDictionary<string, object?> Outputs, IReadOnlyList<NodeExecutionRecord> Records) Run(
        IEnumerable<NodeDefinition> nodes,
        IEnumerable<ConnectionDefinition> connections)
    {
        var registry = new InMemoryModuleRegistry(skipValidation: true);
        foreach (var module in new IWorkflowModule[] { new PassThroughModule(), new ForEachModule(), new JsonValueModule() })
        {
            registry.RegisterModule(module);
        }

        var nodeList = nodes.ToList();
        var definition = new WorkflowDefinition(
            Guid.NewGuid(), "passthrough-history", null, new Version(1, 0), nodeList.ToArr(), connections.ToArr(), HashMap<string, VariableDefinition>.Empty);
        var history = new InMemoryExecutionHistory();
        var services = new ServiceCollection()
            .AddSingleton<IModuleRegistry>(registry)
            .AddSingleton<IExecutionHistoryRepository>(history)
            .BuildServiceProvider();

        var executionId = Guid.NewGuid();
        var parent = this.CreateTestProbe();
        var executor = parent.ChildActorOf(
            WorkflowExecutor.Props(executionId, definition, new Dictionary<string, object?> { ["orderId"] = 7 }, services));
        executor.Tell(new StartExecution(executionId));
        var completed = parent.FishForMessage(m => m is WorkflowCompleted or WorkflowFailed, TimeSpan.FromSeconds(15))
            .Should().BeOfType<WorkflowCompleted>().Subject;

        // Body records aren't awaited by the run, so wait until every expected one is there.
        var expected = nodeList.Any(n => n.ModuleId == "builtin.loop.foreach") ? 5 : nodeList.Count;
        IReadOnlyList<NodeExecutionRecord> records = Array.Empty<NodeExecutionRecord>();
        this.AwaitCondition(
            () => (records = history.GetNodeExecutionsAsync(executionId).GetAwaiter().GetResult()).Count >= expected,
            TimeSpan.FromSeconds(10));
        return (new Dictionary<string, object?>(completed.Outputs.Select(kv => KeyValuePair.Create(kv.Key, kv.Value))), records);
    }
}
