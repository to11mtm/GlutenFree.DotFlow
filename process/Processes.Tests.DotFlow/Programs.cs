// <copyright file="Programs.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests.DotFlow;

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;

/// <summary>A server as a program of its own, which can be killed without a warning and started again at the same address.</summary>
internal sealed class ServerProgram(string dll, string ready, IReadOnlyDictionary<string, string> settings) : IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };

    // .../process/Processes.Tests.DotFlow/bin/Debug/net10.0
    private static readonly DirectoryInfo Here = new(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));

    private Process? process;

    /// <summary>Gets the top of the repository.</summary>
    public static DirectoryInfo Top => Here.Parent!.Parent!.Parent!.Parent!.Parent!;

    /// <summary>Gets where it is.</summary>
    public string Url { get; } = $"http://127.0.0.1:{FreePort()}";

    /// <summary>Gets what it said, over all its lives.</summary>
    public ConcurrentQueue<string> Said { get; } = new();

    /// <summary>Finds a program that was built with the same configuration as this test.</summary>
    /// <param name="project">Its folder, from the top of the repository.</param>
    /// <param name="name">Its name.</param>
    /// <returns>The file.</returns>
    public static string Find(string project, string name)
    {
        var file = Path.Combine(Top.FullName, project, "bin", Here.Parent!.Name, Here.Name, name + ".dll");
        return File.Exists(file) ? file : throw new FileNotFoundException($"Build it first: dotnet build {project}", file);
    }

    /// <summary>Starts it and waits until it answers.</summary>
    /// <returns>A task.</returns>
    public async Task StartAsync()
    {
        this.process = this.Run(["--urls", this.Url]);
        for (var i = 0; i < 600; i++)
        {
            if (this.process.HasExited)
            {
                break;
            }

            try
            {
                using var response = await Http.GetAsync(this.Url + ready);
                if ((int)response.StatusCode < 500)
                {
                    return;
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                // Not there yet.
            }

            await Task.Delay(100);
        }

        throw new InvalidOperationException($"{Path.GetFileName(dll)} didn't start:\n{string.Join('\n', this.Said.TakeLast(40))}");
    }

    /// <summary>Kills it, as a power cut would.</summary>
    /// <returns>A task.</returns>
    public async Task KillAsync()
    {
        this.process!.Kill(entireProcessTree: true);
        await this.process.WaitForExitAsync();
        this.process.Dispose();
        this.process = null;
    }

    /// <summary>Runs a command of it.</summary>
    /// <param name="args">The command.</param>
    /// <returns>What it said.</returns>
    public async Task<string> CommandAsync(params string[] args)
    {
        using var command = this.Run(args, listen: false);
        var said = command.StandardOutput.ReadToEndAsync();
        var errors = command.StandardError.ReadToEndAsync();
        await command.WaitForExitAsync();
        return command.ExitCode == 0 ? await said : throw new InvalidOperationException(await said + await errors);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (this.process is { HasExited: false } running)
        {
            running.Kill(entireProcessTree: true);
            running.WaitForExit();
        }

        this.process?.Dispose();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private Process Run(string[] args, bool listen = true)
    {
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = Path.GetDirectoryName(dll)!, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(dll);
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        foreach (var (name, value) in settings)
        {
            start.Environment[name.Replace(":", "__", StringComparison.Ordinal)] = value.Replace("{url}", this.Url, StringComparison.Ordinal);
        }

        var started = Process.Start(start)!;
        if (listen)
        {
            started.OutputDataReceived += (_, e) => this.Said.Enqueue(e.Data ?? string.Empty);
            started.ErrorDataReceived += (_, e) => this.Said.Enqueue(e.Data ?? string.Empty);
            started.BeginOutputReadLine();
            started.BeginErrorReadLine();
        }

        return started;
    }
}
