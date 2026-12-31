// <copyright file="ExecutionEndpoints.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.V1;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Api.Auth;
using Workflow.Api.Contracts;
using Workflow.Api.Execution;
using Workflow.Core.Models;
using Workflow.Engine.Messages;
using Workflow.Modules.Internal;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>
/// ⚡ Phase 2.7.2 — Execution endpoints (start / by-name / sync / status / cancel / list)~ ✨💖.
/// </summary>
public static class ExecutionEndpoints
{
    /// <summary>The request header that makes repeating a start safe: the same caller and key is the same run.</summary>
    public const string IdempotencyKeyHeader = "Idempotency-Key";

    /// <summary>The response header of a start that was answered with an earlier run.</summary>
    public const string ReplayedHeader = "Idempotency-Replayed";

    private const int MaxReferenceLength = 200;

    /// <summary>Registers the execution endpoints under <c>/api/v1</c>~ ⚡.</summary>
    /// <param name="app">The endpoint route builder.</param>
    /// <returns>The same <paramref name="app"/> for chaining.</returns>
    public static IEndpointRouteBuilder MapExecutionEndpoints(this IEndpointRouteBuilder app)
    {
        var v1 = app.MapV1Group();

        var workflows = v1.MapGroup("/workflows").WithTags("Executions");
        workflows.MapPost("/{id:guid}/execute", ExecuteHandler).WithName("ExecuteWorkflow").RequireAuthorization(AuthConstants.WorkflowExecutePolicy);
        workflows.MapPost("/{id:guid}/execute/sync", ExecuteSyncHandler).WithName("ExecuteWorkflowSync").RequireAuthorization(AuthConstants.WorkflowExecutePolicy);
        workflows.MapPost("/execute/{name}", ExecuteByNameHandler).WithName("ExecuteWorkflowByName").RequireAuthorization(AuthConstants.WorkflowExecutePolicy);

        var executions = v1.MapGroup("/executions").WithTags("Executions");
        executions.MapGet("/{executionId:guid}", StatusHandler).WithName("GetExecution").RequireAuthorization(AuthConstants.WorkflowReadPolicy);
        executions.MapGet("/{executionId:guid}/detail", DetailHandler).WithName("GetExecutionDetail").RequireAuthorization(AuthConstants.WorkflowReadPolicy);
        executions.MapGet("/{executionId:guid}/nodes", NodesHandler).WithName("GetExecutionNodes").RequireAuthorization(AuthConstants.WorkflowReadPolicy);
        executions.MapPost("/{executionId:guid}/cancel", CancelHandler).WithName("CancelExecution").RequireAuthorization(AuthConstants.WorkflowExecutePolicy);
        executions.MapGet("/", ListHandler).WithName("ListExecutions").RequireAuthorization(AuthConstants.WorkflowReadPolicy);

        return app;
    }

    /// <summary>Says why a text can't be a caller's reference, such as the person it acts for.</summary>
    /// <param name="name">The field, for the message.</param>
    /// <param name="value">The text.</param>
    /// <returns>The reason; <c>null</c> when it is fine.</returns>
    internal static string? ReferenceProblem(string name, string value)
        => string.IsNullOrWhiteSpace(value) || value.Length > MaxReferenceLength || value.Any(char.IsControl)
            ? $"{name} must have 1 to {MaxReferenceLength} characters, and no control characters."
            : null;

    private static async Task<IResult> ExecuteHandler(
        HttpContext http,
        Guid id,
        int? revision,
        StartExecutionRequest? request,
        CancellationToken ct)
    {
        var service = http.RequestServices.GetService<IWorkflowExecutionService>();
        if (service is null)
        {
            return ApiResults.ServiceUnavailableProblem("No persistence provider is configured.");
        }

        var (reference, problem) = await ReadReferenceAsync(http, id.ToString(), request).ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        var (inputs, options) = BuildStart(http, request);
        var result = await service.StartAsync(id, inputs, options, revision, reference, ct).ConfigureAwait(false);
        if (!result.Success)
        {
            return MapStartFailure(id, result);
        }

        MarkReplayed(http, result);

        http.Response.Headers["Location"] = $"/api/v1/executions/{result.ExecutionId}";
        return Results.Accepted(
            $"/api/v1/executions/{result.ExecutionId}",
            new ExecutionStartedDto(result.ExecutionId, "accepted"));
    }

