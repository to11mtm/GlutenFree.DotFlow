// <copyright file="DemoTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests.Api;

using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Processes.Api.Demo;
using Processes.Store;

/// <summary>The one command to try this out: the real program, used as somebody new uses it.</summary>
public sealed class DemoTests
{
    [Fact]
    public async Task OneCommand_AndAnnaApprovesTheImport_AndTheOtherSystemGoesOn()
    {
        using var program = Program(["demo", "--again", "--port", $"{FreePort()}"]);
        try
        {
            var said = string.Empty;
            while (!said.Contains("Ctrl+C", StringComparison.Ordinal))
            {
                said += await program.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60)) ?? throw new InvalidOperationException(said + await program.StandardError.ReadToEndAsync());
            }

            var url = Regex.Match(said, "http://localhost:[0-9]+").Value;
            using var browser = new HttpClient { BaseAddress = new Uri(url) };
            var html = await browser.GetStringAsync("/");
            html = await SendAsync(browser, "/sign-in", html, "choose", ("Person", "local:anna"));
            html.Should().Contain("1 task waits for you");
            var task = Regex.Match(html, "/tasks/[0-9a-f-]{36}").Value;
            html = await browser.GetStringAsync(task);
            html = await SendAsync(browser, task, html, "answer", ("Outcome", "approve"), ("Content", Regex.Match(html, "sha256:[^\"]+").Value));
            html.Should().Contain("Your answer is saved");
            await EventuallyAsync(browser, "Loading 4,212 prices.");

            html = await browser.GetStringAsync("/demo");
            await SendAsync(browser, "/demo", html, "happen", ("What", "few"));
            await SendAsync(browser, "/demo", html, "happen", ("What", "build"));
            await EventuallyAsync(browser, "without asking");
            await EventuallyAsync(browser, "a newer one took its place");
        }
        finally
        {
            program.Kill(entireProcessTree: true);
            await program.WaitForExitAsync();
        }
    }

    [Theory]
    [InlineData("--port")]
    [InlineData("--port", "99999")]
    [InlineData("--what")]
    public void ACommandThatCantBeRead_SaysHow(params string[] more)
    {
        using var said = new StringWriter();
        Demo.Prepare(["demo", .. more], said).Should().BeNull();
        said.ToString().Should().Contain("--again");
    }

    [Fact]
    public async Task WithoutTheDemo_ThereIsNothingOfIt()
    {
        await using var server = new TestServer(("Database:Kind", "sqlite"), ("Database:File", Path.Combine(Path.GetTempPath(), $"processes-{Guid.NewGuid():N}", "p.db")), ("Systems:dotflow:Key", "prk_" + new string('x', 40)));
        Directory.CreateDirectory(Path.GetDirectoryName(server.Setting("Database:File"))!);
        try
        {
            using var anna = server.Person("local:anna");
            (await anna.GetAsync("/demo")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await anna.PostAsync(Demo.AnswerPath + "x", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await anna.GetStringAsync("/")).Should().NotContain("The other system");
            (await new PeopleStore(server.Database, "default").ListAsync(10)).Should().BeEmpty();

            // A key from the settings, as containers use it.
            using var system = server.CreateClient();
            system.DefaultRequestHeaders.Authorization = new("Bearer", "prk_" + new string('x', 40));
            (await system.Get("/api/v1/types")).Status.Should().Be(200);
        }
        finally
        {
            await server.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(Path.GetDirectoryName(server.Setting("Database:File"))!, recursive: true);
        }
    }

    private static Process Program(IEnumerable<string> args)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args.Prepend(typeof(Processes.Api.TaskList).Assembly.Location))
        {
            start.ArgumentList.Add(arg);
        }

        return Process.Start(start)!;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<string> SendAsync(HttpClient browser, string to, string html, string form, params (string Name, string Value)[] fields)
    {
        var secret = Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        using var content = new FormUrlEncodedContent(fields.Append(("_handler", form)).Append(("__RequestVerificationToken", secret)).Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2)));
        using var response = await browser.PostAsync(to, content);
        return await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync();
    }

    private static async Task EventuallyAsync(HttpClient browser, string text)
    {
        for (var i = 0; i < 100; i++)
        {
            if (WebUtility.HtmlDecode(await browser.GetStringAsync("/demo")).Contains(text, StringComparison.Ordinal))
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"The other system never said: {text}");
    }
}
