// <copyright file="WaitEndpoints.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.V1;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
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
using Workflow.Persistence.Abstractions;

/// <summary>
/// The waits of all runs, for user interfaces of others and our own, and the types that say who may answer
/// (docs/architecture/plans/15-answer-triggers.md, T1).
/// </summary>
public static class WaitEndpoints
{
    private const string NoWaits = "This server's store keeps no waits. That needs SQLite, Postgres or SQL Server for the run history.";
    private const string AnswerField = "answer";
    private const string OnBehalfOfField = "onBehalfOf";
    private const string TypeField = "type";
    private const string ReferenceField = "reference";

    // For the names around the answer and the person.
    private const int MaxRequestBytes = WaitAnswerService.MaxAnswerBytes + (8 * 1024);

    /// <summary>Registers the endpoints under <c>/api/v1/waits</c> and <c>/api/v1/wait-types</c>.</summary>
    /// <param name="app">The endpoint route builder.</param>
    /// <returns>The same <paramref name="app"/> for chaining.</returns>
    public static IEndpointRouteBuilder MapWaitEndpoints(this IEndpointRouteBuilder app)
    {
        var waits = app.MapV1Group().MapGroup("/waits").WithTags("Waits");
        waits.MapGet("/", ListHandler)
            .WithName("ListWaits")
            .WithSummary("Open waits of all runs. Callers who can't read runs see those they may answer")
            .RequireAuthorization(AuthConstants.WaitAnswerPolicy);
        waits.MapPost("/{executionId:guid}/{nodeId}/answer", AnswerHandler)
            .WithName("AnswerWaitSignedIn")
            .WithSummary("Answer a wait, if its type allows the caller to")
            .Accepts<JsonElement>("application/json")
            .Produces(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status410Gone)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .RequireAuthorization(AuthConstants.WaitAnswerPolicy);

        waits.MapPost("/answer", AnswerByReferenceHandler)
            .WithName("AnswerApprovalByReference")
            .WithSummary("Answer an approval by its type and reference, if the type allows the caller to")
            .Accepts<JsonElement>("application/json")
            .Produces(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status410Gone)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .RequireAuthorization(AuthConstants.WaitAnswerPolicy);

        var types = app.MapV1Group().MapGroup("/wait-types").WithTags("Waits");
        types.MapGet("/", ListTypesHandler).WithName("ListWaitTypes").RequireAuthorization(AuthConstants.WorkflowReadPolicy);
        types.MapPut("/{id}", SaveTypeHandler).WithName("SaveWaitType").RequireAuthorization(AuthConstants.AdminPolicy);
        types.MapDelete("/{id}", DeleteTypeHandler).WithName("DeleteWaitType").RequireAuthorization(AuthConstants.AdminPolicy);
        return app;
    }

    /// <summary>Adds to waits whether the caller may answer them.</summary>
    /// <param name="http">The caller's request.</param>
    /// <param name="waits">The waits.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The waits as the API shows them.</returns>
    internal static async Task<IReadOnlyList<WaitDto>> DescribeAsync(HttpContext http, IReadOnlyList<OpenWait> waits, CancellationToken ct)
    {
        var types = new Dictionary<string, WaitType>(StringComparer.Ordinal);
        if (waits.Any(w => w.Type is not null) && http.RequestServices.GetService<IPersistenceProvider>()?.WaitTypes is { } store)
        {
            types = (await store.ListAsync(ct).ConfigureAwait(false)).ToDictionary(t => t.Id, StringComparer.Ordinal);
        }

        var by = http.ResolveAnswerer();
        var approvals = http.RequestServices.GetService<Approvals>();
        return waits.Select(w =>
        {
            var asked = approvals?.Read(w.Question);
            var refusal = WaitRule.Check(w.Type, w.Type is null ? null : types.GetValueOrDefault(w.Type), by);
            return new WaitDto(
                w.ExecutionId,
                w.WorkflowId,
                w.NodeId,
                w.Type,
                w.Since,
                w.Deadline,
                w.CorrelationId,
                refusal is null,
                refusal is { } why ? WaitAnswerService.Explain(why, w.Type, by.Way) : null,
                asked?.Question,
                asked?.Values,
                w.Question is not null,
                w.Reference);
        }).ToList();
    }

