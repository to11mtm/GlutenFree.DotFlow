// <copyright file="AwsStandIn.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Aws;

using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

/// <summary>
/// What AWS has around a server, on this machine: the address where a container gets its credentials (ECS, EKS), the
/// service that hands out roles (STS), and an S3 that finds every object and writes down who asked.
/// </summary>
public sealed partial class AwsStandIn : IAsyncDisposable
{
    /// <summary>What a container has to send to get its credentials.</summary>
    public const string ContainerToken = "container-token";

    private readonly WebApplication app;
    private int issued;

    private AwsStandIn()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        this.app = builder.Build();
        this.app.MapGet("/container", this.ContainerAsync);
        this.app.MapPost("/sts", this.StsAsync);
        this.app.MapFallback("{*path}", this.S3);
    }

    /// <summary>Gets the address.</summary>
    public string Url => this.app.Urls.Single();

    /// <summary>Gets how often a container asked for its credentials.</summary>
    public ConcurrentQueue<string> ContainerCalls { get; } = new();

    /// <summary>Gets what was asked of STS.</summary>
    public ConcurrentQueue<StsCall> StsCalls { get; } = new();

    /// <summary>Gets who asked S3.</summary>
    public ConcurrentQueue<S3Call> S3Calls { get; } = new();

    /// <summary>Gets or sets how long credentials are valid. The SDK stops using them a minute earlier.</summary>
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Gets or sets the external id without which the role isn't handed out.</summary>
    public string? ExternalId { get; set; }

    /// <summary>Gets or sets where credentials come from. Without it they are made up.</summary>
    public Func<Task<Issued>>? Source { get; set; }

    /// <summary>Starts a stand-in.</summary>
    /// <returns>The running stand-in.</returns>
    public static async Task<AwsStandIn> StartAsync()
    {
        var standIn = new AwsStandIn();
        await standIn.app.StartAsync();
        return standIn;
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => this.app.DisposeAsync();

    private static string AccessKeyOf(HttpRequest request)
        => CredentialPattern().Match(request.Headers.Authorization.ToString()).Groups[1].Value;

    [GeneratedRegex("Credential=([^/]+)/")]
    private static partial Regex CredentialPattern();

    private async Task<Issued> IssueAsync(string kind)
    {
        if (this.Source is not null)
        {
            return await this.Source();
        }

        var name = $"{kind}{Interlocked.Increment(ref this.issued)}";
        return new Issued(name, $"{name}-secret", $"{name}-token");
    }

    private string Expiration()
        => (DateTime.UtcNow + this.Lifetime).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private async Task<IResult> ContainerAsync(HttpRequest request)
    {
        if (request.Headers.Authorization != ContainerToken)
        {
            return Results.StatusCode(StatusCodes.Status401Unauthorized);
        }

        var credentials = await this.IssueAsync("HOSTED");
        this.ContainerCalls.Enqueue(credentials.AccessKey);
        return Results.Json(
            new
            {
                AccessKeyId = credentials.AccessKey,
                SecretAccessKey = credentials.SecretKey,
                Token = credentials.SessionToken,
                Expiration = this.Expiration(),
            },
            new System.Text.Json.JsonSerializerOptions());
    }

    private async Task<IResult> StsAsync(HttpRequest request)
    {
        var form = (await request.ReadFormAsync()).ToDictionary(p => p.Key, p => p.Value.ToString());
        var action = form["Action"];
        this.StsCalls.Enqueue(new StsCall(action, AccessKeyOf(request), form));

        if (this.ExternalId is not null && form.GetValueOrDefault("ExternalId") != this.ExternalId)
        {
            return Results.Text(
                "<ErrorResponse xmlns=\"https://sts.amazonaws.com/doc/2011-06-15/\"><Error><Type>Sender</Type><Code>AccessDenied</Code>"
                + "<Message>not authorized to perform: sts:AssumeRole</Message></Error><RequestId>1</RequestId></ErrorResponse>",
                "text/xml",
                statusCode: StatusCodes.Status403Forbidden);
        }

        var credentials = await this.IssueAsync(action == "AssumeRole" ? "ROLE" : "WEB");
        return Results.Text(
            $"""
            <{action}Response xmlns="https://sts.amazonaws.com/doc/2011-06-15/"><{action}Result>
            <AssumedRoleUser><AssumedRoleId>ID:session</AssumedRoleId><Arn>arn:aws:sts::000000000000:assumed-role/role/session</Arn></AssumedRoleUser>
            <Credentials><AccessKeyId>{credentials.AccessKey}</AccessKeyId><SecretAccessKey>{credentials.SecretKey}</SecretAccessKey>
            <SessionToken>{credentials.SessionToken}</SessionToken><Expiration>{this.Expiration()}</Expiration></Credentials>
            </{action}Result><ResponseMetadata><RequestId>1</RequestId></ResponseMetadata></{action}Response>
            """,
            "text/xml");
    }

    private IResult S3(HttpRequest request)
    {
        this.S3Calls.Enqueue(new S3Call(AccessKeyOf(request), request.Headers["x-amz-security-token"].ToString()));
        return Results.Ok();
    }

    /// <summary>Credentials that were handed out.</summary>
    /// <param name="AccessKey">The access key.</param>
    /// <param name="SecretKey">The secret key.</param>
    /// <param name="SessionToken">The session token.</param>
    public sealed record Issued(string AccessKey, string SecretKey, string SessionToken);

    /// <summary>A request to STS.</summary>
    /// <param name="Action">The action.</param>
    /// <param name="AccessKey">Who asked; empty for an unsigned request.</param>
    /// <param name="Form">What was sent.</param>
    public sealed record StsCall(string Action, string AccessKey, IReadOnlyDictionary<string, string> Form);

    /// <summary>A request to S3.</summary>
    /// <param name="AccessKey">Who asked.</param>
    /// <param name="SessionToken">The session token.</param>
    public sealed record S3Call(string AccessKey, string SessionToken);
}
