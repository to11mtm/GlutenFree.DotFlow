// ────────────────────────────────────────────────────────────────────────────────
// Copyright © GlutenFree 2025. Made with love by Ami-Chan! UwU 💖
// Licensed under the MIT License.
// ────────────────────────────────────────────────────────────────────────────────

using Akka.Actor;
using Akka.Serialization;
using MessagePack;

namespace Workflow.Engine.Serialization;

/// <summary>
/// Akka.NET serializer for workflow messages, backed by <see cref="MsgPack2Setup.WorkflowOptions"/>.
/// </summary>
/// <remarks>
/// Replaces the Akka.Serialization.MessagePack2 package: it is built against MessagePack 2.x and
/// can't load next to the MessagePack 4 that Akka.NET 1.6 brings in.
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

    /// <inheritdoc/>
    public override byte[] ToBinary(object obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return MessagePackSerializer.Serialize(obj.GetType(), obj, MsgPack2Setup.WorkflowOptions);
    }

    /// <inheritdoc/>
    public override object FromBinary(byte[] bytes, Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return MessagePackSerializer.Deserialize(type, bytes, MsgPack2Setup.WorkflowOptions)!;
    }
}
