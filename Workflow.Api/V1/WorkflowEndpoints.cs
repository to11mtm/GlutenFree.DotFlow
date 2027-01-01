// <copyright file="WorkflowEndpoints.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.V1;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Workflow.Api.Auth;
using Workflow.Api.Contracts;
using Workflow.Core.Models;
using Workflow.Modules.Validation;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>
/// 📋 Phase 2.7.1 — Workflow definition CRUD endpoints over <see cref="IWorkflowRepository"/>~ ✨💖.
/// </summary>
public static class WorkflowEndpoints
{
    private const string NoRevisions = "This server's store keeps no workflow revisions (SQLite, Postgres and NATS do).";

    /// <summary>Registers the <c>/api/v1/workflows</c> endpoints~ 📋.</summary>
    /// <param name="app">The endpoint route builder.</param>
    /// <returns>The same <paramref name="app"/> for chaining.</returns>
    public static IEndpointRouteBuilder MapWorkflowEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapV1Group().MapGroup("/workflows").WithTags("Workflows");

        group.MapGet("/", ListHandler).WithName("ListWorkflows").RequireAuthorization(AuthConstants.WorkflowReadPolicy);
        group.MapGet("/{id:guid}", GetHandler).WithName("GetWorkflow").RequireAuthorization(AuthConstants.WorkflowReadPolicy);
        group.MapGet("/{id:guid}/revisions", ListRevisionsHandler).WithName("ListWorkflowRevisions").RequireAuthorization(AuthConstants.WorkflowReadPolicy);
        group.MapGet("/{id:guid}/revisions/{revision:int}", GetRevisionHandler).WithName("GetWorkflowRevision").RequireAuthorization(AuthConstants.WorkflowReadPolicy);
        group.MapPost("/", CreateHandler).WithName("CreateWorkflow").RequireAuthorization(AuthConstants.WorkflowWritePolicy);
        group.MapPost("/validate", ValidateHandler).WithName("ValidateWorkflow").RequireAuthorization(AuthConstants.WorkflowReadPolicy);
        group.MapPut("/{id:guid}", UpdateHandler).WithName("UpdateWorkflow").RequireAuthorization(AuthConstants.WorkflowWritePolicy);
        group.MapDelete("/{id:guid}", DeleteHandler).WithName("DeleteWorkflow").RequireAuthorization(AuthConstants.AdminPolicy);
        group.MapPost("/{id:guid}/restore", RestoreHandler).WithName("RestoreWorkflow").RequireAuthorization(AuthConstants.WorkflowWritePolicy);

