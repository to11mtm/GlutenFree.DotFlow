// <copyright file="RunRequest.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Models;

/// <summary>What the caller of a run told about it. Kept with the run.</summary>
/// <param name="CorrelationId">The caller's own reference.</param>
/// <param name="OnBehalfOf">The person the calling system acted for. It gives no rights.</param>
/// <param name="Key">The key that makes a repeated request the same run.</param>
/// <param name="Callback">The name of the endpoint that gets a <see cref="CompletionNotice"/> when the run ends.</param>
public sealed record RunRequest(string? CorrelationId = null, string? OnBehalfOf = null, RequestKey? Key = null, string? Callback = null);

/// <summary>A caller's idempotency key. There is at most one run for a caller and key.</summary>
/// <param name="Caller">Who sent it: keys of different callers have nothing to do with each other.</param>
/// <param name="Key">The key.</param>
/// <param name="Salt">Random, because the request can contain secrets that are easy to guess.</param>
/// <param name="Hash">A salted hash of the request, to notice a key that is used for something else.</param>
public sealed record RequestKey(string Caller, string Key, string Salt, string Hash);
