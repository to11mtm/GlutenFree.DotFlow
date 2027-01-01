// <copyright file="MessageConnectionsClient.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.UI.Client.Api;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

/// <summary>Manages connections to message brokers (<c>/api/v1/message-connections</c>), and says what kinds of sources and connections there are.</summary>
public sealed class MessageConnectionsClient
{
    private const string Root = "api/v1/message-connections";

    private readonly HttpClient http;

    /// <summary>Initializes a new instance of the <see cref="MessageConnectionsClient"/> class.</summary>
    /// <param name="http">The (auth-stamped) HTTP client.</param>
    public MessageConnectionsClient(HttpClient http) => this.http = http;

    /// <summary>Lists the kinds of sources and connections, with their settings.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The kinds.</returns>
    public Task<MessageKindsDto> KindsAsync(CancellationToken ct = default)
        => ApiHttp.SendAsync<MessageKindsDto>(this.http, new HttpRequestMessage(HttpMethod.Get, "api/v1/message-kinds"), ct);

    /// <summary>Lists the connections. Only an administrator sees where they lead and who uses them.</summary>
    /// <param name="withUse">Whether to say who uses them. The server reads all workflows for that.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The connections, by name.</returns>
    public Task<List<MessageConnectionDto>> ListAsync(bool withUse = false, CancellationToken ct = default)
        => ApiHttp.SendAsync<List<MessageConnectionDto>>(this.http, new HttpRequestMessage(HttpMethod.Get, withUse ? Root + "?use=true" : Root), ct);

    /// <summary>Adds or changes a connection (Admin). Throws with <see cref="ApiError.NeedsConfirmation"/> when somebody uses it.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="connection">Its kind, its settings by name, and <c>workflows</c>. Without a secret, the one from before stays.</param>
    /// <param name="confirmed">Whether the user has confirmed.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public Task SaveAsync(string id, Dictionary<string, object?> connection, bool confirmed, CancellationToken ct = default)
        => ApiHttp.SendNoContentAsync(this.http, new HttpRequestMessage(HttpMethod.Put, Path(id, confirmed)) { Content = JsonContent.Create(connection, options: ApiHttp.Json) }, ct);

    /// <summary>Deletes a connection (Admin). Asks for a confirmation like <see cref="SaveAsync"/>.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="confirmed">Whether the user has confirmed.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public Task DeleteAsync(string id, bool confirmed, CancellationToken ct = default)
        => ApiHttp.SendNoContentAsync(this.http, new HttpRequestMessage(HttpMethod.Delete, Path(id, confirmed)), ct);

    /// <summary>Tries a saved connection (Admin).</summary>
    /// <param name="id">Its name.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether it works, and what was found.</returns>
    public Task<TestedConnectionDto> TestAsync(string id, CancellationToken ct = default)
        => ApiHttp.SendAsync<TestedConnectionDto>(this.http, new HttpRequestMessage(HttpMethod.Post, $"{Root}/{Uri.EscapeDataString(id)}/test"), ct);

    private static string Path(string id, bool confirmed) => $"{Root}/{Uri.EscapeDataString(id)}{(confirmed ? "?confirm=true" : string.Empty)}";
}

/// <summary>A connection to a message broker.</summary>
/// <param name="Id">Its name.</param>
/// <param name="Kind">What it is.</param>
/// <param name="Locked">Whether the server's settings define it.</param>
/// <param name="Unreadable">Whether its settings can't be read any more.</param>
/// <param name="UsedBySources">The sources that use it; null: only an administrator sees that.</param>
/// <param name="UsedByWorkflows">The workflows that ask through it; null: only an administrator sees that.</param>
/// <param name="Workflows">The workflows that may ask through it; null: all, or only an administrator sees that.</param>
public sealed record MessageConnectionDto(
    string Id, string Kind, bool Locked, bool Unreadable = false, List<string>? UsedBySources = null, List<MessageSourceWorkflowDto>? UsedByWorkflows = null, List<Guid>? Workflows = null)
{
    /// <summary>Gets the settings of its kind, without secrets.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Settings { get; init; } = new();
}

/// <summary>What came of trying a connection.</summary>
/// <param name="Works">Whether it works.</param>
/// <param name="Detail">What was found, or what is wrong.</param>
public sealed record TestedConnectionDto(bool Works, string Detail);

/// <summary>The kinds that the server has.</summary>
/// <param name="Sources">The kinds of sources.</param>
/// <param name="Connections">The kinds of connections.</param>
public sealed record MessageKindsDto(List<MessageKindDto> Sources, List<MessageKindDto> Connections);

/// <summary>A kind of source or connection.</summary>
/// <param name="Kind">Its name.</param>
/// <param name="Label">What people see.</param>
/// <param name="Help">What people should know about it.</param>
/// <param name="Received">Whether the server gets the messages itself.</param>
/// <param name="ConnectionKind">The kind of connection that it needs.</param>
/// <param name="Fields">Its settings.</param>
public sealed record MessageKindDto(string Kind, string Label, string? Help, bool Received, string? ConnectionKind, List<KindFieldDto> Fields)
{
    /// <summary>Describes settings in one line, without secrets.</summary>
    /// <param name="settings">The settings.</param>
    /// <returns>Such as <c>Stream: ORDERS · Subject: orders.&gt;</c>.</returns>
    public string Describe(IReadOnlyDictionary<string, JsonElement> settings)
        => string.Join(" · ", this.Fields.Where(f => !f.Secret && settings.ContainsKey(f.Name)).Select(f => $"{f.Label}: {f.TextOf(settings[f.Name].ToString())}"));
}

/// <summary>A setting of a kind.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Label">What people see.</param>
/// <param name="Help">More about it.</param>
/// <param name="Example">An example.</param>
/// <param name="Required">Whether it has to be set.</param>
/// <param name="Secret">Whether it is never shown.</param>
/// <param name="Multiline">Whether it has several lines.</param>
/// <param name="Choices">The values that it can have; none: any.</param>
/// <param name="If">When it counts; null: always.</param>
public sealed record KindFieldDto(
    string Name, string Label, string? Help = null, string? Example = null, bool Required = false, bool Secret = false, bool Multiline = false, List<FieldChoiceDto>? Choices = null, FieldConditionDto? If = null)
{
    /// <summary>Gets what people see for a value.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The label of the choice, or the value itself.</returns>
    public string TextOf(string value) => this.Choices?.FirstOrDefault(c => c.Value == value)?.Label ?? value;
}

/// <summary>A value that a setting can have.</summary>
/// <param name="Value">The value.</param>
/// <param name="Label">What people see.</param>
public sealed record FieldChoiceDto(string Value, string Label);

/// <summary>When a setting counts.</summary>
/// <param name="Field">The other setting.</param>
/// <param name="Value">The value that it has then.</param>
public sealed record FieldConditionDto(string Field, string Value);
