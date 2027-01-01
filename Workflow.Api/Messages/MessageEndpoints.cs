// <copyright file="MessageEndpoints.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Messages;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Workflow.Api.Auth;
using Workflow.Api.Contracts;
using Workflow.Api.Execution;
using Workflow.Api.V1;
using Workflow.Core.Models;
using Workflow.Messaging;
using Workflow.Persistence.Abstractions;

/// <summary>
/// Where other systems send messages (<c>/messages/{source}</c>), and the management of sources
/// (docs/architecture/plans/15a-approvals-and-triggers.md, T3).
/// </summary>
public static class MessageEndpoints
{
    /// <summary>The path that messages are sent to; the source's name follows.</summary>
    public const string Path = "/messages/";

    private const string NoSources = "This server's store keeps no message sources. That needs SQLite, Postgres or SQL Server for the run history.";

    /// <summary>Registers the endpoints.</summary>
    /// <param name="app">The endpoint route builder.</param>
    /// <returns>The same <paramref name="app"/> for chaining.</returns>
    public static IEndpointRouteBuilder MapMessageEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(Path + "{source}", ReceiveHandler)
            .WithName("ReceiveMessage")
            .WithTags("Messages")
            .WithSummary("Where other systems send the messages of a source. The signature is the permission")
            .Produces(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .AllowAnonymous();

        var sources = app.MapV1Group().MapGroup("/message-sources").WithTags("Messages");
        sources.MapGet("/", ListHandler).WithName("ListMessageSources").RequireAuthorization(AuthConstants.WorkflowReadPolicy);
        sources.MapPut("/{id}", SaveHandler).WithName("SaveMessageSource").RequireAuthorization(AuthConstants.AdminPolicy);
        sources.MapDelete("/{id}", DeleteHandler).WithName("DeleteMessageSource").RequireAuthorization(AuthConstants.AdminPolicy);

        // What was sent can have personal data, so this is for those who write workflows.
        sources.MapPost("/{id}/try", TryHandler).WithName("TryMessage").RequireAuthorization(AuthConstants.WorkflowWritePolicy);
        sources.MapGet("/{id}/messages", MessagesHandler).WithName("ListSourceMessages").RequireAuthorization(AuthConstants.WorkflowWritePolicy);
        sources.MapGet("/{id}/messages/{messageId:guid}", MessageHandler).WithName("GetSourceMessage").RequireAuthorization(AuthConstants.WorkflowWritePolicy);
        sources.MapPost("/{id}/messages/{messageId:guid}/retry", RetryHandler).WithName("RetrySourceMessage").RequireAuthorization(AuthConstants.WorkflowExecutePolicy);
        sources.MapDelete("/{id}/messages/{messageId:guid}", ForgetHandler).WithName("ForgetSourceMessage").RequireAuthorization(AuthConstants.WorkflowWritePolicy);
        return app;
    }

