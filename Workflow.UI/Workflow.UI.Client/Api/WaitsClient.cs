// <copyright file="WaitsClient.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.UI.Client.Api;

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

/// <summary>Answers waits (<c>/api/v1/waits</c>) and manages their types (<c>/api/v1/wait-types</c>).</summary>
public sealed class WaitsClient
{
    private readonly HttpClient http;

    /// <summary>Initializes a new instance of the <see cref="WaitsClient"/> class.</summary>
    /// <param name="http">The (auth-stamped) HTTP client.</param>
    public WaitsClient(HttpClient http) => this.http = http;

    /// <summary>Answers a wait.</summary>
    /// <param name="executionId">The run.</param>
    /// <param name="nodeId">The waiting node.</param>
    /// <param name="answer">The answer.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>true</c> when this answer counts; <c>false</c> when there already was one.</returns>
    public async Task<bool> AnswerAsync(Guid executionId, string nodeId, JsonElement answer, CancellationToken ct = default)
    {
        using var response = await ApiHttp.SendRawAsync(
            this.http,
            new HttpRequestMessage(HttpMethod.Post, $"api/v1/waits/{executionId}/{Uri.EscapeDataString(nodeId)}/answer") { Content = JsonContent.Create(new { answer }, options: ApiHttp.Json) },
            ct).ConfigureAwait(false);
        return response.StatusCode == System.Net.HttpStatusCode.Accepted;
    }

    /// <summary>Counts the open waits of a workflow's runs.</summary>
    /// <param name="workflowId">The workflow.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many.</returns>
    public async Task<int> CountAsync(Guid workflowId, CancellationToken ct = default)
        => (await ApiHttp.SendAsync<JsonElement>(this.http, new HttpRequestMessage(HttpMethod.Get, $"api/v1/waits?workflowId={workflowId}&pageSize=1"), ct).ConfigureAwait(false))
            .GetProperty("totalCount").GetInt32();

    /// <summary>Lists the types of waits.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The types, by name.</returns>
    public Task<List<WaitTypeDto>> ListTypesAsync(CancellationToken ct = default)
        => ApiHttp.SendAsync<List<WaitTypeDto>>(this.http, new HttpRequestMessage(HttpMethod.Get, "api/v1/wait-types"), ct);

    /// <summary>
    /// Adds or changes a type (Admin). When open waits are affected and it isn't confirmed, this throws an <see cref="ApiException"/> with
    /// <see cref="ApiError.OpenWaits"/>.
    /// </summary>
    /// <param name="id">Its name.</param>
    /// <param name="type">Its rules.</param>
    /// <param name="confirmed">Whether the user has confirmed that open waits are affected.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The type as it is now.</returns>
    public Task<WaitTypeDto> SaveTypeAsync(string id, WaitTypeInputDto type, bool confirmed, CancellationToken ct = default)
        => ApiHttp.SendAsync<WaitTypeDto>(
            this.http,
            new HttpRequestMessage(HttpMethod.Put, Path(id, confirmed)) { Content = JsonContent.Create(type, options: ApiHttp.Json) },
            ct);

    /// <summary>Deletes a type (Admin). Asks for a confirmation like <see cref="SaveTypeAsync"/>.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="confirmed">Whether the user has confirmed that nobody can answer its open waits then.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public Task DeleteTypeAsync(string id, bool confirmed, CancellationToken ct = default)
        => ApiHttp.SendNoContentAsync(this.http, new HttpRequestMessage(HttpMethod.Delete, Path(id, confirmed)), ct);

    private static string Path(string id, bool confirmed) => $"api/v1/wait-types/{Uri.EscapeDataString(id)}{(confirmed ? "?confirm=true" : string.Empty)}";
}

/// <summary>A type of waits.</summary>
/// <param name="Id">Its name.</param>
/// <param name="DisplayName">What people see; null: the name.</param>
/// <param name="Roles">The roles that may answer.</param>
/// <param name="Callers">The callers that may answer.</param>
/// <param name="Ways">The ways an answer can come: <c>api</c>, <c>address</c>.</param>
/// <param name="Locked">Whether the server's settings define it.</param>
/// <param name="OpenWaits">How many waits use it now.</param>
/// <param name="Replaces">Whether a new approval replaces an older one with the same own reference.</param>
/// <param name="Answers">How messages answer its waits.</param>
public sealed record WaitTypeDto(string Id, string? DisplayName, List<string> Roles, List<string> Callers, List<string> Ways, bool Locked, int OpenWaits, bool Replaces = false, List<AnswerRuleDto>? Answers = null);

/// <summary>The rules of a type, as entered.</summary>
/// <param name="DisplayName">What people see.</param>
/// <param name="Roles">The roles that may answer.</param>
/// <param name="Callers">The callers that may answer.</param>
/// <param name="Ways">The ways an answer can come.</param>
/// <param name="Replaces">Whether a new approval replaces an older one with the same own reference.</param>
/// <param name="Answers">How messages answer its waits.</param>
public sealed record WaitTypeInputDto(string? DisplayName, List<string> Roles, List<string> Callers, List<string> Ways, bool Replaces = false, List<AnswerRuleDto>? Answers = null);

/// <summary>How messages of a source answer. All but the source are expressions over body, headers and query.</summary>
/// <param name="Source">The source.</param>
/// <param name="ReferenceFrom">Where the wait's reference is.</param>
/// <param name="OnlyIf">Which messages are answers; null: all.</param>
/// <param name="AnswerFrom">What the run gets; null: the body.</param>
/// <param name="YesIf">When it is a yes.</param>
/// <param name="NoIf">When it is a no.</param>
public sealed record AnswerRuleDto(string Source, string ReferenceFrom, string? OnlyIf = null, string? AnswerFrom = null, string? YesIf = null, string? NoIf = null);
