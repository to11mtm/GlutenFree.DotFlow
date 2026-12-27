// <copyright file="SignalEndpoints.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.V1;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Workflow.Api.Execution;
using Workflow.Api.Webhooks;
using Workflow.Engine.Cluster;
using Workflow.Engine.Messages;
using Workflow.Persistence.Abstractions;

/// <summary>Where other systems answer a waiting run (docs/architecture/plans/14-durable-wait.md, W6).</summary>
/// <remarks>
/// Only POST answers. Mail programs and chat tools open links to preview them, and that must not approve anything. The address is
/// never logged here, because it is a secret.
/// </remarks>
public static class SignalEndpoints
{
    /// <summary>The largest answer, in bytes.</summary>
    public const int MaxAnswerBytes = 1024 * 1024;

    // An answer is stored inside other JSON, which has a limit of 64 levels.
    private const int MaxDepth = 32;

    private static readonly byte[] NoAnswer = "null"u8.ToArray();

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
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status410Gone)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .AllowAnonymous();
        return app;
    }

    /// <summary>Says why an answer can't be used by a run.</summary>
    /// <param name="answer">The answer.</param>
    /// <returns>The reason; <c>null</c> when it is fine.</returns>
    internal static string? ProblemOf(JsonElement answer)
    {
        switch (answer.ValueKind)
        {
            case JsonValueKind.String:
                return ProblemOf(answer.GetString()!);

            case JsonValueKind.Number:
                return answer.TryGetDouble(out var number) && double.IsFinite(number) ? null : "a number is too large";

            case JsonValueKind.Array:
                foreach (var item in answer.EnumerateArray())
                {
                    if (ProblemOf(item) is { } problem)
                    {
                        return problem;
                    }
                }

                return null;

            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in answer.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                    {
                        return "an object has the same name twice";
                    }

                    if ((ProblemOf(property.Name) ?? ProblemOf(property.Value)) is { } problem)
                    {
                        return problem;
                    }
                }

                return null;

            default:
                return null;
        }
    }

    // Postgres can't keep it.
    private static string? ProblemOf(string text) => text.Contains('\0') ? "a text contains the character U+0000" : null;

    private static async Task<IResult> AnswerHandler(HttpContext http, string token, CancellationToken ct)
    {
        var services = http.RequestServices;
        if (services.GetService<SignalAddresses>() is not { } addresses
            || services.GetService<IPersistenceProvider>()?.RunWaits is not { } waits
            || addresses.Read(token) is not { } wait)
        {
            return ApiResults.NotFoundProblem("There is no wait at this address.");
        }

        if (await ReadAsync(http.Request.Body, ct).ConfigureAwait(false) is not { } body)
        {
            return Results.Problem(detail: $"An answer can have {MaxAnswerBytes} bytes.", statusCode: StatusCodes.Status413PayloadTooLarge, title: "Too Large");
        }

        try
        {
            using var json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = MaxDepth });
            if (ProblemOf(json.RootElement) is { } problem)
            {
                return ApiResults.BadRequestProblem($"The answer can't be used: {problem}.");
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return ApiResults.BadRequestProblem($"The answer must be JSON in UTF-8, with at most {MaxDepth} levels.");
        }

        SignalResult result;
        try
        {
            var stored = services.GetRequiredService<IExecutionCheckpointProtector>().Protect(body.ToArray());
            result = await waits.SignalAsync(wait.ExecutionId, wait.NodeId, stored, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SignalEndpoints).FullName!)
                .LogError(ex, "The answer to node {NodeId} of run {ExecutionId} could not be stored", wait.NodeId, wait.ExecutionId);
            return ApiResults.ServiceUnavailableProblem("The answer could not be stored. Send it again later.");
        }

        switch (result)
        {
            case SignalResult.Stored or SignalResult.StoredForParked:
                // Only to be quick: whoever has the run, or the next scan, finds the answer in the store.
                services.GetRequiredService<WorkflowSupervisorActorRef>().ActorRef.Tell(new WaitAnswered(wait.ExecutionId, wait.NodeId), ActorRefs.NoSender);
                return Results.Json(new { status = "accepted" }, statusCode: StatusCodes.Status202Accepted);

            case SignalResult.AlreadyAnswered:
                return Results.Ok(new { status = "alreadyAnswered" });

            default:
                return Results.Problem(
                    detail: result == SignalResult.TimedOut ? "The deadline has passed." : "The run is over.",
                    statusCode: StatusCodes.Status410Gone,
                    title: "Gone");
        }
    }

    // Null: too long. An empty body is an answer without content, and a byte order mark isn't part of JSON.
    private static async Task<ReadOnlyMemory<byte>?> ReadAsync(Stream body, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxAnswerBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        ReadOnlyMemory<byte> bytes = buffer.ToArray();
        if (bytes.Span.StartsWith("\uFEFF"u8))
        {
            bytes = bytes[3..];
        }

        return bytes.Span.Trim(" \t\r\n"u8).Length == 0 ? NoAnswer : bytes;
    }
}
