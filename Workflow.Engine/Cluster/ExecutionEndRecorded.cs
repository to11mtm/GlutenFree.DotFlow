// <copyright file="ExecutionEndRecorded.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Engine.Cluster;

using Akka.Actor;

/// <summary>
/// Phase 4.4.6 — an executor tells its parent (always on the same node) that its run has ended and every queued
/// history write was answered, successfully or not. The terminal event itself comes before those writes.
/// </summary>
/// <param name="ExecutionId">The execution.</param>
public sealed record ExecutionEndRecorded(Guid ExecutionId) : INoSerializationVerificationNeeded;