    private static async Task<IResult> ListHandler(
        HttpContext http,
        IAuthorizationService authorization,
        Guid? workflowId,
        string? type,
        string? correlationId,
        string? reference,
        int? page,
        int? pageSize,
        CancellationToken ct)
    {
        if (http.RequestServices.GetService<IPersistenceProvider>()?.RunWaits is not { } store)
        {
            return ApiResults.BadRequestProblem(NoWaits);
        }

        var readsRuns = (await authorization.AuthorizeAsync(http.User, AuthConstants.WorkflowReadPolicy).ConfigureAwait(false)).Succeeded;
        var paged = await store.ListAsync(
            new WaitFilter(
                WorkflowId: workflowId,
                Type: string.IsNullOrEmpty(type) ? null : type,
                CorrelationId: string.IsNullOrEmpty(correlationId) ? null : correlationId,
                AnswerableBy: readsRuns ? null : http.ResolveAnswerer(),
                Reference: string.IsNullOrEmpty(reference) ? null : reference),
            PaginationBinding.From(page, pageSize),
            ct).ConfigureAwait(false);
        return Results.Ok(new PageDto<WaitDto>(
            await DescribeAsync(http, paged.Items, ct).ConfigureAwait(false), paged.TotalCount, paged.Page, paged.PageSize, paged.TotalPages));
    }

    private static Task<IResult> AnswerHandler(HttpContext http, IAuthorizationService authorization, Guid executionId, string nodeId, CancellationToken ct)
        => AnswerAsync(http, authorization, new ApprovalHolder(executionId, nodeId), ct);

    private static Task<IResult> AnswerByReferenceHandler(HttpContext http, IAuthorizationService authorization, CancellationToken ct)
        => AnswerAsync(http, authorization, null, ct);

    // Without a wait the body says by type and reference which one.
    private static async Task<IResult> AnswerAsync(HttpContext http, IAuthorizationService authorization, ApprovalHolder? wait, CancellationToken ct)
    {
        if (http.RequestServices.GetService<WaitAnswerService>() is not { } answers)
        {
            return ApiResults.BadRequestProblem(NoWaits);
        }

        if (await WaitAnswerService.ReadAsync(http.Request.Body, MaxRequestBytes, ct).ConfigureAwait(false) is not { } body)
        {
            return SignalEndpoints.ToResponse(WaitAnswerService.TooLarge());
        }

        if (Read(body, wait is null, out var answer, out var onBehalfOf, out var type, out var reference) is { } problem)
        {
            return ApiResults.BadRequestProblem(problem);
        }

        if (onBehalfOf is not null)
        {
            if (ExecutionEndpoints.ReferenceProblem(OnBehalfOfField, onBehalfOf) is { } wrong)
            {
                return ApiResults.BadRequestProblem(wrong);
            }

            if (!(await authorization.AuthorizeAsync(http.User, AuthConstants.DelegatePolicy).ConfigureAwait(false)).Succeeded)
            {
                return ApiResults.ForbiddenProblem($"Only a caller with the role {AuthConstants.DelegateRole} can answer on behalf of somebody.");
            }
        }

        wait ??= await answers.FindAsync(type!, reference!, ct).ConfigureAwait(false);
        if (wait is null)
        {
            return ApiResults.NotFoundProblem("No approval of this type has this reference.");
        }

        return SignalEndpoints.ToResponse(
            await answers.AnswerAsync(wait.ExecutionId, wait.NodeId, answer, http.ResolveAnswerer(onBehalfOf), ct).ConfigureAwait(false));
    }

    // The problem, or null. The answer is passed on as it was written, so that every way in checks the same.
    private static string? Read(
        ReadOnlyMemory<byte> body, bool byReference, out ReadOnlyMemory<byte> answer, out string? onBehalfOf, out string? type, out string? reference)
    {
        var shape = byReference
            ? "The body must be a JSON object with the fields 'type', 'reference' and 'answer', and optionally 'onBehalfOf'."
            : "The body must be a JSON object with the field 'answer', and optionally 'onBehalfOf'.";
        answer = default;
        onBehalfOf = type = reference = null;
        try
        {
            using var json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = WaitAnswerService.MaxDepth + 1 });
            if (json.RootElement.ValueKind != JsonValueKind.Object)
            {
                return shape;
            }