        return app;
    }

    private static async Task<IResult> ListHandler(
        HttpContext http,
        string? name,
        string? tag,
        int? page,
        int? pageSize,
        CancellationToken ct)
    {
        var repo = http.RequestServices.GetService<IWorkflowRepository>();
        if (repo is null)
        {
            return ApiResults.ServiceUnavailableProblem("No persistence provider is configured.");
        }

        var filter = new WorkflowFilter(
            NameContains: string.IsNullOrWhiteSpace(name) ? null : name,
            IsActive: true,
            Tags: string.IsNullOrWhiteSpace(tag) ? null : new[] { tag });

        var paged = await repo.GetAllAsync(filter, PaginationBinding.From(page, pageSize), ct).ConfigureAwait(false);
        var dto = new PageDto<WorkflowSummaryDto>(
            paged.Items.Select(WorkflowSummaryDto.From).ToList(),
            paged.TotalCount,
            paged.Page,
            paged.PageSize,
            paged.TotalPages);

        return Results.Ok(dto);
    }

    private static async Task<IResult> GetHandler(HttpContext http, Guid id, CancellationToken ct)
    {
        var repo = http.RequestServices.GetService<IWorkflowRepository>();
        if (repo is null)
        {
            return ApiResults.ServiceUnavailableProblem("No persistence provider is configured.");
        }

        var definition = await repo.GetByIdAsync(id, ct).ConfigureAwait(false);
        return definition is null
            ? ApiResults.NotFoundProblem($"Workflow '{id}' was not found.")
            : Results.Ok(definition);
    }

    private static async Task<IResult> ListRevisionsHandler(HttpContext http, Guid id, int? page, int? pageSize, CancellationToken ct)
    {
        var repo = http.RequestServices.GetService<IWorkflowRepository>();
        if (repo is null)
        {
            return ApiResults.ServiceUnavailableProblem("No persistence provider is configured.");
        }

        if (!repo.SupportsRevisions)
        {
            return ApiResults.BadRequestProblem(NoRevisions);
        }

        var paged = await repo.ListRevisionsAsync(id, PaginationBinding.From(page, pageSize), ct).ConfigureAwait(false);
        return paged.TotalCount == 0
            ? ApiResults.NotFoundProblem($"Workflow '{id}' was not found.")
            : Results.Ok(new PageDto<WorkflowRevisionInfo>(paged.Items, paged.TotalCount, paged.Page, paged.PageSize, paged.TotalPages));
    }

    private static async Task<IResult> GetRevisionHandler(HttpContext http, Guid id, int revision, CancellationToken ct)
    {
        var repo = http.RequestServices.GetService<IWorkflowRepository>();
        if (repo is null)
        {
            return ApiResults.ServiceUnavailableProblem("No persistence provider is configured.");
        }

        if (!repo.SupportsRevisions)
        {
            return ApiResults.BadRequestProblem(NoRevisions);
        }

        var definition = await repo.GetRevisionAsync(id, revision, ct).ConfigureAwait(false);
        return definition is null
            ? ApiResults.NotFoundProblem($"Workflow '{id}' has no revision {revision}.")
            : Results.Ok(definition);
    }

    private static async Task<ValidationResult> ValidateAsync(HttpContext http, ModuleAwareWorkflowValidator validator, WorkflowDefinition definition, CancellationToken ct)
    {
        var services = http.RequestServices;
        var result = await WaitTypeChecker.AddToAsync(validator.Validate(definition), definition, services.GetService<Workflow.Modules.Abstractions.IWaitTypes>(), ct).ConfigureAwait(false);
        result = await MessageTriggerChecker.AddToAsync(result, definition, services.GetService<Workflow.Modules.Abstractions.IMessageSources>(), ct).ConfigureAwait(false);
        return await AskConnectionChecker.AddToAsync(result, definition, services.GetService<Workflow.Modules.Abstractions.IQuestionSender>(), ct).ConfigureAwait(false);
    }

    private static async Task<IResult> ValidateHandler(
        HttpContext http,
        WorkflowDefinition definition,
        ModuleAwareWorkflowValidator validator,
        CancellationToken ct)
    {
        // 🧮 Phase 3.3 D14 — dry-run validation for the designer's save gate. No persistence.
        var result = await ValidateAsync(http, validator, definition, ct).ConfigureAwait(false);
        var issues = new List<WorkflowValidationIssueDto>();
        foreach (var e in result.Errors)
        {
            issues.Add(new WorkflowValidationIssueDto("error", e.Message, e.NodeId));
        }

        issues.AddRange(WarningsOf(result));
        return Results.Ok(new WorkflowValidationResultDto(result.IsValid, issues));
    }

    private static IEnumerable<WorkflowValidationIssueDto> WarningsOf(ValidationResult result)
        => result.Warnings.Select(w => new WorkflowValidationIssueDto("warning", w.Message, w.NodeId));

    /// <summary>
    /// The saved workflow, with a field <c>warnings</c> if there are any. Sending it back with the workflow does no
    /// harm: the field is ignored.
    /// </summary>
    private static object? WithWarnings(HttpContext http, WorkflowDefinition? saved, ValidationResult validation)
    {
        if (saved is null || validation.Warnings.Count == 0)
        {
            return saved;
        }

        var options = http.RequestServices.GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
        var json = JsonSerializer.SerializeToNode(saved, options)!.AsObject();
        json["warnings"] = JsonSerializer.SerializeToNode(WarningsOf(validation).ToList(), options);
        return json;
    }

    private static async Task<IResult> CreateHandler(
        HttpContext http,
        WorkflowDefinition definition,
        ModuleAwareWorkflowValidator validator,
        CancellationToken ct)
    {
        var repo = http.RequestServices.GetService<IWorkflowRepository>();
        if (repo is null)
        {
            return ApiResults.ServiceUnavailableProblem("No persistence provider is configured.");
        }

        // Server assigns the id on create — ignore any client-supplied id~
        var toCreate = definition with { Id = Guid.Empty };

        var validation = await ValidateAsync(http, validator, toCreate, ct).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            return ApiResults.ValidationProblem422(validation);
        }

        var id = await repo.CreateAsync(toCreate, http.ResolveChange(), ct).ConfigureAwait(false);
        var stored = await repo.GetByIdAsync(id, ct).ConfigureAwait(false);
        await SecretVariablesAfterSaveAsync(http, stored, ct).ConfigureAwait(false);
        return Results.Created($"/api/v1/workflows/{id}", WithWarnings(http, stored, validation));
    }

    private static async Task<IResult> UpdateHandler(
        HttpContext http,
        Guid id,
        WorkflowDefinition definition,
        ModuleAwareWorkflowValidator validator,
        CancellationToken ct)
    {
        var repo = http.RequestServices.GetService<IWorkflowRepository>();
        if (repo is null)
        {
            return ApiResults.ServiceUnavailableProblem("No persistence provider is configured.");
        }

        var existing = await repo.GetByIdAsync(id, ct).ConfigureAwait(false);
        if (existing is null)
        {
            return ApiResults.NotFoundProblem($"Workflow '{id}' was not found.");
        }

        // Optimistic version guard: if the client sent an older/mismatched version, 409~
        if (definition.Version < existing.Version)
        {
            return ApiResults.ConflictProblem(
                $"Version conflict: incoming v{definition.Version} is older than stored v{existing.Version}.");
        }

        if (definition.Revision is { } basedOn)
        {
            if (!repo.SupportsRevisions)
            {
                return ApiResults.BadRequestProblem(NoRevisions + " Send the workflow without 'revision'.");
            }

            if (basedOn != existing.Revision)
            {
                return ApiResults.ConflictProblem(new WorkflowRevisionConflictException(id, basedOn, existing.Revision ?? 0).Message);
            }
        }

        var toUpdate = definition with { Id = id };
        var validation = await ValidateAsync(http, validator, toUpdate, ct).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            return ApiResults.ValidationProblem422(validation);
        }

        // Return what this call saved, not what is stored by now: the client bases its next save on this revision,
        // and another save may already have followed.
        WorkflowDefinition updated;
        try
        {
            updated = await repo.UpdateAsync(id, toUpdate, http.ResolveChange(), ct).ConfigureAwait(false);
        }
        catch (WorkflowRevisionConflictException ex)
        {
            return ApiResults.ConflictProblem(ex.Message);
        }

        await SecretVariablesAfterSaveAsync(http, updated, ct).ConfigureAwait(false);
        return Results.Ok(WithWarnings(http, updated, validation));
    }

    private static async Task<IResult> DeleteHandler(HttpContext http, Guid id, bool? purge, CancellationToken ct)
    {
        var repo = http.RequestServices.GetService<IWorkflowRepository>();
        if (repo is null)
        {
            return ApiResults.ServiceUnavailableProblem("No persistence provider is configured.");
        }

        if (purge == true)
        {
            // Refuse to purge if there are active (non-terminal) executions~ 🛡️
            var history = http.RequestServices.GetService<IExecutionHistoryRepository>();
            if (history is not null && await HasActiveExecutionsAsync(history, id, ct).ConfigureAwait(false))
            {
                return ApiResults.ConflictProblem($"Workflow '{id}' has active executions and cannot be purged.");
            }

            var purged = await repo.PurgeAsync(id, http.ResolveChange(), ct).ConfigureAwait(false);
            return purged ? Results.NoContent() : ApiResults.NotFoundProblem($"Workflow '{id}' was not found.");
        }

        var deleted = await repo.DeleteAsync(id, http.ResolveChange(), ct).ConfigureAwait(false);
        return deleted ? Results.NoContent() : ApiResults.NotFoundProblem($"Workflow '{id}' was not found.");
    }

    private static async Task<IResult> RestoreHandler(HttpContext http, Guid id, CancellationToken ct)
    {
        var repo = http.RequestServices.GetService<IWorkflowRepository>();
        if (repo is null)
        {
            return ApiResults.ServiceUnavailableProblem("No persistence provider is configured.");
        }

        var restored = await repo.RestoreAsync(id, http.ResolveChange(), ct).ConfigureAwait(false);
        return restored ? Results.NoContent() : ApiResults.NotFoundProblem($"Workflow '{id}' was not found or not deleted.");
    }

    private static async Task<bool> HasActiveExecutionsAsync(IExecutionHistoryRepository history, Guid workflowId, CancellationToken ct)
    {
        var filter = new ExecutionFilter(States: new[] { ExecutionState.Pending, ExecutionState.Running, ExecutionState.Paused, ExecutionState.Waiting });
        var page = await history.GetExecutionsForWorkflowAsync(workflowId, filter, new Pagination(1, 1), ct).ConfigureAwait(false);
        return page.TotalCount > 0;
    }

    /// <summary>
    /// 🔒 Plan 08 — after a workflow is saved: stored variables set to "follow workflow declarations"
    /// that it now declares secret become secret (encrypted, earlier values erased; the designer asked
    /// first, via <c>POST /api/v1/variables/secret-impact</c>).
    /// </summary>
    private static async Task SecretVariablesAfterSaveAsync(HttpContext http, Workflow.Core.Models.WorkflowDefinition? definition, CancellationToken ct)
    {
        if (definition is null
            || http.RequestServices.GetService<Workflow.Api.Variables.SecretVariableService>() is not { } service)
        {
            return;
        }

        service.WorkflowsChanged();
        if (http.RequestServices.GetService<Workflow.Persistence.Abstractions.IVariableStore>() is not Workflow.Api.Variables.SecretVariableStore store)
        {
            return;
        }

        var by = http.User.Identity?.Name ?? "anonymous";
        foreach (var (scope, name) in service.FollowersTurnedSecretBy(definition))
        {
            if ((await service.ResolveAsync(scope, name, ct).ConfigureAwait(false)).BecameSecret)
            {
                await store.ConvertToSecretAsync(scope, name, $"{by} (saving workflow '{definition.Name}')", ct).ConfigureAwait(false);
            }
        }
    }
}
