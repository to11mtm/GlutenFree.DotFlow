// <copyright file="DataProtectionCheckpointProtector.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Cluster;

using Microsoft.AspNetCore.DataProtection;
using Workflow.Engine.Cluster;

/// <summary>
/// Phase 4.4 — encrypts execution checkpoints (they hold variables and node outputs, secrets included)
/// with ASP.NET Data Protection. Every node must share the key ring, or a checkpoint written by one node
/// can't be read by the node that recovers the run.
/// </summary>
public sealed class DataProtectionCheckpointProtector : IExecutionCheckpointProtector
{
    /// <summary>The Data Protection purpose; binds checkpoint ciphertext to this feature.</summary>
    public const string Purpose = "DotFlow.ExecutionCheckpoint.v1";

    private readonly IDataProtector protector;

    /// <summary>Initializes a new instance of the <see cref="DataProtectionCheckpointProtector"/> class.</summary>
    /// <param name="provider">The Data Protection provider.</param>
    public DataProtectionCheckpointProtector(IDataProtectionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        this.protector = provider.CreateProtector(Purpose);
    }

    /// <inheritdoc/>
    public byte[] Protect(byte[] plain) => this.protector.Protect(plain);

    /// <inheritdoc/>
    public byte[] Unprotect(byte[] protectedBytes) => this.protector.Unprotect(protectedBytes);
}
