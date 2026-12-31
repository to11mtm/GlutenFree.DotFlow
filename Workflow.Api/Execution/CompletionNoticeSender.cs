// <copyright file="CompletionNoticeSender.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.Execution;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;

/// <summary>
/// Sends the notices about ended runs to their endpoints, at least once. It runs on every node; a notice belongs to one
/// of them for the length of a lease, and is sent again if that node doesn't report back.
/// </summary>
public sealed class CompletionNoticeSender : BackgroundService
{
    /// <summary>The named HTTP client.</summary>
    public const string HttpClientName = "dotflow.completion";

    /// <summary>The request header with the notice's id.</summary>
    public const string NoticeIdHeader = "X-DotFlow-Notice-Id";

    /// <summary>The request header with the time of the attempt, in Unix seconds.</summary>
    public const string TimestampHeader = "X-DotFlow-Timestamp";

    /// <summary>The request header with the signature, see <see cref="Sign"/>.</summary>
    public const string SignatureHeader = "X-DotFlow-Signature";

    /// <summary>How long a receiver has to answer.</summary>
    internal static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long a notice belongs to the node that took it. Longer than an attempt with its database writes.</summary>
    internal static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    /// <summary>How long a notice is tried.</summary>
    internal static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(7);

    private const int BatchSize = 20;

    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(2);

    private readonly ICompletionNotices? notices;
    private readonly CompletionOptions options;
    private readonly IHttpClientFactory http;
    private readonly ILogger<CompletionNoticeSender> logger;

    /// <summary>Initializes a new instance of the <see cref="CompletionNoticeSender"/> class.</summary>
    /// <param name="notices">The notices; <c>null</c> when the store keeps none.</param>
    /// <param name="options">The endpoints.</param>
    /// <param name="http">Makes the HTTP client.</param>
    /// <param name="logger">The logger.</param>
    public CompletionNoticeSender(ICompletionNotices? notices, CompletionOptions options, IHttpClientFactory http, ILogger<CompletionNoticeSender> logger)
    {
        this.notices = notices;
        this.options = options;
        this.http = http;
        this.logger = logger;
    }

    /// <summary>
    /// Signs a notice: <c>v1=</c> and the hexadecimal HMAC-SHA256 of the timestamp, a dot and the body. The timestamp lets
    /// the receiver refuse old messages.
    /// </summary>
    /// <param name="secret">The endpoint's secret.</param>
    /// <param name="timestamp">The value of the timestamp header.</param>
    /// <param name="body">The body.</param>
    /// <returns>The value of the signature header.</returns>
    public static string Sign(string secret, string timestamp, string body)
        => "v1=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp}.{body}"))).ToLowerInvariant();

    /// <summary>When to try again after a failed attempt: after 5 s, then twice as long each time, up to an hour.</summary>
    /// <param name="notice">The notice, with the failed attempt counted.</param>
    /// <param name="now">The time.</param>
    /// <returns>The time; <c>null</c> to give up.</returns>
    public static DateTimeOffset? NextAttempt(CompletionNotice notice, DateTimeOffset now)
    {
        var next = now + TimeSpan.FromSeconds(Math.Min(3600, 5 * Math.Pow(2, Math.Max(0, notice.Attempts - 1))));
        return next - notice.Since > GiveUpAfter ? null : next;
    }

    /// <summary>Sends the notices of one endpoint that are due.</summary>
    /// <param name="endpoint">The configured name.</param>
    /// <param name="now">The time.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether there may be more.</returns>
    public async Task<bool> SendDueAsync(string endpoint, DateTimeOffset now, CancellationToken ct)
    {
        var due = await this.notices!.TakeDueAsync(endpoint, now, Lease, BatchSize, ct).ConfigureAwait(false);
        await Task.WhenAll(due.Select(notice => this.SendAsync(notice, this.options.Endpoints[endpoint], now, ct))).ConfigureAwait(false);
        return due.Count == BatchSize;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (this.options.Endpoints.Count == 0)
        {
            return;
        }

        if (this.notices is null)
        {
            this.logger.LogWarning("Completion endpoints are configured, but this server's run history can't keep notices. Requests with a callback are refused; they need SQLite or Postgres");
            return;
        }

        // Each on its own, so that an endpoint that doesn't answer keeps no other waiting.
        await Task.WhenAll(this.options.Endpoints.Keys.Select(endpoint => this.RunAsync(endpoint, stoppingToken))).ConfigureAwait(false);
    }

    private async Task RunAsync(string endpoint, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var more = false;
            try
            {
                more = await this.SendDueAsync(endpoint, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                this.logger.LogWarning(ex, "Could not send the completion notices to {Endpoint}; trying again", endpoint);
            }

            if (!more)
            {
                await Task.Delay(Pause, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task SendAsync(CompletionNotice notice, CompletionEndpoint endpoint, DateTimeOffset now, CancellationToken ct)
    {
        var error = await this.PostAsync(notice, endpoint, now, ct).ConfigureAwait(false);
        try
        {
            if (error is null)
            {
                await this.notices!.MarkDeliveredAsync(notice.Id, now, ct).ConfigureAwait(false);
                return;
            }

            var next = NextAttempt(notice, now);
            await this.notices!.MarkFailedAsync(notice, error, next, ct).ConfigureAwait(false);
            if (next is null)
            {
                this.logger.LogError(
                    "Gave up on telling {Endpoint} that run {ExecutionId} ended, after {Days} days: {Error}. An administrator can retry notice {NoticeId}",
                    notice.Endpoint, notice.ExecutionId, GiveUpAfter.TotalDays, error, notice.Id);
            }
            else
            {
                this.logger.LogWarning(
                    "Could not tell {Endpoint} that run {ExecutionId} ended (attempt {Attempt}): {Error}", notice.Endpoint, notice.ExecutionId, notice.Attempts, error);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The lease runs out and it is sent again, delivered or not. The receiver tells by its id.
            this.logger.LogWarning(ex, "Could not record the attempt to send notice {NoticeId}", notice.Id);
        }
    }

    // Null when the receiver confirmed it, otherwise what went wrong.
    private async Task<string?> PostAsync(CompletionNotice notice, CompletionEndpoint endpoint, DateTimeOffset now, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(SendTimeout);
        try
        {
            var timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.Url)
            {
                Content = new StringContent(notice.Payload, Encoding.UTF8, "application/json"),
            };
            request.Headers.Add(NoticeIdHeader, notice.Id.ToString());
            request.Headers.Add(TimestampHeader, timestamp);
            request.Headers.Add(SignatureHeader, Sign(endpoint.Secret, timestamp, notice.Payload));

            // The answer's body is of no interest and could be endless.
            using var client = this.http.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? null : $"HTTP {(int)response.StatusCode}";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return $"No answer within {SendTimeout.TotalSeconds:0} seconds";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return ex.Message;
        }
    }
}
