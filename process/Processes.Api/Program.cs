// <copyright file="Program.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Options;
using Processes.Api;
using Processes.Api.Demo;
using Processes.Api.Pages;
using Processes.Api.SignIn;
using Processes.Api.Work;
using Processes.Store;
using Processes.Types;

if (args is ["system" or "types" or "person" or "help" or "--help", ..])
{
    // The same settings as the server: otherwise a key could go into another database than the one the server reads.
    var configuration = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory }).Configuration;
    return await Commands.RunAsync(args, new Settings(configuration), Console.Out);
}

Dictionary<string, string?>? demo = null;
if (args is ["demo", ..])
{
    demo = Demo.Prepare(args, Console.Out);
    if (demo is null)
    {
        return 1;
    }

    args = [];
}

// Settings and relative paths belong to the program and not to the folder it is started from.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
if (demo is not null)
{
    builder.Configuration.AddInMemoryCollection(demo);
}

var services = builder.Services;
services.AddSingleton<Settings>();
services.AddSingleton(s => s.GetRequiredService<Settings>().Database());
services.AddSingleton<SystemStore>();
services.AddSingleton<TypeCatalog>();
services.AddSingleton<AnswerAddresses>();
services.AddSingleton(TimeProvider.System);
services.AddSingleton<IXmlRepository, ServerKeys>();
services.AddDataProtection().SetApplicationName("Processes");
services.AddSingleton<IConfigureOptions<KeyManagementOptions>>(s => new ConfigureOptions<KeyManagementOptions>(o => o.XmlRepository = s.GetRequiredService<IXmlRepository>()));
services.AddSingleton<Bell>();
services.AddHttpClient(AnswerWorker.Client, c =>
{
    c.Timeout = TimeSpan.FromSeconds(10);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("Processes");
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }).RemoveAllLoggers();
services.AddSingleton<AnswerWorker>().AddHostedService(s => s.GetRequiredService<AnswerWorker>());
services.AddSingleton<MailSplitter>().AddHostedService(s => s.GetRequiredService<MailSplitter>());
services.AddSingleton<MailWorker>().AddHostedService(s => s.GetRequiredService<MailWorker>());
services.AddSingleton<DueWorker>().AddHostedService(s => s.GetRequiredService<DueWorker>());
services.AddProblemDetails(o => o.CustomizeProblemDetails = Problems.Explain);

// The same everywhere: otherwise a wrong request is an error of the server on a developer's computer, and has no explanation elsewhere.
services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
services.Configure<ExceptionHandlerOptions>(o =>
{
    o.StatusCodeSelector = e => e is BadHttpRequestException wrong ? wrong.StatusCode : StatusCodes.Status500InternalServerError;

    // The caller is told. In the log it would look like an error of the server, and hide real ones.
    o.SuppressDiagnosticsCallback = c => c.Exception is BadHttpRequestException;
});
services.ConfigureHttpJsonOptions(o =>
{
    // A setting that is spelled wrong is an error and not ignored: "subjekt" would let an old file replace a new one.
    o.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
    o.SerializerOptions.AllowDuplicateProperties = false;
    o.SerializerOptions.RespectNullableAnnotations = true;
    o.SerializerOptions.RespectRequiredConstructorParameters = true;
    o.SerializerOptions.MaxDepth = 32;
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});
services.AddSingleton<SignInStore>().AddSingleton<Passwords>().AddSingleton<Sessions>().AddSingleton<TaskDesk>().AddSingleton<PeopleDesk>().AddSingleton<PeopleStoreOf>().AddSingleton<PendingWork>();
services.AddRazorComponents();
if (builder.Configuration.GetValue("Demo:Caller", false))
{
    services.AddHttpClient();
    services.AddSingleton<DemoCaller>();
}

