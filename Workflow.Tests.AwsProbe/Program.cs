// <copyright file="Program.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Workflow.Modules;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Cloud;
using Workflow.Modules.Cloud.Builtin;
using Workflow.Modules.Cloud.Configuration;
using Workflow.Persistence.S3;

// Arguments: a configuration file, then steps. Each step writes one line of JSON.
//   store     asks the S3 file storage whether an object is there
//   roundtrip starts the S3 file storage, which creates the bucket, and writes and reads an object
//   module    asks the S3 module the same as "store"
//   wait      lets short-lived credentials expire
const string Key = "probe.txt";

var configuration = new ConfigurationBuilder().AddJsonFile(args[0]).Build();
var s3 = configuration.GetSection("S3").Get<S3Configuration>()!;
var services = new ServiceCollection();
services.AddWorkflowModules();
services.AddCloudStorageModules();
services.Configure<CloudStorageOptions>(configuration.GetSection(CloudStorageOptions.SectionName));
await using var provider = services.BuildServiceProvider();
S3BlobStore? store = null;

foreach (var step in args[1..])
{
    string? error = null;
    object? result = null;
    try
    {
        switch (step)
        {
            case "store":
                store ??= new S3BlobStore(s3);
                result = await store.ExistsAsync(Key);
                break;

            case "roundtrip":
                await using (var persistence = new S3PersistenceProvider(s3))
                {
                    await persistence.InitializeAsync();
                    await persistence.Blobs!.PutAsync(Key, new MemoryStream(Encoding.UTF8.GetBytes("signed in")));
                    using var reader = new StreamReader((await persistence.Blobs.GetAsync(Key))!);
                    result = await reader.ReadToEndAsync();
                }

                break;

            case "module":
                var run = await new S3Module().ExecuteAsync(new ModuleExecutionContext
                {
                    Inputs = new Dictionary<string, object?>(),
                    Properties = configuration.GetSection("Module").GetChildren().ToDictionary(p => p.Key, p => (object?)p.Value),
                    Variables = new Dictionary<string, object?>(),
                    Logger = NullLogger.Instance,
                    Services = provider,
                    ExecutionId = Guid.NewGuid(),
                    NodeId = "probe",
                });
                error = run.ErrorMessage;
                result = run.Success ? run.Outputs["exists"] : null;
                break;

            case "wait":
                await Task.Delay(TimeSpan.FromSeconds(4));
                break;
        }
    }
    catch (Exception ex)
    {
        error = $"{ex.GetType().Name}: {ex.Message}";
    }

    Console.WriteLine(JsonSerializer.Serialize(new { step, result = result?.ToString(), error }));
}
