// <copyright file="SessionEndpoints.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Api.V1;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Workflow.Api.Auth;

/// <summary>The body of <c>POST /api/v1/auth/token</c>.</summary>
/// <param name="ApiKey">The raw API key.</param>
public sealed record SignInRequest(string? ApiKey);

/// <summary>The body of <c>POST /api/v1/auth/refresh</c>.</summary>
/// <param name="RefreshToken">The refresh token of the last sign-in or refresh.</param>
public sealed record RefreshRequest(string? RefreshToken);

/// <summary>Signing in with an API key. Open to everyone: what is in the body is the credential.</summary>
public static class SessionEndpoints
{
    /// <summary>Maps the endpoints.</summary>
    /// <param name="app">The endpoint route builder.</param>
    /// <returns>The same <paramref name="app"/> for chaining.</returns>
    public static IEndpointRouteBuilder MapSessionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapV1Group();
        group.MapPost("/auth/token", (SignInRequest body, SessionTokens tokens, HttpContext http)
                => Answer(http, tokens.SignIn(body.ApiKey), "The API key is not valid."))
            .WithName("SignIn")
            .WithTags("Auth")
            .WithSummary("Exchange an API key for a short-lived access token and a refresh token")
            .Produces<SessionTokenResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .AllowAnonymous();

        group.MapPost("/auth/refresh", (RefreshRequest body, SessionTokens tokens, HttpContext http)
                => Answer(http, tokens.Refresh(body.RefreshToken), "The session has ended. Sign in again."))
            .WithName("RefreshSession")
            .WithTags("Auth")
            .WithSummary("Exchange a refresh token for a new pair of tokens")
            .Produces<SessionTokenResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .AllowAnonymous();
        return app;
    }

    private static IResult Answer(HttpContext http, SessionTokenResponse? tokens, string refusal)
    {
        http.Response.Headers.CacheControl = "no-store";
        return tokens is null
            ? Results.Problem(refusal, statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized")
            : Results.Ok(tokens);
    }
}
