// <copyright file="Program.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Options;
using Processes.Api;
using Processes.Api.Work;
using Processes.Store;
using Processes.Types;

if (args is ["system" or "types" or "person" or "help" or "--help", ..])
{
    // The same settings as the server: otherwise a key could go into another database than the one the server reads.
    var configuration = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory }).Configuration;
    return await Commands.RunAsync(args, new Settings(configuration), Console.Out);
}

// Settings and relative paths belong to the program and not to the folder it is started from.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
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
services.AddAuthentication(Access.SystemScheme).AddScheme<AuthenticationSchemeOptions, SystemKeyHandler>(Access.SystemScheme, null);
services.AddAuthorizationBuilder()
    .AddPolicy(Access.System, p => p.RequireClaim(Access.SystemClaim))
    .AddPolicy(Access.Publisher, p => p.RequireClaim(Access.PublisherClaim))
    .AddPolicy(Access.Person, p => p.RequireClaim(Access.PersonClaim));

var app = builder.Build();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();

// Whatever was changed can have something to send. The workers would find it anyway, a little later.
app.Use(async (http, next) =>
{
    await next(http);
    if (http.Request.Method != "GET" && http.Response.StatusCode < 300)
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

var settings = app.Services.GetRequiredService<Settings>();
await app.Services.GetRequiredService<ProcessesDatabase>().MigrateAsync();
app.Logger.LogInformation("Tasks are kept in {Database}", settings.DatabaseName);
if (settings.Mail is null)
{
    app.Logger.LogInformation("No mails are sent: Mail:Host isn't set");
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

await app.RunAsync();
return 0;

/// <summary>The task service. Public for tests.</summary>
public partial class Program;