var signIn = new SignInSettings(builder.Configuration);
services.AddSingleton(signIn);
var isSecure = signIn.PublicUrl?.Scheme == "https";
services.AddAntiforgery(o =>
{
    o.Cookie.Name = isSecure ? "__Host-processes-form" : "processes-form";
    o.Cookie.SecurePolicy = isSecure ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
    o.SuppressXFrameOptionsHeader = true; // ours is stricter
});
var authentication = services.AddAuthentication(Access.AnyScheme)
    .AddPolicyScheme(Access.AnyScheme, null, o => o.ForwardDefaultSelector = http => http.Request.Headers.ContainsKey("Authorization") ? Access.SystemScheme : Sessions.Scheme)
    .AddScheme<AuthenticationSchemeOptions, SystemKeyHandler>(Access.SystemScheme, null)
    .AddCookie(Sessions.Scheme, o =>
    {
        // With this beginning, browsers only take it from this very host and over https.
        o.Cookie.Name = isSecure ? "__Host-processes" : "processes";
        o.Cookie.Path = "/";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.SecurePolicy = isSecure ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        o.ExpireTimeSpan = TimeSpan.FromHours(signIn.Hours);
        o.SlidingExpiration = false;
        o.Events.OnValidatePrincipal = c => c.HttpContext.RequestServices.GetRequiredService<Sessions>().ValidateAsync(c);
        o.Events.OnRedirectToLogin = c =>
        {
            if (Site.IsForPrograms(c.HttpContext))
            {
                return Say(c, StatusCodes.Status401Unauthorized);
            }

            // Back to where they wanted to go, unless they sent something: that is lost, and has to be looked at again.
            var to = HttpMethods.IsGet(c.Request.Method) && c.Request.Path != "/" ? "?returnTo=" + Uri.EscapeDataString(c.Request.Path + c.Request.QueryString) : string.Empty;
            c.Response.Redirect("/sign-in" + to);
            return Task.CompletedTask;
        };
        o.Events.OnRedirectToAccessDenied = c => Say(c, StatusCodes.Status403Forbidden);

        static Task Say(Microsoft.AspNetCore.Authentication.RedirectContext<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions> context, int status)
        {
            context.Response.StatusCode = status;
            return Task.CompletedTask;
        }
    });
foreach (var sso in signIn.Sso)
{
    authentication.AddSso(sso, signIn.PublicUrl!);
}

if (signIn.Windows)
{
    authentication.AddNegotiate();
}

services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // Looking at the page guesses nothing, and many people can share an address in the morning.
    o.AddPolicy(SignInRoutes.Limit, http => HttpMethods.IsGet(http.Request.Method) ? RateLimitPartition.GetNoLimiter(string.Empty) : RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? string.Empty,
        _ => new FixedWindowRateLimiterOptions { PermitLimit = signIn.TriesPerMinute, Window = TimeSpan.FromMinutes(1) }));
});

// Whom to believe about where a request comes from. Without this, all people behind a proxy share one limit for wrong passwords.
services.Configure<ForwardedHeadersOptions>(o =>
{
    o.KnownProxies.Clear();
    o.KnownIPNetworks.Clear();
    foreach (var proxy in builder.Configuration.GetSection("Proxy:Trusted").GetChildren().Select(c => c.Value).OfType<string>())
    {
        o.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;
        o.KnownProxies.Add(System.Net.IPAddress.TryParse(proxy, out var address) ? address : throw new InvalidOperationException($"Proxy:Trusted has '{proxy}'. Write the address of the proxy, such as 10.0.0.5."));
    }
});
services.AddAuthorizationBuilder()
    .AddPolicy(Access.System, p => p.RequireClaim(Access.SystemClaim))
    .AddPolicy(Access.Publisher, p => p.RequireClaim(Access.PublisherClaim))
    .AddPolicy(Access.Person, p => p.RequireClaim(Access.PersonClaim))
    .AddPolicy(Access.Administrator, p => p.RequireClaim(Access.PersonClaim).RequireClaim(Access.RoleClaim, Access.Administrator));
if (signIn.Windows)
{
    services.AddAuthorizationBuilder().AddPolicy(Access.WindowsUser, p => p.AddAuthenticationSchemes(Microsoft.AspNetCore.Authentication.Negotiate.NegotiateDefaults.AuthenticationScheme).RequireAuthenticatedUser());
}

var app = builder.Build();
app.UseForwardedHeaders();
if (isSecure)
{
    // A proxy in front takes https and passes on http. What counts is what people's browsers see, also if the proxy doesn't say so.
    app.Use((http, next) =>
    {
        http.Request.Scheme = "https";
        return next(http);
    });
}

// Programs get what went wrong as JSON, and people as a page.
app.UseWhen(Site.IsForPrograms, b => b.UseExceptionHandler().UseStatusCodePages());
app.UseWhen(http => !Site.IsForPrograms(http), b => b.UseExceptionHandler("/problem/500", createScopeForErrors: true).UseStatusCodePagesWithReExecute("/problem/{0}", createScopeForStatusCodePages: true).Use(next => http => Site.ProtectAsync(http, next)));
app.UseMiddleware<SameOrigin>();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.Use((http, next) =>
{
    if (http.Features.Get<Microsoft.AspNetCore.Antiforgery.IAntiforgeryValidationFeature>() is not { IsValid: false } || HttpMethods.IsGet(http.Request.Method))
    {
        return next(http);
    }

    // Without a text of its own, so that our page explains it.
    http.Response.StatusCode = StatusCodes.Status400BadRequest;
    return Task.CompletedTask;
});

