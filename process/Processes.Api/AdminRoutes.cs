// <copyright file="AdminRoutes.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Linq;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Processes.Store;

/// <summary>What needs somebody's help: tasks that nobody can decide, and what couldn't be sent.</summary>
internal static class AdminRoutes
{
    public static void MapAdminRoutes(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/v1/admin").RequireAuthorization(Access.Administrator).WithTags("Administration");
        admin.MapGet("/stuck", (string? after, int? limit, ClaimsPrincipal user, TaskDesk desk, CancellationToken ct) => PersonRoutes.ListAsync(() => desk.Tasks(user).StuckAsync(limit ?? 50, after, ct)));
        admin.MapGet("/undelivered", async (ClaimsPrincipal user, PendingWork work, CancellationToken ct) => Results.Ok(new
        {
            messages = (await work.GivenUpAsync(user.FindFirstValue(Access.TenantClaim)!, 200, ct)).Select(m => new { id = m.Message.Id, task = m.Message.Task, error = m.Error, since = m.Message.CreatedAt, tries = m.Message.Attempt }),
        }));
        admin.MapPost("/undelivered/{id:guid}/again", async (Guid id, ClaimsPrincipal user, PendingWork work, TimeProvider time, CancellationToken ct)
            => await work.AgainAsync(user.FindFirstValue(Access.TenantClaim)!, id, time.GetUtcNow(), ct) ? Results.NoContent() : Problems.NotFound("There is no such message, or it isn't given up."));
    }
}