            var found = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in json.RootElement.EnumerateObject())
            {
                // Nothing is ignored: an answer that was sent without the field around it would otherwise count as an empty one.
                if (!found.Add(property.Name))
                {
                    return $"The field '{property.Name}' is there twice.";
                }

                switch (property.Name)
                {
                    case AnswerField:
                        answer = Encoding.UTF8.GetBytes(property.Value.GetRawText());
                        break;
                    case OnBehalfOfField when property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null:
                        onBehalfOf = property.Value.GetString();
                        break;
                    case TypeField when byReference && property.Value.ValueKind == JsonValueKind.String:
                        type = property.Value.GetString();
                        break;
                    case ReferenceField when byReference && property.Value.ValueKind == JsonValueKind.String:
                        reference = property.Value.GetString();
                        break;
                    default:
                        return shape;
                }
            }

            return found.Contains(AnswerField) && (!byReference || (!string.IsNullOrEmpty(type) && !string.IsNullOrEmpty(reference))) ? null : shape;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return $"{shape} It must be JSON in UTF-8, and the answer can have {WaitAnswerService.MaxDepth} levels.";
        }
    }

    private static async Task<IResult> ListTypesHandler(HttpContext http, CancellationToken ct)
        => http.RequestServices.GetService<WaitTypeService>() is { } service
            ? Results.Ok((await service.ListAsync(ct).ConfigureAwait(false)).Select(t => WaitTypeDto.From(t.Type, t.OpenWaits)).ToList())
            : ApiResults.BadRequestProblem(NoWaits);

    private static async Task<IResult> SaveTypeHandler(HttpContext http, string id, WaitTypeRules rules, bool? confirm, CancellationToken ct)
    {
        if (http.RequestServices.GetService<WaitTypeService>() is not { } service)
        {
            return ApiResults.BadRequestProblem(NoWaits);
        }

        if (WaitTypeRules.ProblemsOf(id, rules) is { Count: > 0 } problems)
        {
            return ApiResults.BadRequestProblem(string.Join(" ", problems));
        }

        var type = rules.ToType(id, fromSettings: false);
        var (change, affected) = await service.SaveAsync(type, http.ResolveChange(), confirm == true, ct).ConfigureAwait(false);
        return change == WaitTypeChange.Done
            ? Results.Ok(WaitTypeDto.From(type, affected))
            : Refuse(change, id, affected, "Whoever the type names now may answer them, and nobody else.");
    }

    private static async Task<IResult> DeleteTypeHandler(HttpContext http, string id, bool? confirm, CancellationToken ct)
    {
        if (http.RequestServices.GetService<WaitTypeService>() is not { } service)
        {
            return ApiResults.BadRequestProblem(NoWaits);
        }

        var (change, affected) = await service.DeleteAsync(id, http.ResolveChange(), confirm == true, ct).ConfigureAwait(false);
        return change == WaitTypeChange.Done
            ? Results.NoContent()
            : Refuse(change, id, affected, "Nobody could answer them any more; they would wait until their deadline.");
    }

    private static IResult Refuse(WaitTypeChange change, string id, int affected, string consequence) => change switch
    {
        WaitTypeChange.NotFound => ApiResults.NotFoundProblem($"There is no wait type '{id}'."),
        WaitTypeChange.Locked => ApiResults.ConflictProblem($"The wait type '{id}' is in the server's settings ({WaitTypeOptions.SectionName}:Types) and can only be changed there."),
        _ => Results.Problem(
            detail: $"{affected} open wait{(affected == 1 ? " uses" : "s use")} the type '{id}'. {consequence} Repeat the request with ?confirm=true to go on.",
            statusCode: StatusCodes.Status409Conflict,
            title: "Confirmation needed",
            extensions: new Dictionary<string, object?> { ["needsConfirmation"] = true, ["openWaits"] = affected }),
    };
}
