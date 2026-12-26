// <copyright file="CompletionNoticeEndpoints.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.V1;

using System;
using System.Linq;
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

/// <summary><c>/api/v1/completion-notices</c>: which receivers still have to be told that a run ended. Admin.</summary>
public static class CompletionNoticeEndpoints
{
    /// <summary>Maps the endpoints.</summary>
    /// <param name="app">The route builder.</param>
    /// <returns>The same builder.</returns>
    public static IEndpointRouteBuilder MapCompletionNoticeEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapV1Group().MapGroup("/completion-notices").WithTags("Completion notices").RequireAuthorization(AuthConstants.AdminPolicy);
        group.MapGet("/", ListHandler).WithName("ListCompletionNotices");
        group.MapPost("/{id:guid}/retry", RetryHandler).WithName("RetryCompletionNotice");
        return app;
    }

    private static async Task<IResult> ListHandler(HttpContext http, string? state, string? endpoint, int? page, int? pageSize, CancellationToken ct)
    {
        if (http.RequestServices.GetService<IPersistenceProvider>()?.CompletionNotices is not { } notices)
        {
            return NotKept();
        }

        CompletionNoticeState? wanted = null;
        if (!string.IsNullOrEmpty(state))
        {
            if (!Enum.GetNames<CompletionNoticeState>().Contains(state, StringComparer.OrdinalIgnoreCase))
            {
                return ApiResults.BadRequestProblem($"state must be one of {string.Join(", ", Enum.GetNames<CompletionNoticeState>())}.");
            }

            wanted = Enum.Parse<CompletionNoticeState>(state, ignoreCase: true);
        }

        var paged = await notices.ListAsync(wanted, string.IsNullOrEmpty(endpoint) ? null : endpoint, PaginationBinding.From(page, pageSize), ct).ConfigureAwait(false);
        return Results.Ok(new PageDto<CompletionNoticeDto>(paged.Items.Select(CompletionNoticeDto.From).ToList(), paged.TotalCount, paged.Page, paged.PageSize, paged.TotalPages));
    }

    private static async Task<IResult> RetryHandler(HttpContext http, Guid id, CancellationToken ct)
    {
        if (http.RequestServices.GetService<IPersistenceProvider>()?.CompletionNotices is not { } notices)
        {
            return NotKept();
        }

        return await notices.RetryAsync(id, DateTimeOffset.UtcNow, ct).ConfigureAwait(false) switch
        {
            true => Results.Accepted(),
            false => ApiResults.ConflictProblem($"Notice '{id}' was delivered."),
            null => ApiResults.NotFoundProblem($"Notice '{id}' was not found."),
        };
    }

    private static IResult NotKept()
        => ApiResults.BadRequestProblem("This server's run history keeps no completion notices (SQLite and Postgres do).");
}
