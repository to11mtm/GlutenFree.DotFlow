// <copyright file="SameOrigin.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api.SignIn;

using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

/// <summary>
/// Refuses changes that a page of another site makes with somebody's cookie. Browsers say where a request comes from; whoever says nothing isn't
/// a browser, and has no cookie that somebody else could use.
/// </summary>
internal sealed class SameOrigin(RequestDelegate next, SignInSettings signIn)
{
    public Task InvokeAsync(HttpContext http)
    {
        var request = http.Request;
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method) || this.IsOurs(request))
        {
            return next(http);
        }

        return Problems.Forbidden("otherSite", "This came from a page of another site.").ExecuteAsync(http);
    }

    private bool IsOurs(HttpRequest request)
    {
        if (request.Headers.Origin is { Count: > 0 } origins)
        {
            return origins.All(o => o == $"{request.Scheme}://{request.Host}" || (signIn.PublicUrl is { } url && o == url.GetLeftPart(UriPartial.Authority)));
        }

        return request.Headers["Sec-Fetch-Site"].ToString() is "" or "same-origin" or "none";
    }
}
