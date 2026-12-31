// <copyright file="ActorWorkflowLauncher.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Webhooks;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Workflow.Api.Execution;
using Workflow.Core.Models;
using Workflow.Engine.Messages;
using Workflow.Persistence.Abstractions;

/// <summary>
///  Phase 2.3.9 — Production <see cref="IWorkflowLauncher"/> that dispatches workflow
/// executions through the Akka.NET <c>WorkflowSupervisor</c> actor~ ✨.
/// </summary>
/// <remarks>
/// <para>
/// Replaces <see cref="NullWorkflowLauncher"/> as the default in production DI. Steps:
/// <list type="number">
///   <item>Load <see cref="WorkflowDefinition"/> from <see cref="IWorkflowRepository"/> by
///         <see cref="WebhookRegistration.WorkflowDefinitionId"/>.</item>
///   <item>Start it through <see cref="RunStarter"/>, as the execution API does.</item>
/// </list>
/// </para>
/// <para>
/// CopilotNote: All failure paths throw <see cref="WorkflowLaunchException"/> so
/// <see cref="WebhookDispatcher"/> can return a clean 500 without leaking actor internals~
/// </para>
/// </remarks>
public sealed class ActorWorkflowLauncher : IWorkflowLauncher
{
    private readonly IWorkflowRepository _workflowRepo;
    private readonly ILogger<ActorWorkflowLauncher> _logger;
    private readonly RunStarter _starter;

    /// <summary>
    /// Initialises the launcher~ .
    /// </summary>
    /// <param name="supervisorRef">DI wrapper around the supervisor actor reference.</param>
    /// <param name="workflowRepo">Repository used to load the workflow definition by ID.</param>
    /// <param name="logger">Logger for operation traces and error details.</param>
    /// <param name="metrics">
    /// §9.3: execution metrics — a launched run counts as started here; its terminal outcome is
    /// recorded by <see cref="Workflow.Api.Observability.ExecutionMetricsRecorder"/>.
    /// </param>
    /// <param name="cluster">The cluster options; with clustering enabled the executing node counts the run, not this one.</param>
    /// <param name="history">Where runs are recorded; <c>null</c> when there is no store.</param>
    public ActorWorkflowLauncher(
        WorkflowSupervisorActorRef supervisorRef,
        IWorkflowRepository workflowRepo,
        ILogger<ActorWorkflowLauncher> logger,
        Workflow.Api.Observability.IWorkflowMetrics? metrics = null,
        Workflow.Engine.Cluster.ClusterOptions? cluster = null,
        IExecutionHistoryRepository? history = null)
    {
        ArgumentNullException.ThrowIfNull(supervisorRef);
        _workflowRepo = workflowRepo ?? throw new ArgumentNullException(nameof(workflowRepo));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _starter = new RunStarter(supervisorRef, history, metrics, cluster is { Enabled: true }, logger);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Loads the workflow definition, starts it and returns the execution ID.
    /// </remarks>
    public async Task<Guid> LaunchAsync(
        WebhookRegistration registration,
        IReadOnlyDictionary<string, object?> inputs,
        CancellationToken ct = default)
    {
        // 1️⃣ Load workflow definition~
        WorkflowDefinition? definition;
        try
        {
            definition = await _workflowRepo
                .GetByIdAsync(registration.WorkflowDefinitionId, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(
                ex,
                " Failed to load workflow definition {DefinitionId} for webhook '{WebhookId}'~",
                registration.WorkflowDefinitionId, registration.WebhookId);
            throw new WorkflowLaunchException(
                registration.WebhookId,
                registration.WorkflowDefinitionId,
                $"Failed to load workflow definition '{registration.WorkflowDefinitionId}'.",
                ex);
        }

        if (definition is null)
        {
            _logger.LogWarning(
                " Workflow definition {DefinitionId} not found for webhook '{WebhookId}'~",
                registration.WorkflowDefinitionId, registration.WebhookId);
            throw new WorkflowLaunchException(
                registration.WebhookId,
                registration.WorkflowDefinitionId,
                $"Workflow definition '{registration.WorkflowDefinitionId}' was not found.");
        }

        // 2️⃣ Record it and start it, the same way as the execution API~
        var options = new ExecutionStartOptions($"webhook:{registration.WebhookId}");
        var result = (await _starter.StartAsync(definition, inputs, options, revision: null, request: null, ct).ConfigureAwait(false))!;
        if (!result.Success)
        {
            throw new WorkflowLaunchException(
                registration.WebhookId,
                registration.WorkflowDefinitionId,
                $"The workflow could not be started: {string.Join("; ", result.Errors)}");
        }

        _logger.LogInformation(
            "Workflow {DefinitionId} launched as execution {ExecutionId} via webhook '{WebhookId}'",
            registration.WorkflowDefinitionId, result.ExecutionId, registration.WebhookId);
        return result.ExecutionId;
    }
}