    private static async Task<IResult> ExecuteSyncHandler(
        HttpContext http,
        Guid id,
        int? revision,
        StartExecutionRequest? request,
        int? timeoutSeconds,
        CancellationToken ct)
    {
        var service = http.RequestServices.GetService<IWorkflowExecutionService>();
        if (service is null)
        {
            return ApiResults.ServiceUnavailableProblem("No persistence provider is configured.");
        }

        var (reference, problem) = await ReadReferenceAsync(http, id.ToString(), request).ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        var (inputs, options) = BuildStart(http, request);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds ?? 30, 1, 300));

        var (start, final, timedOut) = await service.StartAndWaitAsync(id, inputs, options, timeout, revision, reference, ct).ConfigureAwait(false);
        if (!start.Success)
        {
            return MapStartFailure(id, start);
        }

        MarkReplayed(http, start);

        if (timedOut)
        {
            // 202 + continuation poll URL (Q5)~
            http.Response.Headers["Location"] = $"/api/v1/executions/{start.ExecutionId}";
            return Results.Accepted(
                $"/api/v1/executions/{start.ExecutionId}",
                new { executionId = start.ExecutionId, status = "running" });
        }

        return Results.Ok(ExecutionStatusDto.From(final!));
    }

    private static async Task<IResult> ExecuteByNameHandler(
        HttpContext http,
        string name,
        string? version,
        int? revision,
        StartExecutionRequest? request,
        CancellationToken ct)
    {
        var repo = http.RequestServices.GetService<IWorkflowRepository>();
        var service = http.RequestServices.GetService<IWorkflowExecutionService>();
        if (repo is null || service is null)
        {
            return ApiResults.ServiceUnavailableProblem("No persistence provider is configured.");
        }

        var (reference, problem) = await ReadReferenceAsync(http, $"{name}@{version}", request).ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        // Before the name is looked up: it may have come to mean another workflow since, or none.
        var (inputs, options) = BuildStart(http, request);
        var result = await service.FindRepeatedAsync(inputs, options, revision, reference, ct).ConfigureAwait(false);
        var workflowId = Guid.Empty;
        if (result is null)
        {
            var definition = await ResolveByNameAsync(repo, name, version, ct).ConfigureAwait(false);
            if (definition is null)
            {
                return ApiResults.NotFoundProblem($"No active workflow named '{name}'{(version is null ? string.Empty : $" v{version}")} was found.");
            }

            workflowId = definition.Id;
            result = await service.StartAsync(definition.Id, inputs, options, revision, reference, ct).ConfigureAwait(false);
        }

        if (!result.Success)
        {
            return MapStartFailure(workflowId, result);
        }

        MarkReplayed(http, result);

        http.Response.Headers["Location"] = $"/api/v1/executions/{result.ExecutionId}";
        return Results.Accepted(
            $"/api/v1/executions/{result.ExecutionId}",
            new ExecutionStartedDto(result.ExecutionId, "accepted"));
    }

    private static async Task<IResult> StatusHandler(HttpContext http, Guid executionId, CancellationToken ct)
    {
        var service = http.RequestServices.GetService<IWorkflowExecutionService>();
        if (service is null)
        {
            return ApiResults.ServiceUnavailableProblem("No persistence provider is configured.");
        }

        var status = await service.GetStatusAsync(executionId, ct).ConfigureAwait(false);
        return status is null
            ? ApiResults.NotFoundProblem($"Execution '{executionId}' was not found.")
            : Results.Ok(ExecutionStatusDto.From(status));
    }

    private static async Task<IResult> DetailHandler(HttpContext http, Guid executionId, CancellationToken ct)
    {
        var history = http.RequestServices.GetService<IExecutionHistoryRepository>();
        if (history is null)
        {
            return ApiResults.ServiceUnavailableProblem("No persistence provider is configured.");
        }

        var record = await history.GetExecutionAsync(executionId, ct).ConfigureAwait(false);
        if (record is null)
        {
            return ApiResults.NotFoundProblem($"Execution '{executionId}' was not found.");
        }

        var detail = ExecutionDetailDto.From(record);
        if (record.State is ExecutionState.Waiting or ExecutionState.Running or ExecutionState.Paused
            && http.RequestServices.GetService<IPersistenceProvider>()?.RunWaits is { } store)
        {
            var open = await store.ListAsync(new WaitFilter(ExecutionId: executionId), new Pagination(1, Pagination.MaxPageSize), ct).ConfigureAwait(false);
            if (open.Items.Count > 0 || record.State == ExecutionState.Waiting)
            {
                var waits = await WaitEndpoints.DescribeAsync(http, open.Items, ct).ConfigureAwait(false);
                detail = detail with { Waits = waits.Select(w => new RunWaitDto(w.NodeId, w.Since, w.Deadline, w.Type, w.MayAnswer, w.Reason, w.Question, w.Values, w.IsApproval, w.Reference)).ToList() };
            }
        }

        return Results.Ok(detail);
    }

    private static async Task<IResult> NodesHandler(HttpContext http, Guid executionId, CancellationToken ct)
    {
        var history = http.RequestServices.GetService<IExecutionHistoryRepository>();
        if (history is null)
        {
            return ApiResults.ServiceUnavailableProblem("No persistence provider is configured.");
        }

        var records = await history.GetNodeExecutionsAsync(executionId, ct).ConfigureAwait(false);
        var dto = records
            .OrderBy(r => r.StartedAt)
            .Select(NodeExecutionRecordDto.From)
            .ToList();

        return Results.Ok(dto);
    }

    private static async Task<IResult> CancelHandler(HttpContext http, Guid executionId, CancellationToken ct)
    {
        var service = http.RequestServices.GetService<IWorkflowExecutionService>();
        if (service is null)
        {
            return ApiResults.ServiceUnavailableProblem("No persistence provider is configured.");
        }

        var cancelled = await service.CancelAsync(executionId, http.ResolveChange(), ct).ConfigureAwait(false);
        return cancelled
            ? Results.Ok(new { executionId, cancelled = true })
            : ApiResults.NotFoundProblem($"Execution '{executionId}' was not found.");
    }

    private static async Task<IResult> ListHandler(
        HttpContext http,
        Guid? workflowId,
        string? correlationId,
        string? status,
        DateTimeOffset? from,
        DateTimeOffset? to,
        int? page,
        int? pageSize,
        CancellationToken ct)
    {
        var history = http.RequestServices.GetService<IExecutionHistoryRepository>();
        if (history is null)
        {
            return ApiResults.ServiceUnavailableProblem("No persistence provider is configured.");
        }

        if (workflowId is null && string.IsNullOrEmpty(correlationId))
        {
            return ApiResults.BadRequestProblem("A workflowId or correlationId query parameter is required.");
        }

        if (workflowId == Guid.Empty)
        {
            return ApiResults.BadRequestProblem("The workflowId query parameter is empty.");
        }

        ExecutionState[]? states = null;
        if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<ExecutionState>(status, ignoreCase: true, out var parsed))
        {
            states = new[] { parsed };
        }

        var filter = new ExecutionFilter(States: states, StartedAfter: from, StartedBefore: to, CorrelationId: string.IsNullOrEmpty(correlationId) ? null : correlationId);
        var paged = await history.FindExecutionsAsync(workflowId, filter, PaginationBinding.From(page, pageSize), ct).ConfigureAwait(false);

        var dto = new PageDto<ExecutionDto>(
            paged.Items.Select(r => new ExecutionDto(r.ExecutionId, r.WorkflowId, r.State.ToString(), r.StartedAt, r.CompletedAt, r.TriggeredBy, r.WorkflowRevision, r.Request?.CorrelationId, r.Decision)).ToList(),
            paged.TotalCount,
            paged.Page,
            paged.PageSize,
            paged.TotalPages);

        return Results.Ok(dto);
    }

    private static (IReadOnlyDictionary<string, object?> Inputs, ExecutionStartOptions Options) BuildStart(
        HttpContext http,
        StartExecutionRequest? request)
    {
        var inputs = new Dictionary<string, object?>();
        if (request?.Inputs is not null)
        {
            foreach (var (key, value) in request.Inputs)
            {
                inputs[key] = value is System.Text.Json.JsonElement je ? JsonValueConverter.FromElement(je) : value;
            }
        }

        var writeMode = ParseWriteMode(request?.VariableWriteMode);
        var options = new ExecutionStartOptions(http.ResolveCallerId(), writeMode);
        return (inputs, options);
    }

    // Before anything starts: what the caller tells about the run, or why it may not.
    private static async Task<(StartReference Reference, IResult? Problem)> ReadReferenceAsync(
        HttpContext http,
        string target,
        StartExecutionRequest? request)
    {
        string? key = http.Request.Headers.TryGetValue(IdempotencyKeyHeader, out var header) ? header.ToString() : null;
        var reference = new StartReference(target, key, request?.CorrelationId, request?.OnBehalfOf);
        if (request?.Callback is { } callback)
        {
            if (http.RequestServices.GetRequiredService<CompletionOptions>().Find(callback) is not { } endpoint)
            {
                return (reference, ApiResults.BadRequestProblem("This server has no callback endpoint of that name. An administrator configures them."));
            }

            if (http.RequestServices.GetService<IPersistenceProvider>()?.CompletionNotices is null)
            {
                return (reference, ApiResults.BadRequestProblem("This server's store can't keep completion notices, so it takes no request with a callback. It needs SQLite or Postgres for the run history."));
            }

            reference = reference with { Callback = endpoint };
        }

        foreach (var (name, value) in new[]
        {
            (IdempotencyKeyHeader, key),
            ("correlationId", reference.CorrelationId),
            ("onBehalfOf", reference.OnBehalfOf),
        })
        {
            if (value is not null && ReferenceProblem(name, value) is { } wrong)
            {
                return (reference, ApiResults.BadRequestProblem(wrong));
            }
        }

        if (reference.OnBehalfOf is not null)
        {
            var authorization = http.RequestServices.GetRequiredService<IAuthorizationService>();
            if (!(await authorization.AuthorizeAsync(http.User, AuthConstants.DelegatePolicy).ConfigureAwait(false)).Succeeded)
            {
                return (reference, ApiResults.ForbiddenProblem($"Only a caller with the role {AuthConstants.DelegateRole} can start a run on behalf of somebody."));
            }
        }

        return (reference, null);
    }

    private static void MarkReplayed(HttpContext http, StartResult result)
    {
        if (result.Replayed)
        {
            http.Response.Headers[ReplayedHeader] = "true";
        }
    }

    private static VariableWriteMode ParseWriteMode(string? value)
        => value?.ToLowerInvariant() switch
        {
            "workflow" => VariableWriteMode.Workflow,
            "dual" => VariableWriteMode.Dual,
            _ => VariableWriteMode.Execution,
        };

    private static async Task<WorkflowDefinition?> ResolveByNameAsync(
        IWorkflowRepository repo,
        string name,
        string? version,
        CancellationToken ct)
    {
        // Filter by name, then pick the exact-name match with the newest version (or the pinned version)~
        var page = await repo.GetAllAsync(
            new WorkflowFilter(NameContains: name, IsActive: true),
            new Pagination(1, Pagination.MaxPageSize),
            ct).ConfigureAwait(false);

        var matches = page.Items.Where(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(version) && Version.TryParse(version, out var pinned))
        {
            return matches.FirstOrDefault(d => d.Version == pinned);
        }

        return matches.OrderByDescending(d => d.Version).FirstOrDefault();
    }

    private static IResult MapStartFailure(Guid workflowId, StartResult result)
    {
        var detail = result.Errors.Count > 0 ? string.Join("; ", result.Errors) : "Failed to start execution.";
        if (result.RevisionMissing)
        {
            return ApiResults.NotFoundProblem(detail);
        }

        if (result.KeyReused)
        {
            return ApiResults.Problem422(detail);
        }

        if (result.Unavailable)
        {
            return ApiResults.ServiceUnavailableProblem(detail);
        }

        return detail.Contains("not found", StringComparison.OrdinalIgnoreCase)
            ? ApiResults.NotFoundProblem($"Workflow '{workflowId}' was not found.")
            : ApiResults.BadRequestProblem(detail);
    }
}
