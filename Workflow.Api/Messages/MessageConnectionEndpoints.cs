// <copyright file="MessageConnectionEndpoints.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Messages;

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
using Workflow.Api.V1;
using Workflow.Messaging;
using Workflow.Persistence.Abstractions;

/// <summary>The management of connections to message brokers (docs/architecture/plans/15a-approvals-and-triggers.md, T4).</summary>
public static class MessageConnectionEndpoints
{
    private const string NoConnections = "This server's store keeps no message connections. That needs SQLite, Postgres or SQL Server for the run history.";

    private static readonly TimeSpan TestLimit = TimeSpan.FromSeconds(15);

    /// <summary>Registers the endpoints.</summary>
    /// <param name="app">The endpoint route builder.</param>
    /// <returns>The same <paramref name="app"/> for chaining.</returns>
    public static IEndpointRouteBuilder MapMessageConnectionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapV1Group().WithTags("Messages");
        group.MapGet("/message-kinds", KindsHandler).WithName("ListMessageKinds").RequireAuthorization(AuthConstants.WorkflowReadPolicy);

        // Names only, for those who write workflows. Where they lead is for administrators.
        group.MapGet("/message-connections", ListHandler).WithName("ListMessageConnections").RequireAuthorization(AuthConstants.WorkflowReadPolicy);
        group.MapPut("/message-connections/{id}", SaveHandler).WithName("SaveMessageConnection").RequireAuthorization(AuthConstants.AdminPolicy);
        group.MapDelete("/message-connections/{id}", DeleteHandler).WithName("DeleteMessageConnection").RequireAuthorization(AuthConstants.AdminPolicy);
        group.MapPost("/message-connections/{id}/test", TestHandler).WithName("TestMessageConnection").RequireAuthorization(AuthConstants.AdminPolicy);
        return app;
    }

    private static IResult KindsHandler(MessageKinds kinds) => Results.Ok(new MessageKindsDto(
        kinds.Sources.Select(k => new MessageKindDto(k.Kind, k.Label, k.Help, k is IReceivedSourceKind, (k as IReceivedSourceKind)?.ConnectionKind, MessageKinds.FieldsOf(k))).ToList(),
        kinds.Connections.Select(k => new MessageKindDto(k.Kind, k.Label, k.Help, false, null, k.Fields)).ToList()));

    private static async Task<IResult> ListHandler(HttpContext http, bool? use, CancellationToken ct)
    {
        if (http.RequestServices.GetService<MessageConnectionService>() is not { } service)
        {
            return Results.Ok(Array.Empty<MessageConnectionDto>());
        }

        var all = await http.RequestServices.GetRequiredService<IMessageConnectionStore>().ListAsync(ct).ConfigureAwait(false);
        if (!(await http.RequestServices.GetRequiredService<IAuthorizationService>().AuthorizeAsync(http.User, null, AuthConstants.AdminPolicy).ConfigureAwait(false)).Succeeded)
        {
            return Results.Ok(all.Select(c => new MessageConnectionDto(c.Id, c.Kind, c.FromSettings)).ToList());
        }

        // Who uses them takes reading all workflows, so only for the page that shows it. The designer needs the names.
        var users = use == true && all.Count > 0 ? await service.UseOfAllAsync(ct).ConfigureAwait(false) : null;
        return Results.Ok(all.Select(c => ToDto(
            http, service, c, use == true ? users?.GetValueOrDefault(c.Id) ?? new ConnectionUse(Array.Empty<string>(), Array.Empty<(Guid, string)>()) : null)).ToList());
    }

    private static MessageConnectionDto ToDto(HttpContext http, MessageConnectionService service, MessageConnection connection, ConnectionUse? use)
    {
        var settings = service.SettingsOf(connection);
        return new MessageConnectionDto(connection.Id, connection.Kind, connection.FromSettings)
        {
            Unreadable = settings is null,
            Workflows = connection.Workflows,
            UsedBySources = use?.Sources,
            UsedByWorkflows = use?.Workflows.Select(w => new MessageSourceWorkflowDto(w.Id, w.Name)).ToList(),
            Settings = http.RequestServices.GetRequiredService<MessageKinds>().Connection(connection.Kind) is { } kind ? MessageKinds.Visible(kind.Fields, settings) : new(),
        };
    }

    private static async Task<IResult> SaveHandler(HttpContext http, string id, MessageConnectionRules rules, bool? confirm, CancellationToken ct)
    {
        if (http.RequestServices.GetService<MessageConnectionService>() is not { } service)
        {
            return ApiResults.BadRequestProblem(NoConnections);
        }

        var (change, affected, problems) = await service.SaveAsync(id, rules, http.ResolveChange(), confirm == true, ct).ConfigureAwait(false);
        if (problems.Count > 0)
        {
            return ApiResults.BadRequestProblem(string.Join(" ", problems));
        }

        if (change != SourceChange.Done)
        {
            return Refuse(change, id, affected, "Their messages or questions could stop.");
        }

        http.RequestServices.GetService<MessageReceiverHost>()?.LookNow();
        var saved = (await http.RequestServices.GetRequiredService<IMessageConnectionStore>().GetAsync(id, ct).ConfigureAwait(false))!;
        return Results.Ok(ToDto(http, service, saved, await service.UseOfAsync(id, ct).ConfigureAwait(false)));
    }

    private static async Task<IResult> DeleteHandler(HttpContext http, string id, bool? confirm, CancellationToken ct)
    {
        if (http.RequestServices.GetService<MessageConnectionService>() is not { } service)
        {
            return ApiResults.BadRequestProblem(NoConnections);
        }

        var (change, affected) = await service.DeleteAsync(id, http.ResolveChange(), confirm == true, ct).ConfigureAwait(false);
        http.RequestServices.GetService<MessageReceiverHost>()?.LookNow();
        return change == SourceChange.Done ? Results.NoContent() : Refuse(change, id, affected, "Their messages and questions would stop.");
    }

    private static async Task<IResult> TestHandler(HttpContext http, string id, CancellationToken ct)
    {
        if (http.RequestServices.GetService<IMessageConnectionStore>() is not { } store || await store.GetAsync(id, ct).ConfigureAwait(false) is not { } connection)
        {
            return ApiResults.NotFoundProblem($"There is no message connection '{id}'.");
        }

        if (http.RequestServices.GetRequiredService<MessageKinds>().Connection(connection.Kind) is not { } kind)
        {
            return Results.Ok(new TestedConnectionDto(false, $"This server doesn't know the kind '{connection.Kind}'."));
        }

        if (http.RequestServices.GetRequiredService<MessageConnectionService>().SettingsOf(connection) is not { } settings)
        {
            return Results.Ok(new TestedConnectionDto(false, "Its settings can't be read any more. Enter them again."));
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TestLimit);
        try
        {
            return Results.Ok(new TestedConnectionDto(true, await kind.TestAsync(settings, limit.Token).ConfigureAwait(false)));
        }
        catch (MessagingException ex)
        {
            return Results.Ok(new TestedConnectionDto(false, ex.Message));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Results.Ok(new TestedConnectionDto(false, $"There was no answer within {TestLimit.TotalSeconds} seconds."));
        }
    }

    private static IResult Refuse(SourceChange change, string id, ConnectionUse? use, string consequence) => change switch
    {
        SourceChange.NotFound => ApiResults.NotFoundProblem($"There is no message connection '{id}'."),
        SourceChange.Locked => ApiResults.ConflictProblem($"The message connection '{id}' is in the server's settings ({MessageSourceOptions.SectionName}:Connections) and can only be changed there."),
        _ => Results.Problem(
            detail: $"Used by {string.Join(", ", use!.Sources.Select(s => $"the source '{s}'").Concat(use.Workflows.Select(w => $"the workflow '{w.Name}'")))}. {consequence} Repeat the request with ?confirm=true to go on.",
            statusCode: StatusCodes.Status409Conflict,
            title: "Confirmation needed",
            extensions: new Dictionary<string, object?> { ["needsConfirmation"] = true, ["usedBy"] = use.Sources.Concat(use.Workflows.Select(w => w.Name)).ToList() }),
    };
}
