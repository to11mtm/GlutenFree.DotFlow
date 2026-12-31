// <copyright file="Receivers.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests.Api;

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MimeKit;

/// <summary>Stands in for DotFlow: takes answers over real HTTP, and answers what a test wants.</summary>
internal sealed class Caller : IAsyncDisposable
{
    private readonly WebApplication app;

    private Caller(WebApplication app) => this.app = app;

    public ConcurrentQueue<(string Path, string Id, JsonElement Body)> Got { get; } = new();

    /// <summary>Gets or sets what it answers.</summary>
    public int Status { get; set; } = 202;

    /// <summary>Gets or sets what happens before it answers.</summary>
    public Action? Before { get; set; }

    public string Url => this.app.Urls.Single() + "/";

    public static async Task<Caller> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        var caller = new Caller(app);
        app.Map("/{**path}", async (HttpContext http) =>
        {
            var body = await JsonDocument.ParseAsync(http.Request.Body);
            caller.Got.Enqueue((http.Request.Path, http.Request.Headers["X-Processes-Message-Id"].ToString(), body.RootElement.Clone()));
            caller.Before?.Invoke();
            http.Response.StatusCode = caller.Status;
            if (caller.Status == 302)
            {
                http.Response.Headers.Location = "/elsewhere";
            }
        });
        await app.StartAsync();
        return caller;
    }

    public ValueTask DisposeAsync() => this.app.DisposeAsync();
}

/// <summary>A mail server that keeps what it gets, and refuses the addresses a test names.</summary>
internal sealed class MailBox : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();

    public MailBox()
    {
        this.listener.Start();
        _ = this.AcceptAsync();
    }

    public ConcurrentQueue<MimeMessage> Got { get; } = new();

    public ConcurrentDictionary<string, string> Refuse { get; } = new();

    /// <summary>Gets or sets a value indicating whether it hangs up at once.</summary>
    public bool Down { get; set; }

    public int Port => ((IPEndPoint)this.listener.LocalEndpoint).Port;

    public IEnumerable<string> To => this.Got.Select(m => m.To.Mailboxes.Single().Address);

    public void Dispose()
    {
        this.stop.Cancel();
        this.listener.Dispose();
        this.stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!this.stop.IsCancellationRequested)
        {
            try
            {
                _ = this.TalkAsync(await this.listener.AcceptTcpClientAsync(this.stop.Token));
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }
        }
    }

    private async Task TalkAsync(TcpClient client)
    {
        using var hold = client;
        if (this.Down)
        {
            return;
        }

        using var reader = new StreamReader(client.GetStream(), Encoding.UTF8);
        await using var writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\r\n" };
        await writer.WriteLineAsync("220 test");
        while (await reader.ReadLineAsync() is { } line)
        {
            var answer = "250 ok";
            if (line.StartsWith("RCPT", StringComparison.OrdinalIgnoreCase) && this.Refuse.FirstOrDefault(r => line.Contains(r.Key, StringComparison.Ordinal)) is { Value: { } why })
            {
                answer = why;
            }
            else if (line.StartsWith("DATA", StringComparison.OrdinalIgnoreCase))
            {
                await writer.WriteLineAsync("354 go on");
                var text = new StringBuilder();
                while (await reader.ReadLineAsync() is { } part && part != ".")
                {
                    text.Append(part.StartsWith('.') ? part[1..] : part).Append("\r\n");
                }

                this.Got.Enqueue(await MimeMessage.LoadAsync(new MemoryStream(Encoding.UTF8.GetBytes(text.ToString()))));
            }
            else if (line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase))
            {
                await writer.WriteLineAsync("221 bye");
                return;
            }

            await writer.WriteLineAsync(answer);
        }
    }
}
