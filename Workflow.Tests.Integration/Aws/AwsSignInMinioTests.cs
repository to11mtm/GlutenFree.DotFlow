// <copyright file="AwsSignInMinioTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Integration.Aws;

using System.Threading.Tasks;
using Amazon.S3;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using FluentAssertions;
using Testcontainers.Minio;
using Workflow.Tests.Aws;
using Xunit;

/// <summary>
/// The sign-ins against an S3 that checks signatures and session tokens. The stand-in for AWS hands out temporary
/// credentials that MinIO made, so a wrong or missing token is refused.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AwsSignInMinioTests : IAsyncLifetime
{
    private const string User = "minioadmin";

    private readonly MinioContainer container = new MinioBuilder()
        .WithImage("minio/minio:latest")
        .WithUsername(User)
        .WithPassword(User)
        .Build();

    private AwsStandIn aws = null!;
    private AwsProbe probe = null!;

    public async Task InitializeAsync()
    {
        await this.container.StartAsync();
        var minio = $"http://{this.container.Hostname}:{this.container.GetMappedPublicPort(9000)}";
        this.aws = await AwsStandIn.StartAsync();
        this.aws.Source = async () =>
        {
            using var sts = new AmazonSecurityTokenServiceClient(
                User, User, new AmazonSecurityTokenServiceConfig { ServiceURL = minio, AuthenticationRegion = "us-east-1" });
            var made = (await sts.AssumeRoleAsync(new AssumeRoleRequest
            {
                RoleArn = "arn:aws:iam::000000000000:role/any",
                RoleSessionName = "test",
                DurationSeconds = 900,
            })).Credentials;
            return new AwsStandIn.Issued(made.AccessKeyId, made.SecretAccessKey, made.SessionToken);
        };
        this.probe = new AwsProbe(this.aws, minio);
    }

    public async Task DisposeAsync()
    {
        this.probe.Dispose();
        await this.aws.DisposeAsync();
        await this.container.DisposeAsync();
    }

    [Theory]
    [InlineData("keys")]
    [InlineData("hosted")]
    [InlineData("role")]
    [InlineData("web identity")]
    public async Task StorageWritesAndModuleFindsTheObject(string way)
    {
        _ = way switch
        {
            "keys" => this.probe.With("AccessKey", User).With("SecretKey", User),
            "hosted" => this.probe.InContainer(),
            "role" => this.probe.InContainer().With("RoleArn", "arn:aws:iam::000000000000:role/r").With("ExternalId", "x"),
            _ => this.probe.AsServiceAccount("arn:aws:iam::000000000000:role/pod", "pod-token"),
        };

        var steps = await this.probe.RunAsync("roundtrip", "module");

        steps.Should().Equal(
            new AwsProbe.Step("roundtrip", "signed in", null),
            new AwsProbe.Step("module", "True", null));
    }
}
