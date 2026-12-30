// <copyright file="Site.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api.Pages;

using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>What all pages have in common: the look, the script, and what browsers may do with them.</summary>
internal static class Site
{
    private static readonly (byte[] Content, string Path) Css = Read("site.css");
    private static readonly (byte[] Content, string Path) Js = Read("site.js");

    public static string CssPath => Css.Path;

    public static string JsPath => Js.Path;

    /// <summary>Says whether a request is for programs. They get JSON, and people get pages.</summary>
    /// <param name="http">The request.</param>
    /// <returns>Whether it is.</returns>
    public static bool IsForPrograms(HttpContext http) => http.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) || http.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase);

    public static void MapSite(this IEndpointRouteBuilder app)
    {
        foreach (var ((content, path), kind) in new[] { (Css, "text/css"), (Js, "text/javascript") })
        {
            app.MapGet(path, (HttpContext http) =>
            {
                // The name changes with the content, so it can be kept for ever.
                http.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                return Results.Bytes(content, kind + "; charset=utf-8");
            }).AllowAnonymous();
        }
    }

    /// <summary>Tells browsers what isn't allowed: scripts and pictures from elsewhere, and showing these pages inside others, where somebody could be led to click "Approve".</summary>
    /// <param name="http">The request.</param>
    /// <param name="next">What comes next.</param>
    /// <returns>A task.</returns>
    public static Task ProtectAsync(HttpContext http, RequestDelegate next)
    {
        // The page about a problem is only shown. After a form it would otherwise look for that form, and say 400 to everything.
        if (http.Request.Path.StartsWithSegments("/problem", StringComparison.OrdinalIgnoreCase)
            && (http.Features.Get<IStatusCodeReExecuteFeature>() is not null || http.Features.Get<IExceptionHandlerPathFeature>() is not null))
        {
            http.Request.Method = HttpMethods.Get;
        }

        var headers = http.Response.Headers;
        headers.ContentSecurityPolicy = "default-src 'none'; style-src 'self'; script-src 'self'; img-src data:; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
        headers.XFrameOptions = "DENY";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "same-origin";
        headers.CacheControl = "no-store";
        return next(http);
    }

    private static (byte[] Content, string Path) Read(string name)
    {
        using var from = typeof(Site).Assembly.GetManifestResourceStream(name)!;
        using var to = new MemoryStream();
        from.CopyTo(to);
        var content = to.ToArray();
        return (content, $"/site/{Convert.ToHexStringLower(SHA256.HashData(content))[..12]}/{name}");
    }
}
