// <copyright file="AwsProbe.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Aws;

using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Runs Workflow.Tests.AwsProbe with an environment of its own, as if it was a server in AWS.
/// </summary>
public sealed class AwsProbe : IDisposable
{
    private const string SecurityToken = "AWSSDK.SecurityToken";

    private readonly string folder = Directory.CreateTempSubdirectory("dotflow-aws-").FullName;
    private readonly string url;
    private string program = ProgramFolder();

    /// <summary>
    /// Initializes a new instance of the <see cref="AwsProbe"/> class, with S3 at the stand-in.
    /// </summary>
    /// <param name="standIn">The stand-in for AWS.</param>
    /// <param name="s3Url">Another S3.</param>
    public AwsProbe(AwsStandIn standIn, string? s3Url = null)
    {
        this.url = standIn.Url;
        this.Store = new()
        {
            ["BucketName"] = "probe-bucket",
            ["Region"] = "us-east-1",
            ["EndpointUrl"] = s3Url ?? standIn.Url,
            ["UsePathStyle"] = true,
        };
        this.Connection = new() { ["Id"] = "aws", ["Kind"] = "s3", ["ServiceUrl"] = s3Url ?? standIn.Url };
    }

    /// <summary>Gets the configuration of the S3 file storage.</summary>
    public JsonObject Store { get; }

    /// <summary>Gets the storage connection of the S3 module.</summary>
    public JsonObject Connection { get; }

    /// <summary>Gets the environment.</summary>
    public Dictionary<string, string> Environment { get; } = new();

    /// <summary>Sets the same for the file storage and the module.</summary>
    /// <param name="name">The setting.</param>
    /// <param name="value">Its value.</param>
    /// <returns>This.</returns>
    public AwsProbe With(string name, string value)
    {
        this.Store[name] = value;
        this.Connection[name] = value;
        return this;
    }

    /// <summary>Runs as a container on ECS, or on EKS with Pod Identity.</summary>
    /// <returns>This.</returns>
    public AwsProbe InContainer()
    {
        this.Environment["AWS_CONTAINER_CREDENTIALS_FULL_URI"] = $"{this.url}/container";
        this.Environment["AWS_CONTAINER_AUTHORIZATION_TOKEN"] = AwsStandIn.ContainerToken;
        return this;
    }

    /// <summary>Runs as a pod on EKS with a service account's role.</summary>
    /// <param name="roleArn">The role.</param>
    /// <param name="token">The pod's token.</param>
    /// <returns>This.</returns>
    public AwsProbe AsServiceAccount(string roleArn, string token)
    {
        var file = Path.Combine(this.folder, "token");
        File.WriteAllText(file, token);
        this.Environment["AWS_WEB_IDENTITY_TOKEN_FILE"] = file;
        this.Environment["AWS_ROLE_ARN"] = roleArn;
        return this;
    }

    /// <summary>Runs a copy of the program that was built without AWSSDK.SecurityToken.</summary>
    /// <returns>This.</returns>
    public AwsProbe WithoutSecurityToken()
    {
        var copy = Directory.CreateDirectory(Path.Combine(this.folder, "program")).FullName;
        foreach (var file in Directory.GetFiles(this.program).Where(f => Path.GetFileName(f) != $"{SecurityToken}.dll"))
        {
            File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
        }

        var depsFile = Path.Combine(copy, "Workflow.Tests.AwsProbe.deps.json");
        var deps = JsonNode.Parse(File.ReadAllText(depsFile))!;
        var target = deps["targets"]!.AsObject().Single().Value!.AsObject();
        var package = target.Single(p => p.Key.StartsWith($"{SecurityToken}/", StringComparison.Ordinal)).Key;
        target.Remove(package);
        deps["libraries"]!.AsObject().Remove(package);
        foreach (var library in target)
        {
            library.Value!["dependencies"]?.AsObject().Remove(SecurityToken);
        }

        File.WriteAllText(depsFile, deps.ToJsonString());
        this.program = copy;
        return this;
    }

    /// <summary>Runs the program.</summary>
    /// <param name="steps">What to do; see the program.</param>
    /// <returns>What each step gave.</returns>
    public async Task<Step[]> RunAsync(params string[] steps)
    {
        var file = Path.Combine(this.folder, "probe.json");
        await File.WriteAllTextAsync(file, new JsonObject
        {
            ["S3"] = this.Store.DeepClone(),
            ["Workflow"] = new JsonObject
            {
                ["CloudStorage"] = new JsonObject { ["Connections"] = new JsonArray(this.Connection.DeepClone()) },
            },
            ["Module"] = new JsonObject
            {
                ["operation"] = "exists",
                ["storageConnectionId"] = "aws",
                ["bucket"] = "probe-bucket",
                ["key"] = "probe.txt",
            },
        }.ToJsonString());

        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(Path.Combine(this.program, "Workflow.Tests.AwsProbe.dll"));
        start.ArgumentList.Add(file);
        foreach (var step in steps)
        {
            start.ArgumentList.Add(step);
        }

        // Nothing of the developer's own AWS settings.
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("AWS_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            start.Environment.Remove(name);
        }

        start.Environment["AWS_SHARED_CREDENTIALS_FILE"] = Path.Combine(this.folder, "none");
        start.Environment["AWS_CONFIG_FILE"] = Path.Combine(this.folder, "none");
        start.Environment["AWS_EC2_METADATA_DISABLED"] = "true";
        start.Environment["AWS_REGION"] = "us-east-1";
        start.Environment["AWS_ENDPOINT_URL_STS"] = $"{this.url}/sts";
        foreach (var (name, value) in this.Environment)
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"The probe ended with {process.ExitCode}: {await errors}");
            }

            return (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => JsonSerializer.Deserialize<Step>(line, JsonSerializerOptions.Web)!)
                .Where(step => step.Name != "wait")
                .ToArray();
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        try
        {
            Directory.Delete(this.folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Windows may still hold a file of the program that just ended.
        }
    }

    // .../<test project>/bin/<configuration>/net10.0/ has the program's own folder next to it.
    private static string ProgramFolder()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var root = output.Parent!.Parent!.Parent!.Parent!.FullName;
        return Path.Combine(root, "Workflow.Tests.AwsProbe", "bin", output.Parent.Name, output.Name);
    }

    /// <summary>What a step gave.</summary>
    /// <param name="Name">The step.</param>
    /// <param name="Result">What came back.</param>
    /// <param name="Error">Why it failed.</param>
    public sealed record Step(
        [property: System.Text.Json.Serialization.JsonPropertyName("step")] string Name,
        string? Result,
        string? Error);
}
