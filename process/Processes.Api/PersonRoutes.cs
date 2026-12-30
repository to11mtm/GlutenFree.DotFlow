// <copyright file="PersonRoutes.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Processes.Store;

/// <summary>What people can do: see what waits for them, decide, comment, and hand over.</summary>
internal static class PersonRoutes
{
    public static void MapPersonRoutes(this IEndpointRouteBuilder app)
    {
        var me = app.MapGroup("/api/v1/me").RequireAuthorization(Access.Person).WithTags("Me");
        me.MapGet("/inbox", (string? after, int? limit, ClaimsPrincipal user, TaskDesk desk, CancellationToken ct) => ListAsync(() => desk.Tasks(user).InboxAsync(user.Actor(), limit ?? 50, after, ct)));
        me.MapGet("/inbox/count", async (ClaimsPrincipal user, TaskDesk desk, CancellationToken ct) => Results.Ok(new { count = await desk.Tasks(user).InboxCountAsync(user.Actor(), ct) }));
        me.MapGet("/asked", (string? after, int? limit, ClaimsPrincipal user, TaskDesk desk, CancellationToken ct) => ListAsync(() => desk.Tasks(user).AskedByAsync(user.Actor().Person, limit ?? 50, after, ct)));
        me.MapGet("/answered", (string? after, int? limit, ClaimsPrincipal user, TaskDesk desk, CancellationToken ct) => ListAsync(() => desk.Tasks(user).AnsweredByAsync(user.Actor().Person, limit ?? 50, after, ct)));
        me.MapGet("/tasks/{id:guid}", async (Guid id, ClaimsPrincipal user, TaskDesk desk, CancellationToken ct)
            => await desk.FindAsync(user, id, ct) is { } task ? Results.Ok(await desk.ShowAsync(user, task, ct)) : Problems.NotFound());
        me.MapPost("/tasks/{id:guid}/answer", async (Guid id, AnswerRequest request, ClaimsPrincipal user, TaskDesk desk, CancellationToken ct) => Say(await desk.AnswerAsync(user, id, request, ct)));
        me.MapPost("/tasks/{id:guid}/comments", async (Guid id, TextRequest request, ClaimsPrincipal user, TaskDesk desk, CancellationToken ct) => Say(await desk.CommentAsync(user, id, request.Text, ct)));
        me.MapPost("/tasks/{id:guid}/hand-over", async (Guid id, HandOverRequest request, ClaimsPrincipal user, TaskDesk desk, CancellationToken ct) => Say(await desk.HandOverAsync(user, id, request.To, ct)));
        me.MapPost("/tasks/{id:guid}/refresh", async (Guid id, ClaimsPrincipal user, TaskDesk desk, CancellationToken ct) => Say(await desk.RefreshAsync(user, id, ct)));
    }

    /// <summary>Lists tasks, or says that the place to go on from is wrong.</summary>
    /// <param name="list">The list.</param>
    /// <returns>The answer.</returns>
    public static async Task<IResult> ListAsync(Func<Task<TaskPage>> list)
    {
        try
        {
            return Results.Ok(TaskList.Of(await list()));
        }
        catch (ArgumentException e) when (e.ParamName == "after")
        {
            return Problems.Unusable("invalid", "after has to be the \"next\" of an earlier answer.");
        }
    }

    private static IResult Say(Done done) => done switch
    {
        { Refused: { } refused } => Problems.Of(refused),
        { Task: { } task } => Results.Ok(task),
        _ => Problems.NotFound(),
    };
}
