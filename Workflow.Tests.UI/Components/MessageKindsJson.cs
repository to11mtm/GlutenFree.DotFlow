// <copyright file="MessageKindsJson.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.UI.Components;

/// <summary>What a server says about its kinds of sources and connections.</summary>
internal static class MessageKindsJson
{
    /// <summary>The answer of <c>GET /api/v1/message-kinds</c>.</summary>
    public const string All = """
        { "sources": [
            { "kind": "webhook", "label": "Webhook", "help": "Sent to an address.", "received": false, "connectionKind": null, "fields": [
              { "name": "signature", "label": "Proof", "required": true, "choices": [ { "value": "hmac-sha256", "label": "HMAC" }, { "value": "github", "label": "GitHub" } ] },
              { "name": "secret", "label": "Secret", "required": true, "secret": true, "choices": [] },
              { "name": "idFrom", "label": "Id", "choices": [] } ] },
            { "kind": "nats", "label": "NATS JetStream", "help": "These messages have no signature.", "received": true, "connectionKind": "nats", "fields": [
              { "name": "connection", "label": "Connection", "required": true, "choices": [] },
              { "name": "stream", "label": "Stream", "required": true, "choices": [] },
              { "name": "startWith", "label": "Begin with", "choices": [ { "value": "all", "label": "Everything" }, { "value": "new", "label": "New ones" } ] } ] } ],
          "connections": [
            { "kind": "nats", "label": "NATS", "help": null, "received": false, "connectionKind": null, "fields": [
              { "name": "url", "label": "Address", "required": true, "choices": [] },
              { "name": "signIn", "label": "Sign in with", "choices": [ { "value": "none", "label": "Nothing" }, { "value": "token", "label": "Token" }, { "value": "credentials", "label": "File" } ] },
              { "name": "token", "label": "Token", "required": true, "secret": true, "choices": [], "if": { "field": "signIn", "value": "token" } },
              { "name": "credentials", "label": "Credentials", "required": true, "secret": true, "multiline": true, "choices": [], "if": { "field": "signIn", "value": "credentials" } } ] } ] }
        """;
}
