// ────────────────────────────────────────────────────────────────────────────────
// Copyright © GlutenFree 2025. Made with love by Ami-Chan! UwU 💖
// Licensed under the MIT License.
// ────────────────────────────────────────────────────────────────────────────────

using Akka.Actor;
using Akka.Configuration;
using MessagePack;

namespace Workflow.Engine.Serialization;

/// <summary>
/// Provides helper methods for configuring Akka.NET ActorSystem with
/// MessagePack serialization for workflow messages and LanguageExt types.
/// </summary>
/// <remarks>
/// CopilotNote: The HOCON binds workflow messages to <see cref="WorkflowMessagePackSerializer"/>.
/// The same options are exposed here for direct MessagePack serialization.
///
/// Usage for ActorSystem:
/// <code>
/// var config = ConfigurationFactory.ParseString(MsgPack2Setup.GetSerializationHocon());
/// var system = ActorSystem.Create("MySystem", config);
/// </code>
///
/// Usage for direct MessagePack serialization:
/// <code>
/// var bytes = MessagePackSerializer.Serialize(obj, MsgPack2Setup.WorkflowOptions);
/// </code>
/// </remarks>
public static class MsgPack2Setup
{
    /// <summary>
    /// Gets the MessagePackSerializerOptions configured with LanguageExt type support.
    /// Use this for direct MessagePack serialization outside of Akka.NET.
    /// </summary>
    /// <remarks>
    /// The contractless chain covers records without MessagePack attributes (the Core models) and
    /// LanguageExt collections. MessagePack 4 treats data as untrusted by default.
    /// </remarks>
    public static MessagePackSerializerOptions WorkflowOptions { get; } =
        new MessagePackSerializerOptions(
            new MessagePackFormatterResolver(MessagePackFormatterFactory.Default.WithContractless()))
            .WithLz4BlockArray();

    /// <summary>
    /// Gets the HOCON configuration string for Akka.NET serialization with MessagePack.
    /// </summary>
    /// <returns>HOCON configuration string for Akka.NET serialization.</returns>
    public static string GetSerializationHocon()
    {
        return """
            akka {
                actor {
                    serializers {
                        messagepack = "Workflow.Engine.Serialization.WorkflowMessagePackSerializer, Workflow.Engine"
                    }

                    serialization-bindings {
                        # Bind all workflow messages to MessagePack 📦
                        "Workflow.Engine.Messages.IWorkflowMessage, Workflow.Engine" = messagepack

                        # Bind core model types used in messages 🎀
                        "Workflow.Core.Models.WorkflowDefinition, Workflow.Core" = messagepack
                        "Workflow.Core.Models.NodeDefinition, Workflow.Core" = messagepack
                        "Workflow.Core.Models.ConnectionDefinition, Workflow.Core" = messagepack
                        "Workflow.Core.Models.VariableDefinition, Workflow.Core" = messagepack
                        "Workflow.Core.Models.NodeExecutionState, Workflow.Core" = messagepack
                    }
                }
            }
            """;
    }

    /// <summary>
    /// Gets the HOCON configuration for testing without full serialization.
    /// </summary>
    /// <returns>HOCON configuration string for test environments.</returns>
    public static string GetTestHocon()
    {
        return """
            akka {
                actor {
                    provider = "Akka.Actor.LocalActorRefProvider, Akka"
                }
                log-dead-letters = off
                log-dead-letters-during-shutdown = off
            }
            """;
    }

    /// <summary>
    /// Creates an Akka.NET Config object with serialization settings.
    /// </summary>
    /// <returns>Config object for ActorSystem creation.</returns>
    public static Config CreateSerializationConfig()
    {
        return ConfigurationFactory.ParseString(GetSerializationHocon());
    }

    /// <summary>
    /// Creates an Akka.NET Config object for testing.
    /// </summary>
    /// <returns>Config object for test ActorSystem creation.</returns>
    public static Config CreateTestConfig()
    {
        return ConfigurationFactory.ParseString(GetTestHocon());
    }
}
