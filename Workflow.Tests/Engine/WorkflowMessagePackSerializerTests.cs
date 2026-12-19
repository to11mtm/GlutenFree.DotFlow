// ────────────────────────────────────────────────────────────────────────────────
// Copyright © GlutenFree 2025. Made with love by Ami-Chan! UwU 💖
// Licensed under the MIT License.
// ────────────────────────────────────────────────────────────────────────────────

using Akka.Actor;
using FluentAssertions;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Engine.Messages;
using Workflow.Engine.Serialization;
using static LanguageExt.Prelude;

namespace Workflow.Tests.Engine;

/// <summary>
/// Tests the serialization HOCON through a real ActorSystem, so a serializer that can't load
/// (as Akka.Serialization.MessagePack2 can't on Akka 1.6) fails here~ 📦
/// </summary>
public sealed class WorkflowMessagePackSerializerTests : IDisposable
{
    private readonly ActorSystem system =
        ActorSystem.Create("msgpack-tests", MsgPack2Setup.CreateSerializationConfig());

    /// <inheritdoc/>
    public void Dispose() => this.system.Dispose();

    [Theory]
    [InlineData(typeof(IWorkflowMessage))]
    [InlineData(typeof(WorkflowDefinition))]
    [InlineData(typeof(NodeDefinition))]
    [InlineData(typeof(ConnectionDefinition))]
    [InlineData(typeof(VariableDefinition))]
    [InlineData(typeof(NodeExecutionState))]
    public void BoundTypes_UseTheWorkflowSerializer(Type type) =>
        this.system.Serialization.FindSerializerForType(type).Should().BeOfType<WorkflowMessagePackSerializer>();

    [Fact]
    public void SimpleMessage_RoundTrips()
    {
        var original = new CancelExecution(Guid.NewGuid());

        this.RoundTrip(original).Should().Be(original);
    }

    [Fact]
    public void StatusResponse_RoundTripsLanguageExtMembers()
    {
        var original = new WorkflowStatusResponse(
            Guid.NewGuid(),
            ExecutionState.Running,
            Progress: 50,
            HashMap(("node1", NodeExecutionState.Completed)),
            StartTime: DateTimeOffset.UtcNow,
            EndTime: None,
            Error: Some("oops"));

        var result = this.RoundTrip(original);

        result.ExecutionId.Should().Be(original.ExecutionId);
        result.NodeStates["node1"].Should().Be(NodeExecutionState.Completed);
        result.EndTime.IsNone.Should().BeTrue();
        (result.Error == Some("oops")).Should().BeTrue();
    }

    [Fact]
    public void CreateWorkflowInstance_RoundTripsTheDefinition()
    {
        var original = new CreateWorkflowInstance(
            Guid.NewGuid(),
            new WorkflowDefinition(
                Id: Guid.NewGuid(),
                Name: "Test Workflow",
                Description: "round trip",
                Version: new Version(1, 2, 3),
                Nodes: new Arr<NodeDefinition>(),
                Connections: new Arr<ConnectionDefinition>(),
                Variables: HashMap<string, VariableDefinition>()),
            HashMap(("input1", (object?)"value1")));

        var result = this.RoundTrip(original);

        result.Definition.Name.Should().Be("Test Workflow");
        result.Definition.Version.Should().Be(new Version(1, 2, 3));
        result.Inputs["input1"].Should().Be("value1");
    }

    private T RoundTrip<T>(T message)
        where T : notnull
    {
        var serializer = this.system.Serialization.FindSerializerFor(message);
        return (T)serializer.FromBinary(serializer.ToBinary(message), typeof(T));
    }
}
