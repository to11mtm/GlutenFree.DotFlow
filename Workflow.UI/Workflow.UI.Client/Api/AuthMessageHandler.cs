// <copyright file="AuthMessageHandler.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.UI.Client.Api;

using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// 🔐 Phase 3.3.a.0 — A <see cref="DelegatingHandler"/> that stamps the current token from
/// <see cref="SessionClient"/> onto every REST request as <c>Authorization: Bearer</c> (D9)~ ✨.
/// </summary>
public sealed class AuthMessageHandler : DelegatingHandler
{
    private readonly SessionClient session;

    /// <summary>Initializes a new instance of the <see cref="AuthMessageHandler"/> class~ 🔐.</summary>
    /// <param name="session">Where the token comes from.</param>
    public AuthMessageHandler(SessionClient session) => this.session = session;

    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var token = await this.session.GetTokenAsync(cancellationToken);
        if (token is null)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await base.SendAsync(request, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Unauthorized
            || await this.session.ReplaceAsync(token, cancellationToken) is not { } other
            || !CanSendAgain(request.Content))
        {
            return response;
        }

        response.Dispose();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", other);
        return await base.SendAsync(request, cancellationToken);
    }

    /// <summary>An upload reads its stream once; everything else the clients send is kept in memory.</summary>
    private static bool CanSendAgain(HttpContent? content) => content is not (StreamContent or MultipartContent);
}
