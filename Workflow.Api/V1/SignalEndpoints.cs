// <copyright file="SignalEndpoints.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.V1;

using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Workflow.Api.Execution;
using Workflow.Persistence.Abstractions;

/// <summary>Where other systems answer a waiting run (docs/architecture/plans/14-durable-wait.md, W6).</summary>
/// <remarks>
/// Only POST answers. Mail programs and chat tools open links to preview them, and that must not approve anything. The address is
/// never logged here, because it is a secret.
/// </remarks>
public static class SignalEndpoints
{
    /// <summary>Registers <c>POST /api/v1/signals/{token}</c>.</summary>
    /// <param name="app">The endpoint route builder.</param>
    /// <returns>The same <paramref name="app"/> for chaining.</returns>
    public static IEndpointRouteBuilder MapSignalEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapV1Group()
            .MapPost("/signals/{token}", AnswerHandler)
            .WithName("AnswerWait")
            .WithTags("Signals")
            .WithSummary("Answer a waiting run. The address is the permission")
            .Accepts<JsonElement>("application/json")
            .Produces(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status410Gone)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .AllowAnonymous();
        return app;
    }

    /// <summary>Turns the result of an answer into a response.</summary>
    /// <param name="result">The result.</param>
    /// <returns>The response.</returns>
    internal static IResult ToResponse(AnswerResult result) => result.Status switch
    {
        AnswerStatus.Stored => Results.Json(new { status = "accepted" }, statusCode: StatusCodes.Status202Accepted),
        AnswerStatus.AlreadyAnswered => Results.Ok(new { status = "alreadyAnswered" }),
        AnswerStatus.NoWait => ApiResults.NotFoundProblem(result.Reason!),
        AnswerStatus.NotAllowed => ApiResults.ForbiddenProblem(result.Reason!),
        AnswerStatus.Unusable => ApiResults.BadRequestProblem(result.Reason!),
        AnswerStatus.TooLarge => Results.Problem(detail: result.Reason, statusCode: StatusCodes.Status413PayloadTooLarge, title: "Too Large"),
        AnswerStatus.StoreDown => ApiResults.ServiceUnavailableProblem(result.Reason!),
        _ => Results.Problem(detail: result.Reason, statusCode: StatusCodes.Status410Gone, title: "Gone"),
    };

    private static async Task<IResult> AnswerHandler(HttpContext http, string token, CancellationToken ct)
    {
        var services = http.RequestServices;
        if (services.GetService<SignalAddresses>() is not { } addresses
            || services.GetService<WaitAnswerService>() is not { } answers
            || addresses.Read(token) is not { } wait)
        {
            return ApiResults.NotFoundProblem("There is no wait at this address.");
        }

        return await WaitAnswerService.ReadAsync(http.Request.Body, WaitAnswerService.MaxAnswerBytes, ct).ConfigureAwait(false) is { } body
            ? ToResponse(await answers.AnswerAsync(wait.ExecutionId, wait.NodeId, body, Answerer.ByAddress, ct).ConfigureAwait(false))
            : ToResponse(WaitAnswerService.TooLarge());
    }
}
