// <copyright file="AuditEndpoints.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.V1;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Api.Auth;
using Workflow.Api.Contracts;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary><c>GET /api/v1/audit</c>: who changed which workflow and who cancelled which run. Read-only, Admin.</summary>
public static class AuditEndpoints
{
    /// <summary>Maps the endpoint.</summary>
    /// <param name="app">The route builder.</param>
    /// <returns>The same builder.</returns>
    public static IEndpointRouteBuilder MapAuditEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapV1Group().MapGroup("/audit").WithTags("Audit")
            .MapGet("/", ListHandler).WithName("ListAudit").RequireAuthorization(AuthConstants.AdminPolicy);
        return app;
    }

    private static async Task<IResult> ListHandler(
        HttpContext http,
        string? actor,
        string? action,
        string? targetType,
        Guid? targetId,
        string? correlationId,
        DateTimeOffset? from,
        DateTimeOffset? to,
        int? page,
        int? pageSize,
        CancellationToken ct)
    {
        if (http.RequestServices.GetService<IPersistenceProvider>() is not { } provider)
        {
            return ApiResults.ServiceUnavailableProblem("No persistence provider is configured.");
        }

        if (provider.Audit is not { } audit)
        {
            return ApiResults.BadRequestProblem("The store that holds this server's workflows keeps no audit log (SQLite and Postgres do).");
        }

        var paged = await audit.ListAsync(
            new AuditFilter(NullIfEmpty(actor), NullIfEmpty(action), NullIfEmpty(targetType), targetId, from, to, NullIfEmpty(correlationId)),
            PaginationBinding.From(page, pageSize),
            ct).ConfigureAwait(false);
        return Results.Ok(new PageDto<AuditRecord>(paged.Items, paged.TotalCount, paged.Page, paged.PageSize, paged.TotalPages));
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
