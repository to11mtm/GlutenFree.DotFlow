// <copyright file="MessageSourcesClient.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.UI.Client.Api;

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Workflow.UI.Client.Api.Dtos;

/// <summary>Manages message sources (<c>/api/v1/message-sources</c>), and tries messages.</summary>
public sealed class MessageSourcesClient
{
    private const string Root = "api/v1/message-sources";

    private readonly HttpClient http;

    /// <summary>Initializes a new instance of the <see cref="MessageSourcesClient"/> class.</summary>
    /// <param name="http">The (auth-stamped) HTTP client.</param>
    public MessageSourcesClient(HttpClient http) => this.http = http;

    /// <summary>Lists the sources.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The sources, by name.</returns>
    public Task<List<MessageSourceDto>> ListAsync(CancellationToken ct = default)
        => ApiHttp.SendAsync<List<MessageSourceDto>>(this.http, new HttpRequestMessage(HttpMethod.Get, Root), ct);

    /// <summary>Adds or changes a source (Admin). Throws with <see cref="ApiError.NeedsConfirmation"/> when somebody uses it and would get less.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="source">Its kind, its settings by name, <c>enabled</c> and <c>workflows</c>.</param>
    /// <param name="confirmed">Whether the user has confirmed.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public Task SaveAsync(string id, Dictionary<string, object?> source, bool confirmed, CancellationToken ct = default)
        => ApiHttp.SendNoContentAsync(this.http, new HttpRequestMessage(HttpMethod.Put, Path(id, confirmed)) { Content = JsonContent.Create(source, options: ApiHttp.Json) }, ct);

    /// <summary>Deletes a source (Admin). Asks for a confirmation like <see cref="SaveAsync"/>.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="confirmed">Whether the user has confirmed.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public Task DeleteAsync(string id, bool confirmed, CancellationToken ct = default)
        => ApiHttp.SendNoContentAsync(this.http, new HttpRequestMessage(HttpMethod.Delete, Path(id, confirmed)), ct);

    /// <summary>Lists the last messages of a source.</summary>
    /// <param name="id">The source.</param>
    /// <param name="onlySetAside">Whether to list only those that were set aside.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The messages, the newest first.</returns>
    public async Task<List<SourceMessageDto>> MessagesAsync(string id, bool onlySetAside, CancellationToken ct = default)
        => (await ApiHttp.SendAsync<PageDto<SourceMessageDto>>(
            this.http, new HttpRequestMessage(HttpMethod.Get, $"{Root}/{Uri.EscapeDataString(id)}/messages?pageSize=50&setAside={(onlySetAside ? "true" : "false")}"), ct).ConfigureAwait(false)).Items;

    /// <summary>Says what a message would do. Nothing happens.</summary>
    /// <param name="id">The source.</param>
    /// <param name="body">The body.</param>
    /// <param name="headers">The headers.</param>
    /// <param name="messageId">The id that it had, if it came before.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What each rule makes of it.</returns>
    public Task<TriedMessageDto> TryAsync(string id, JsonElement body, Dictionary<string, string> headers, string? messageId = null, CancellationToken ct = default)
        => ApiHttp.SendAsync<TriedMessageDto>(
            this.http, new HttpRequestMessage(HttpMethod.Post, $"{Root}/{Uri.EscapeDataString(id)}/try") { Content = JsonContent.Create(new { body, headers, id = messageId }, options: ApiHttp.Json) }, ct);

    /// <summary>Tries a message again that was set aside.</summary>
    /// <param name="id">The source.</param>
    /// <param name="message">The message.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What became of it.</returns>
    public Task<RetriedMessageDto> RetryAsync(string id, Guid message, CancellationToken ct = default)
        => ApiHttp.SendAsync<RetriedMessageDto>(this.http, new HttpRequestMessage(HttpMethod.Post, $"{Root}/{Uri.EscapeDataString(id)}/messages/{message}/retry"), ct);

