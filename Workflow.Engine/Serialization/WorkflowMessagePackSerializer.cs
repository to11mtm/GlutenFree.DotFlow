// ────────────────────────────────────────────────────────────────────────────────
// Copyright © GlutenFree 2025. Made with love by Ami-Chan! UwU 💖
// Licensed under the MIT License.
// ────────────────────────────────────────────────────────────────────────────────

using Akka.Actor;
using Akka.Serialization;
using MessagePack;
using Workflow.Core.Models;
using Workflow.Engine.Messages;

namespace Workflow.Engine.Serialization;

/// <summary>
/// Akka.NET serializer for workflow messages, backed by <see cref="MsgPack2Setup.WorkflowOptions"/>.
/// </summary>
/// <remarks>
/// Replaces the Akka.Serialization.MessagePack2 package: it is built against MessagePack 2.x and
/// can't load next to the MessagePack 4 that Akka.NET 1.6 brings in.
/// <para>
/// Only messages between the API/supervisor and an execution's owner node cross the wire (an
/// execution's actors stay on one node). <see cref="CreateWorkflowInstance"/> and the definition
/// models go through <see cref="WireValues"/>, which keeps the CLR type of every input value; see
/// there for the supported input types. <c>FromBinary</c> only accepts workflow message and model
/// types, so a manifest can't make it build anything else. Never switch this to MessagePack typeless:
/// it loads whatever CLR type the payload names.
/// </para>
/// </remarks>
public sealed class WorkflowMessagePackSerializer : Serializer
{
    /// <summary>
    /// Initializes a new instance of the <see cref="WorkflowMessagePackSerializer"/> class.
    /// </summary>
    /// <param name="system">The actor system that owns this serializer.</param>
    public WorkflowMessagePackSerializer(ExtendedActorSystem system)
        : base(system)
    {
    }

    /// <inheritdoc/>
    /// <remarks>Goes on the wire, so never change it. Akka.NET reserves 1-100.</remarks>
    public override int Identifier => 20260;

    /// <inheritdoc/>
    public override bool IncludeManifest => true;

    /// <summary>
    /// Checks a message can be sent to another node, throwing a <see cref="WireSerializationException"/>
    /// that names the offending input or property if not. Akka's remoting only logs a serialization
    /// failure and the caller then times out, so senders should call this before a remote Ask.
    /// </summary>
    /// <param name="message">The message about to be sent.</param>
    public static void EnsureSendable(object message)
    {
        ArgumentNullException.ThrowIfNull(message);
        _ = Encode(message);
    }

    /// <inheritdoc/>
    public override byte[] ToBinary(object obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return Encode(obj);
    }

    /// <inheritdoc/>
    public override object FromBinary(byte[] bytes, Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (!IsAllowed(type))
        {
            throw new NotSupportedException($"{type} is not a workflow message type and can't be deserialized.");
        }

        if (type == typeof(CreateWorkflowInstance))
        {
            return WireValues.FromWire(
                MessagePackSerializer.Deserialize<CreateWorkflowInstanceWire>(bytes, MsgPack2Setup.WorkflowOptions)!);
        }

        if (type == typeof(PlaceExecution))
        {
            var wire = MessagePackSerializer.Deserialize<PlaceExecutionWire>(bytes, MsgPack2Setup.WorkflowOptions)!;
            return new PlaceExecution(wire.ExecutionId, WireValues.FromWire(wire.Create), wire.Hops);
        }

        if (IsJsonModel(type))
        {
            return WireValues.ModelFromJson(bytes, type);
        }

        return MessagePackSerializer.Deserialize(type, bytes, MsgPack2Setup.WorkflowOptions)!;
    }

    private static byte[] Encode(object obj)
    {
        if (obj is CreateWorkflowInstance create)
        {
            return MessagePackSerializer.Serialize(WireValues.ToWire(create), MsgPack2Setup.WorkflowOptions);
        }

        if (obj is PlaceExecution place)
        {
            return MessagePackSerializer.Serialize(
                new PlaceExecutionWire(place.ExecutionId, WireValues.ToWire(place.Create), place.Hops),
                MsgPack2Setup.WorkflowOptions);
        }

        if (IsJsonModel(obj.GetType()))
        {
            return WireValues.ModelToJson(obj);
        }

        return MessagePackSerializer.Serialize(obj.GetType(), obj, MsgPack2Setup.WorkflowOptions);
    }

    private static bool IsJsonModel(Type type) =>
        type == typeof(WorkflowDefinition) || type == typeof(NodeDefinition) ||
        type == typeof(ConnectionDefinition) || type == typeof(VariableDefinition);

    private static bool IsAllowed(Type type) =>
        typeof(IWorkflowMessage).IsAssignableFrom(type) || IsJsonModel(type) || type == typeof(NodeExecutionState);
}
