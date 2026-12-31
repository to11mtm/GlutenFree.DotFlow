// <copyright file="ExecutionPlacementMessageTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using Akka.Actor;
using Akka.Serialization;
using FluentAssertions;
using LanguageExt;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Engine.Serialization;
using Xunit;

/// <summary>Phase 4.4 — the messages that cross nodes keep input types and are checked at the sender.</summary>
public sealed class ExecutionPlacementMessageTests : IDisposable
{
    private readonly ActorSystem system = ActorSystem.Create("placement-msgs", MsgPack2Setup.CreateSerializationConfig());

    public void Dispose() => this.system.Dispose();

    [Fact]
    public void PlaceExecution_UsesTheWorkflowSerializer_AndKeepsTheExecutionIdDefinitionAndInputTypes()
    {
        var when = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.FromHours(2));
        var inputs = HashMap<string, object?>.Empty
            .Add("text", "hello")
            .Add("count", 7)
            .Add("big", 7L)
            .Add("price", 1.5m)
            .Add("when", when)
            .Add("nothing", null)
            .Add("list", new List<object?> { 1, "two", 3.0 })
            .Add("map", new Dictionary<string, object?> { ["k"] = Guid.Empty });
        var definition = ClusterHarness.Definition(resumable: true);
        var original = new PlaceExecution(Guid.NewGuid(), new CreateWorkflowInstance(definition.Id, definition, inputs, new ExecutionStartOptions("caller", VariableWriteMode.Dual)));

        this.system.Serialization.FindSerializerFor(original).Should().BeOfType<WorkflowMessagePackSerializer>();
        var result = (PlaceExecution)this.RoundTrip(original);

        result.ExecutionId.Should().Be(original.ExecutionId);
        result.Create.WorkflowId.Should().Be(definition.Id);
        result.Create.Definition.ResumeOnFailover.Should().BeTrue();
        result.Create.Definition.Nodes.Count.Should().Be(1);
        result.Create.StartOptions.Should().Be(original.Create.StartOptions);
        result.Create.Inputs["text"].Should().BeOfType<string>().Which.Should().Be("hello");
        result.Create.Inputs["count"].Should().BeOfType<int>().Which.Should().Be(7);
        result.Create.Inputs["big"].Should().BeOfType<long>().Which.Should().Be(7L);
        result.Create.Inputs["price"].Should().BeOfType<decimal>().Which.Should().Be(1.5m);
        result.Create.Inputs["when"].Should().BeOfType<DateTimeOffset>().Which.Should().Be(when);
        result.Create.Inputs["nothing"].Should().BeNull();
        result.Create.Inputs["list"].Should().BeOfType<List<object?>>();
        ((List<object?>)result.Create.Inputs["list"]!).Should().Equal(new object?[] { 1, "two", 3.0 });
        result.Create.Inputs["map"].Should().BeOfType<Dictionary<string, object?>>();
        ((Dictionary<string, object?>)result.Create.Inputs["map"]!)["k"].Should().Be(Guid.Empty);
    }

    [Fact]
    public void RecoverExecution_RoundTrips()
    {
        var original = new RecoverExecution(Guid.NewGuid(), "host:4053#123");

        this.RoundTrip(original).Should().Be(original);
        this.system.Serialization.FindSerializerFor(original).Should().BeOfType<WorkflowMessagePackSerializer>();
    }

    [Fact]
    public void MessagesAboutWaits_RoundTrip_AndReachTheEntityOfTheirRun()
    {
        var id = Guid.NewGuid();
        var extractor = new ExecutionMessageExtractor();
        foreach (var original in new object[] { new WakeExecution(id), new WaitAnswered(id, "approval") })
        {
            this.RoundTrip(original).Should().Be(original);
            this.system.Serialization.FindSerializerFor(original).Should().BeOfType<WorkflowMessagePackSerializer>();
            extractor.EntityId(original).Should().Be(ExecutionShards.EntityId(id));
            extractor.ShardId(original).Should().Be(ExecutionShards.ShardId(id));
        }
    }

    [Fact]
    public void StartPostponed_RoundTrips()
    {
        var original = new StartPostponed(Guid.NewGuid());

        this.RoundTrip(original).Should().Be(original);
        this.system.Serialization.FindSerializerFor(original).Should().BeOfType<WorkflowMessagePackSerializer>();
    }

    [Fact]
    public void CreateWorkflowInstance_KeepsTheIdItWasAcceptedUnder_AcrossTheWire()
    {
        var definition = ClusterHarness.Definition();
        var original = new CreateWorkflowInstance(definition.Id, definition, HashMap<string, object?>.Empty, ExecutionId: Guid.NewGuid());

        ((CreateWorkflowInstance)this.RoundTrip(original)).ExecutionId.Should().Be(original.ExecutionId);
    }

    [Fact]
    public void PlaceExecution_WithAnInputThatCannotBeSent_IsRefusedByEnsureSendable_NamingTheInput()
    {
        var definition = ClusterHarness.Definition();
        var place = new PlaceExecution(Guid.NewGuid(), new CreateWorkflowInstance(definition.Id, definition, HashMap<string, object?>.Empty.Add("socket", new object())));

        var act = () => WorkflowMessagePackSerializer.EnsureSendable(place);

        act.Should().Throw<WireSerializationException>().Which.Message.Should().Contain("socket");
    }

    private object RoundTrip(object message)
    {
        var serializer = this.system.Serialization.FindSerializerFor(message);
        var bytes = serializer.ToBinary(message);
        return serializer is SerializerWithStringManifest m
            ? m.FromBinary(bytes, m.Manifest(message))
            : serializer.FromBinary(bytes, message.GetType());
    }
}
