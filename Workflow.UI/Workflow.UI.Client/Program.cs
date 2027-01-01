// <copyright file="Program.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using System;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Workflow.UI.Client.Api;

var builder = WebAssemblyHostBuilder.CreateDefault(args);

// ⚙️ Phase 3.3.a.0 — API options (BaseUrl from appsettings; defaults to the app's own origin)~
var apiOptions = new ApiClientOptions();
builder.Configuration.GetSection("Api").Bind(apiOptions);
if (string.IsNullOrWhiteSpace(apiOptions.BaseUrl))
{
    apiOptions.BaseUrl = builder.HostEnvironment.BaseAddress;
}

builder.Services.AddSingleton(apiOptions);

// 🔐 Auth state + the delegating handler that stamps the credential onto REST calls~
builder.Services.AddSingleton<AuthState>();
builder.Services.AddTransient<AuthMessageHandler>();

// Signs in and renews tokens. One for the whole app, so that a token is renewed once; and with a client of
// its own, because the stamped one below asks it for the token.
builder.Services.AddHttpClient("auth", client => client.BaseAddress = new Uri(apiOptions.BaseUrl.TrimEnd('/') + "/"));
builder.Services.AddSingleton(sp => new SessionClient(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("auth"),
    sp.GetRequiredService<AuthState>(),
    sp.GetRequiredService<Workflow.UI.Client.Services.ILocalStorage>()));

// 🌐 A single auth-stamped HttpClient pointed at the API, shared by the typed clients~
builder.Services.AddHttpClient("api", client => client.BaseAddress = new Uri(apiOptions.BaseUrl.TrimEnd('/') + "/"))
    .AddHttpMessageHandler<AuthMessageHandler>();

builder.Services.AddScoped(sp =>
    new WorkflowsClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("api")));
builder.Services.AddScoped(sp =>
    new ModulesClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("api")));
builder.Services.AddScoped(sp =>
    new ExecutionsClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("api")));
builder.Services.AddScoped(sp =>
    new SystemClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("api")));
builder.Services.AddScoped(sp =>
    new ScriptsClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("api")));
builder.Services.AddScoped(sp =>
    new DatabaseLinqClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("api")));
builder.Services.AddScoped(sp =>
    new VariablesClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("api")));
builder.Services.AddScoped(sp =>
    new ScriptApprovalsClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("api")));
builder.Services.AddScoped(sp =>
    new OutboundHttpClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("api")));
builder.Services.AddScoped(sp =>
    new TrustedPublishersClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("api")));

builder.Services.AddScoped(sp =>
    new WaitsClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("api")));
builder.Services.AddScoped(sp =>
    new MessageSourcesClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("api")));
builder.Services.AddScoped(sp =>
    new MessageConnectionsClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("api")));

// 🔔 App services: toasts + localStorage~
builder.Services.AddScoped<Workflow.UI.Client.Services.ToastService>();
builder.Services.AddSingleton<Workflow.UI.Client.Services.ILocalStorage, Workflow.UI.Client.Services.BrowserLocalStorage>();
builder.Services.AddScoped<Workflow.UI.Client.Services.IFileDownloader, Workflow.UI.Client.Services.BrowserFileDownloader>();
builder.Services.AddScoped<Workflow.UI.Client.Services.PaletteDragState>();
builder.Services.AddScoped<Workflow.UI.Client.Designer.State.DesignerClipboard>();
builder.Services.AddScoped<Workflow.UI.Client.Scripts.State.ScriptStudioHandoff>();
builder.Services.AddScoped<Workflow.UI.Client.Linq.State.LinqStudioHandoff>();
builder.Services.AddScoped<Workflow.UI.Client.Designer.State.WorkflowImportHandoff>();
builder.Services.AddScoped<Workflow.UI.Client.Execution.State.MonitorState>();

// 📡 Real-time hub client (SignalR)~
builder.Services.AddScoped(sp => new RealTimeClient(
    sp.GetRequiredService<ApiClientOptions>(),
    sp.GetRequiredService<SessionClient>()));

var host = builder.Build();

// Before RunAsync, so before any page: pages send their first requests as soon as they render.
await Workflow.UI.Client.Services.SavedCredential.RestoreAsync(
    host.Services.GetRequiredService<AuthState>(),
    host.Services.GetRequiredService<Workflow.UI.Client.Services.ILocalStorage>());

await host.RunAsync();