    private static async Task<IResult> ReceiveHandler(HttpContext http, string source, ILoggerFactory loggers, CancellationToken ct)
    {
        var services = http.RequestServices;
        var logger = loggers.CreateLogger(typeof(MessageEndpoints).FullName!);
        if (services.GetService<MessageRouter>() is not { } router)
        {
            return ApiResults.NotFoundProblem("There is no such source.");
        }

        MessageSource? found;
        try
        {
            found = await services.GetRequiredService<IMessageSourceStore>().GetAsync(source, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "The message source {Source} could not be read", source);
            return Later();
        }

        if (found is not { Enabled: true, Kind: WebhookSignatures.Kind })
        {
            return ApiResults.NotFoundProblem("There is no such source.");
        }

        if (await WaitAnswerService.ReadAsync(http.Request.Body, IncomingMessage.MaxBytes, ct).ConfigureAwait(false) is not { } body)
        {
            return Results.Problem(detail: $"A message can have {IncomingMessage.MaxBytes} bytes.", statusCode: StatusCodes.Status413PayloadTooLarge, title: "Too Large");
        }

        var settings = services.GetRequiredService<MessageSourceService>().SettingsOf(found);
        var problem = settings is null ? "the source's secret can't be read" : WebhookSignatures.ProblemOf(settings[WebhookSourceKind.Signature] ?? string.Empty, settings[WebhookSourceKind.Secret] ?? string.Empty, http.Request.Headers, body.ToArray());
        if (problem is not null)
        {
            // Why, is for the log only.
            logger.LogWarning("A message for {Source} was refused: {Problem}", found.Id, problem);
            return Results.Problem(detail: "The signature is missing or wrong.", statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized");
        }

        var message = new IncomingMessage(
            IncomingMessage.Read(body.Span),
            IncomingMessage.Visible(http.Request.Headers.Select(h => KeyValuePair.Create(h.Key, h.Value.ToString()))),
            http.Request.Query.ToDictionary(q => q.Key, q => q.Value.ToString(), StringComparer.Ordinal),
            DateTimeOffset.UtcNow);
        var result = await router.HandleAsync(found, message, ct).ConfigureAwait(false);
        return result.Verdict == MessageVerdict.Later
            ? Later()
            : Results.Json(
                new { status = result.Outcome },
                statusCode: result.Outcome is MessageOutcomes.Started or MessageOutcomes.Answered or MessageOutcomes.SetAside ? StatusCodes.Status202Accepted : StatusCodes.Status200OK);
    }

    private static IResult Later() => ApiResults.ServiceUnavailableProblem("The message could not be taken now. Send it again later.");

    private static async Task<IResult> ListHandler(HttpContext http, CancellationToken ct)
    {
        if (http.RequestServices.GetService<MessageSourceService>() is not { } service)
        {
            return ApiResults.BadRequestProblem(NoSources);
        }

        var store = http.RequestServices.GetRequiredService<IMessageSourceStore>();
        var aside = await store.CountSetAsideAsync(ct).ConfigureAwait(false);
        var result = new List<MessageSourceDto>();
        foreach (var source in await store.ListAsync(ct).ConfigureAwait(false))
        {
            result.Add(await ToDtoAsync(http, service, source, aside.GetValueOrDefault(source.Id), ct).ConfigureAwait(false));
        }

        return Results.Ok(result);
    }

    private static async Task<MessageSourceDto> ToDtoAsync(HttpContext http, MessageSourceService service, MessageSource source, int aside, CancellationToken ct)
    {
        var settings = service.SettingsOf(source);
        var use = await service.UseOfAsync(source.Id, ct).ConfigureAwait(false);
        return new MessageSourceDto(
            source.Id,
            source.Kind,
            source.Enabled,
            source.Workflows,
            source.FromSettings,
            source.Kind == WebhookSignatures.Kind ? http.RequestServices.GetRequiredService<SignalOptions>().PublicUrl.TrimEnd('/') + Path + source.Id : null,
            use.Workflows.Select(w => new MessageSourceWorkflowDto(w.Id, w.Name)).ToList(),
            use.Types,
            aside)
        {
            Unreadable = settings is null,
            Receiver = ReceiverOf(http.RequestServices.GetService<MessageReceiverHost>()?.States.GetValueOrDefault(source.Id)),
            Settings = http.RequestServices.GetRequiredService<MessageKinds>().Source(source.Kind) is { } kind ? MessageKinds.Visible(MessageKinds.FieldsOf(kind), settings) : new(),
        };
    }

    private static ReceiverStateDto? ReceiverOf(ReceiverState? state)
        => state is null ? null : new ReceiverStateDto(state.State, state.Since, state.Problem, state.LastMessageAt);

    private static async Task<IResult> SaveHandler(HttpContext http, string id, MessageSourceRules rules, bool? confirm, CancellationToken ct)
    {
        if (http.RequestServices.GetService<MessageSourceService>() is not { } service)
        {
            return ApiResults.BadRequestProblem(NoSources);
        }

        var (change, affected, problems) = await service.SaveAsync(id, rules, http.ResolveChange(), confirm == true, ct).ConfigureAwait(false);
        if (problems.Count > 0)
        {
            return ApiResults.BadRequestProblem(string.Join(" ", problems));
        }

        if (change != SourceChange.Done)
        {
            return Refuse(change, id, affected, "Some of their messages would no longer be taken.");
        }

        http.RequestServices.GetService<MessageReceiverHost>()?.LookNow();
        var saved = (await http.RequestServices.GetRequiredService<IMessageSourceStore>().GetAsync(id, ct).ConfigureAwait(false))!;
        return Results.Ok(await ToDtoAsync(http, service, saved, 0, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> DeleteHandler(HttpContext http, string id, bool? confirm, CancellationToken ct)
    {
        if (http.RequestServices.GetService<MessageSourceService>() is not { } service)
        {
            return ApiResults.BadRequestProblem(NoSources);
        }

        var (change, affected) = await service.DeleteAsync(id, http.ResolveChange(), confirm == true, ct).ConfigureAwait(false);
        http.RequestServices.GetService<MessageReceiverHost>()?.LookNow();
        return change == SourceChange.Done ? Results.NoContent() : Refuse(change, id, affected, "No message would start or answer them any more.");
    }

    private static IResult Refuse(SourceChange change, string id, SourceUse? use, string consequence) => change switch
    {
        SourceChange.NotFound => ApiResults.NotFoundProblem($"There is no message source '{id}'."),
        SourceChange.Locked => ApiResults.ConflictProblem($"The message source '{id}' is in the server's settings ({MessageSourceOptions.SectionName}:Sources) and can only be changed there."),
        _ => Results.Problem(
            detail: $"Used by {string.Join(", ", use!.Workflows.Select(w => $"the workflow '{w.Name}'").Concat(use.Types.Select(t => $"the type '{t}'")))}. {consequence} Repeat the request with ?confirm=true to go on.",
            statusCode: StatusCodes.Status409Conflict,
            title: "Confirmation needed",
            extensions: new Dictionary<string, object?> { ["needsConfirmation"] = true, ["usedBy"] = use.Workflows.Select(w => w.Name).Concat(use.Types).ToList() }),
    };

    private static async Task<IResult> TryHandler(HttpContext http, string id, TryMessageRequest request, CancellationToken ct)
    {
        if (await FindAsync(http, id, ct).ConfigureAwait(false) is not { } source)
        {
            return ApiResults.NotFoundProblem($"There is no message source '{id}'.");
        }

        var message = new IncomingMessage(
            request.Body.ValueKind == System.Text.Json.JsonValueKind.Undefined ? IncomingMessage.Read(default) : request.Body,
            (request.Headers ?? new()).GroupBy(h => h.Key.ToLowerInvariant(), h => h.Value, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal),
            request.Query ?? new(),
            DateTimeOffset.UtcNow) { Id = request.Id };
        var plan = await http.RequestServices.GetRequiredService<MessageRouter>().PlanAsync(source, message, ct).ConfigureAwait(false);
        return Results.Ok(new TryMessageResponse(
            plan.MessageId,
            plan.Problem,
            plan.Checks.Select(c => new TriedRuleDto(
                c.Kind, c.Target, c.Name, c.Fits, c.Problem, c.Reference, c.Wait?.ExecutionId, c.Payload is { } payload ? ApprovalAnswer.Read(payload) : null)).ToList()));
    }

    private static async Task<IResult> MessagesHandler(HttpContext http, string id, bool? setAside, int? page, int? pageSize, CancellationToken ct)
    {
        if (await FindAsync(http, id, ct).ConfigureAwait(false) is not { } source)
        {
            return ApiResults.NotFoundProblem($"There is no message source '{id}'.");
        }

        var service = http.RequestServices.GetRequiredService<MessageSourceService>();
        var found = await http.RequestServices.GetRequiredService<IMessageSourceStore>()
            .ListMessagesAsync(source.Id, setAside == true, PaginationBinding.From(page, pageSize), ct).ConfigureAwait(false);
        return Results.Ok(new PageDto<SourceMessageDto>(
            found.Items.Select(m => ToDto(m, service, whole: false)).ToList(),
            found.TotalCount,
            found.Page,
            found.PageSize,
            found.TotalPages));
    }

    private static async Task<IResult> MessageHandler(HttpContext http, string id, Guid messageId, CancellationToken ct)
        => http.RequestServices.GetService<IMessageSourceStore>() is { } store && await store.GetMessageAsync(id, messageId, ct).ConfigureAwait(false) is { } found
            ? Results.Ok(ToDto(found, http.RequestServices.GetRequiredService<MessageSourceService>(), whole: true))
            : ApiResults.NotFoundProblem("This message isn't kept any more.");

    // A list of very large ones would be too much at once.
    private static SourceMessageDto ToDto(SourceMessage kept, MessageSourceService service, bool whole)
    {
        var message = service.Open(kept.Message);
        var body = !whole && message?.Size > IncomingMessage.MaxBytes ? null : message?.Body;
        return new SourceMessageDto(kept.Id, kept.MessageId, kept.ReceivedAt, kept.Outcome, kept.Detail, body, message?.Headers, message?.Query);
    }

    // For a message that was set aside, after somebody has put right what was wrong.
    private static async Task<IResult> RetryHandler(HttpContext http, string id, Guid messageId, CancellationToken ct)
    {
        if (await FindAsync(http, id, ct).ConfigureAwait(false) is not { } source
            || await http.RequestServices.GetRequiredService<IMessageSourceStore>().GetMessageAsync(id, messageId, ct).ConfigureAwait(false) is not { } stored)
        {
            return ApiResults.NotFoundProblem("This message isn't kept any more.");
        }

        if (stored.Outcome != MessageOutcomes.SetAside)
        {
            return ApiResults.ConflictProblem("This message wasn't set aside, so there is nothing to try again.");
        }

        if (http.RequestServices.GetRequiredService<MessageSourceService>().Open(stored.Message) is not { } message)
        {
            return ApiResults.ConflictProblem("This message can't be read any more. Were the server's Data Protection keys replaced?");
        }

        var result = await http.RequestServices.GetRequiredService<MessageRouter>().HandleAsync(source, message, ct).ConfigureAwait(false);
        if (result.Verdict == MessageVerdict.Later)
        {
            return Later();
        }

        // With a sender's id, the new record has replaced this one already.
        await http.RequestServices.GetRequiredService<IMessageSourceStore>().DeleteMessageAsync(id, messageId, ct).ConfigureAwait(false);
        return Results.Ok(new { outcome = result.Outcome, detail = result.Detail });
    }

    private static async Task<IResult> ForgetHandler(HttpContext http, string id, Guid messageId, CancellationToken ct)
        => http.RequestServices.GetService<IMessageSourceStore>() is { } store && await store.DeleteMessageAsync(id, messageId, ct).ConfigureAwait(false)
            ? Results.NoContent()
            : ApiResults.NotFoundProblem("This message isn't kept any more.");

    private static async Task<MessageSource?> FindAsync(HttpContext http, string id, CancellationToken ct)
        => http.RequestServices.GetService<IMessageSourceStore>() is { } store ? await store.GetAsync(id, ct).ConfigureAwait(false) : null;
}