// Whatever was changed can have something to send. The workers would find it anyway, a little later. A page answers with 302 after a change.
app.Use(async (http, next) =>
{
    await next(http);
    if (http.Request.Method != "GET" && http.Response.StatusCode < 400)
    {
        http.RequestServices.GetRequiredService<Bell>().Ring();
    }
});
app.MapGet("/health/live", () => Results.Ok(new { status = "ok" })).AllowAnonymous();
app.MapGet("/health/ready", async (ProcessesDatabase database, CancellationToken ct) =>
{
    await new TypeStore(database, "-").CurrentAsync("-", ct);
    return Results.Ok(new { status = "ok" });
}).AllowAnonymous();
app.MapSystemRoutes();
app.MapPersonRoutes();
app.MapSignInRoutes(signIn);
app.MapPeopleRoutes(signIn);
app.MapAdminRoutes();
app.MapSite();
var caller = app.Services.GetService<DemoCaller>();
if (caller is not null)
{
    app.MapDemo();
}

app.MapRazorComponents<App>();
app.MapPost("/sign-out", async (HttpContext http, Sessions sessions) =>
{
    await sessions.EndAsync(http);
    return Results.LocalRedirect("/sign-in");
}).RequireAuthorization(Access.Person);

var settings = app.Services.GetRequiredService<Settings>();
await app.Services.GetRequiredService<ProcessesDatabase>().MigrateAsync();
app.Logger.LogInformation("Tasks are kept in {Database}", settings.DatabaseName);
if (settings.Mail is null)
{
    app.Logger.LogInformation("No mails are sent: Mail:Host isn't set");
}

foreach (var system in builder.Configuration.GetSection("Systems").GetChildren())
{
    // For containers and scripts, which can't read a key off a screen.
    await app.Services.GetRequiredService<SystemStore>().EnsureAsync(settings.Tenant, system.Key, system["Key"] ?? string.Empty, TimeProvider.System.GetUtcNow());
}

if (settings.TypesFolder is { } folder)
{
    foreach (var (name, source) in TypeFolder.Read(folder))
    {
        var result = await app.Services.GetRequiredService<TypeCatalog>().PublishAsync(settings.Tenant, null, source, "file", TimeProvider.System.GetUtcNow(), default);
        foreach (var problem in result.Problems)
        {
            app.Logger.Log(problem.IsWarning ? LogLevel.Warning : LogLevel.Error, "Task type {Folder}, {Where}: {Text}", name, problem.Where, problem.Text);
        }

        if (result.Version is null)
        {
            // Going on with an old version, or none, would look as if the change had worked.
            throw new InvalidOperationException($"The task type in '{name}' can't be used. The log says why.");
        }

        if (result.IsNew)
        {
            app.Logger.LogInformation("Task type {Folder} is published as version {Version}", name, result.Version);
        }
    }
}

if (signIn.None)
{
    app.Logger.LogWarning("Nobody has to sign in (SignIn:None). Answers are kept as not verified. This is for trying it out{Where}", signIn.NoneFromAnywhere ? ", and works from any computer that reaches this one" : string.Empty);
}

var isNew = builder.Configuration.GetValue("Demo:People", false) && await Demo.AddPeopleAsync(app.Services.GetRequiredService<ProcessesDatabase>(), settings.Tenant, TimeProvider.System.GetUtcNow());
if (caller is not null)
{
    app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
    {
        try
        {
            await caller.StartAsync(new Uri(app.Urls.First()));
            if (isNew)
            {
                await caller.ImportAsync(4212, "local:sam");
                await caller.ReleaseAsync("local:sam");
            }

            await Console.Out.WriteLineAsync($"{Environment.NewLine}  Open {app.Urls.First()} and choose who you are.{Environment.NewLine}  Ctrl+C ends the demo. What you did is kept; demo --again begins from the start.{Environment.NewLine}");
        }
        catch (HttpRequestException e)
        {
            app.Logger.LogError(e, "The demo couldn't be prepared");
        }
    }));
}

if (signIn.Accounts && signIn.Administrators.Any(g => g.Provider == SignInStore.Local) && !await app.Services.GetRequiredService<SignInStore>().HasAccountsAsync(settings.Tenant))
{
    // No password that everybody knows, but a link that works once.
    var token = await app.Services.GetRequiredService<SignInStore>().InviteAsync(settings.Tenant, null, app.Services.GetRequiredService<TimeProvider>().GetUtcNow(), TimeSpan.FromDays(1), "server");
    app.Lifetime.ApplicationStarted.Register(() => app.Logger.LogWarning(
        "There is no administrator yet. Whoever opens this link first becomes it, within a day: {Link}",
        PeopleRoutes.Welcome(signIn.PublicUrl ?? new Uri((app.Urls.FirstOrDefault() ?? "http://localhost").Replace("*", "localhost", StringComparison.Ordinal).Replace("+", "localhost", StringComparison.Ordinal).TrimEnd('/') + "/"), token)));
}

await app.RunAsync();
return 0;

/// <summary>The task service. Public for tests.</summary>
public partial class Program;
