// <copyright file="CloudModuleUnitTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Modules.Cloud;

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Amazon.S3;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Workflow.Modules;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Cloud;
using Workflow.Modules.Cloud.Abstractions;
using Workflow.Modules.Cloud.Builtin;
using Workflow.Modules.Validation;
using Xunit;

/// <summary>
/// ☁️ Phase 2.5.b.1 — metadata / validation / DI-guard tests for the cloud modules
/// (no live network calls; the MinIO/Azurite matrix lives in Workflow.Tests.Integration)~ ✨.
/// </summary>
public sealed class CloudModuleUnitTests
{
    private readonly S3Module s3 = new();
    private readonly AzureBlobModule azure = new();

    private static ModuleExecutionContext Context(Dictionary<string, object?> props, IServiceProvider services)
        => new()
        {
            Inputs = new Dictionary<string, object?>(),
            Properties = props,
            Variables = new Dictionary<string, object?>(),
            Logger = NullLogger.Instance,
            Services = services,
            ExecutionId = Guid.NewGuid(),
            NodeId = "cloud-node-1",
        };

    private static ServiceProvider FullServices()
    {
        var sc = new ServiceCollection();
        sc.AddWorkflowModules();      // path validator (for localPath checks)
        sc.AddCloudStorageModules();  // registry + factory
        return sc.BuildServiceProvider();
    }

    [Fact]
    public void S3Module_Metadata_IsValid()
    {
        this.s3.ModuleId.Should().Be("builtin.cloud.s3");
        this.s3.Category.Should().Be("Cloud Storage");
        new ModuleValidator().Validate(this.s3).IsValid.Should().BeTrue();
    }

    [Fact]
    public void AzureBlobModule_Metadata_IsValid()
    {
        this.azure.ModuleId.Should().Be("builtin.cloud.azureblob");
        new ModuleValidator().Validate(this.azure).IsValid.Should().BeTrue();
    }

    [Fact]
    public void S3_Validate_Upload_MissingLocalPath_Fails()
    {
        var result = this.s3.ValidateConfiguration(new Dictionary<string, object?>
        {
            ["operation"] = "upload",
            ["bucket"] = "b",
            ["key"] = "k",
        });

        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void Azure_Validate_Upload_MissingLocalPath_Fails()
    {
        var result = this.azure.ValidateConfiguration(new Dictionary<string, object?>
        {
            ["operation"] = "upload",
            ["containerName"] = "c",
            ["blobName"] = "b",
        });

        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void S3_Validate_UnknownOperation_Fails()
    {
        this.s3.ValidateConfiguration(new Dictionary<string, object?>
        {
            ["operation"] = "teleport",
            ["bucket"] = "b",
        }).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Azure_Validate_UnknownOperation_Fails()
    {
        this.azure.ValidateConfiguration(new Dictionary<string, object?>
        {
            ["operation"] = "teleport",
            ["containerName"] = "c",
        }).IsValid.Should().BeFalse();
    }

    [Fact]
    public void S3_Validate_List_KeyOptional()
    {
        this.s3.ValidateConfiguration(new Dictionary<string, object?>
        {
            ["operation"] = "list",
            ["bucket"] = "b",
        }).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Azure_Validate_List_BlobNameOptional()
    {
        this.azure.ValidateConfiguration(new Dictionary<string, object?>
        {
            ["operation"] = "list",
            ["containerName"] = "c",
        }).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task S3_Execute_MissingFactory_Fails()
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var result = await this.s3.ExecuteAsync(Context(new()
        {
            ["operation"] = "list",
            ["bucket"] = "b",
        }, services));

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("IStorageClientFactory");
    }

    [Fact]
    public async Task Azure_Execute_MissingFactory_Fails()
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var result = await this.azure.ExecuteAsync(Context(new()
        {
            ["operation"] = "list",
            ["containerName"] = "c",
        }, services));

        result.Success.Should().BeFalse();
    }

    [Fact]
    public async Task S3_Execute_UnknownConnectionId_Fails()
    {
        using var services = FullServices();

        var result = await this.s3.ExecuteAsync(Context(new()
        {
            ["operation"] = "list",
            ["bucket"] = "b",
            ["storageConnectionId"] = "ghost",
        }, services));

        result.Success.Should().BeFalse();
    }

    [Fact]
    public async Task Azure_Execute_MissingCredentials_Fails()
    {
        using var services = FullServices();

        var result = await this.azure.ExecuteAsync(Context(new()
        {
            ["operation"] = "list",
            ["containerName"] = "c",
        }, services));

        result.Success.Should().BeFalse("no connectionId or connectionString supplied~");
    }

    /// <summary>With retries, the SDK reports all attempts in one <see cref="AggregateException"/>, without them only the one error.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Azure_Execute_AccountThatCantBeReached_Fails(int retries)
    {
        using var http = new HttpClient(new NoSuchHost());
        var options = new BlobClientOptions { Transport = new HttpClientTransport(http) };
        options.Retry.MaxRetries = retries;
        options.Retry.Delay = options.Retry.MaxDelay = TimeSpan.FromMilliseconds(1);
        using var services = new ServiceCollection()
            .AddSingleton<IStorageClientFactory>(new FixedBlobClient(new BlobServiceClient(BogusAccount, options)))
            .BuildServiceProvider();

        var result = await this.azure.ExecuteAsync(Context(new()
        {
            ["operation"] = "list",
            ["containerName"] = "c",
        }, services));

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Azure Blob list failed").And.Contain("No such host is known");
        result.ErrorMessage!.Split("No such host").Should().HaveCount(2, "the error is given once, not once per attempt");
    }

    [Theory]
    [InlineData("nonsense")]
    [InlineData("DefaultEndpointsProtocol=https;AccountName=bogus;AccountKey=not-base64!;EndpointSuffix=core.windows.net")]
    public async Task Azure_Execute_MalformedConnectionString_Fails(string connectionString)
    {
        using var services = FullServices();

        var result = await this.azure.ExecuteAsync(Context(new()
        {
            ["operation"] = "list",
            ["containerName"] = "c",
            ["connectionString"] = connectionString,
        }, services));

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("connection string").And.NotContain("not-base64").And.NotContain("nonsense");
    }

    private const string BogusAccount = "DefaultEndpointsProtocol=https;AccountName=bogus;AccountKey=Zm9v;EndpointSuffix=core.windows.net";

    /// <summary>Fails like a host that doesn't exist, without asking the network.</summary>
    private sealed class NoSuchHost : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("No such host is known.");
    }

    private sealed class FixedBlobClient : IStorageClientFactory
    {
        private readonly BlobServiceClient client;

        public FixedBlobClient(BlobServiceClient client) => this.client = client;

        public IAmazonS3 CreateS3Client(string? connectionId, string? accessKey = null, string? secretKey = null, string? region = null, string? serviceUrl = null)
            => throw new NotSupportedException();

        public BlobServiceClient CreateBlobServiceClient(string? connectionId, string? connectionString = null) => this.client;
    }
}