    /// <summary>Forgets a message.</summary>
    /// <param name="id">The source.</param>
    /// <param name="message">The message.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public Task ForgetAsync(string id, Guid message, CancellationToken ct = default)
        => ApiHttp.SendNoContentAsync(this.http, new HttpRequestMessage(HttpMethod.Delete, $"{Root}/{Uri.EscapeDataString(id)}/messages/{message}"), ct);

    private static string Path(string id, bool confirmed) => $"{Root}/{Uri.EscapeDataString(id)}{(confirmed ? "?confirm=true" : string.Empty)}";
}

/// <summary>A message source.</summary>
/// <param name="Id">Its name.</param>
/// <param name="Kind">What it is.</param>
/// <param name="Enabled">Whether its messages are taken.</param>
/// <param name="Workflows">The workflows it may start; null: all.</param>
/// <param name="Locked">Whether the server's settings define it.</param>
/// <param name="Address">Where messages are sent; null: the server gets them itself.</param>
/// <param name="UsedByWorkflows">The workflows that its messages start.</param>
/// <param name="UsedByTypes">The types of waits that its messages answer.</param>
/// <param name="SetAside">How many messages wait for somebody to look at them.</param>
/// <param name="Unreadable">Whether its settings can't be read any more.</param>
/// <param name="Receiver">How it is doing on the server that answered; null: nothing is listened to.</param>
public sealed record MessageSourceDto(
    string Id,
    string Kind,
    bool Enabled,
    List<Guid>? Workflows,
    bool Locked,
    string? Address,
    List<MessageSourceWorkflowDto> UsedByWorkflows,
    List<string> UsedByTypes,
    int SetAside,
    bool Unreadable = false,
    ReceiverStateDto? Receiver = null)
{
    /// <summary>Gets the settings of its kind, without secrets.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Settings { get; init; } = new();
}

/// <summary>How a source that is listened to is doing.</summary>
/// <param name="State">connecting, listening, waiting or stopped.</param>
/// <param name="Problem">Why it isn't listening.</param>
/// <param name="LastMessageAt">When the last message came to that server.</param>
public sealed record ReceiverStateDto(string State, string? Problem = null, DateTimeOffset? LastMessageAt = null);

/// <summary>A workflow that uses a source or a connection.</summary>
/// <param name="Id">Its id.</param>
/// <param name="Name">Its name.</param>
public sealed record MessageSourceWorkflowDto(Guid Id, string Name);

/// <summary>A message that came.</summary>
/// <param name="Id">The server's id of it.</param>
/// <param name="MessageId">The sender's id.</param>
/// <param name="ReceivedAt">When it came.</param>
/// <param name="Outcome">What became of it.</param>
/// <param name="Detail">More about that.</param>
/// <param name="Body">What was sent.</param>
/// <param name="Headers">The headers, without signatures.</param>
public sealed record SourceMessageDto(
    Guid Id, string? MessageId, DateTimeOffset ReceivedAt, string Outcome, string? Detail, JsonElement? Body, Dictionary<string, string>? Headers);

/// <summary>What a message would do.</summary>
/// <param name="MessageId">The sender's id that was found.</param>
/// <param name="Problem">Why it would be set aside.</param>
/// <param name="Rules">What each rule makes of it.</param>
public sealed record TriedMessageDto(string? MessageId, string? Problem, List<TriedRuleDto> Rules);

/// <summary>What a rule makes of a message.</summary>
/// <param name="Kind">start or answer.</param>
/// <param name="Name">The workflow or type.</param>
/// <param name="Fits">Whether the message is for it.</param>
/// <param name="Problem">Why it can't be used.</param>
/// <param name="Reference">The reference of an answer.</param>
/// <param name="ExecutionId">The run that it would answer.</param>
/// <param name="Approved">Whether that would be a yes.</param>
public sealed record TriedRuleDto(string Kind, string Name, bool Fits, string? Problem, string? Reference, Guid? ExecutionId, bool? Approved);

/// <summary>What became of a message that was tried again.</summary>
/// <param name="Outcome">The outcome.</param>
/// <param name="Detail">More about it.</param>
public sealed record RetriedMessageDto(string Outcome, string? Detail);
