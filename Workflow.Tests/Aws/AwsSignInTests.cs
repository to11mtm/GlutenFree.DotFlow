// <copyright file="AwsSignInTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Aws;

using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Workflow.Aws;
using Workflow.Modules.Cloud.Abstractions;
using Workflow.Modules.Cloud.Builtin;
using Workflow.Modules.Cloud.Configuration;
using Workflow.Modules.Cloud.Connections;
using Workflow.Persistence.S3;
using Xunit;

/// <summary>
/// Which settings sign in which way, and which are refused.
/// </summary>
public sealed class AwsSignInTests
{
    private const string Role = "arn:aws:iam::000000000000:role/r";

    [Theory]
    [InlineData(null, "", "", null, null, AwsSignInMethod.Hosted)]
    [InlineData(null, " ", null, "", "", AwsSignInMethod.Hosted)]
    [InlineData(null, "k", "s", null, null, AwsSignInMethod.Keys)]
    [InlineData(null, null, null, Role, null, AwsSignInMethod.Role)]
    [InlineData(AwsSignInMethod.Hosted, null, null, null, null, AwsSignInMethod.Hosted)]
    [InlineData(AwsSignInMethod.Keys, "k", "s", null, null, AwsSignInMethod.Keys)]
    [InlineData(AwsSignInMethod.Role, null, null, Role, "x", AwsSignInMethod.Role)]
    public void Resolve_FindsTheWay(
        AwsSignInMethod? method, string? accessKey, string? secretKey, string? role, string? externalId, AwsSignInMethod expected)
        => SignIn(method, accessKey, secretKey, role, externalId).Resolve().Should().Be(expected);

    [Theory]
    [InlineData(null, "k", null, null, null, "SecretKey isn't")]
    [InlineData(null, "", "s", null, null, "AccessKey isn't")]
    [InlineData(AwsSignInMethod.Hosted, "k", " ", null, null, "SecretKey isn't")]
    [InlineData(AwsSignInMethod.Role, "k", null, Role, null, "SecretKey isn't")]
    [InlineData(AwsSignInMethod.Keys, null, null, null, null, "aren't set")]
    [InlineData(AwsSignInMethod.Hosted, "k", "s", null, null, "Remove them")]
    [InlineData(AwsSignInMethod.Role, "k", "s", Role, null, "Remove them")]
    [InlineData(null, "k", "s", Role, null, "Role without keys")]
    [InlineData(AwsSignInMethod.Hosted, null, null, Role, null, "the sign-in is Hosted")]
    [InlineData(AwsSignInMethod.Role, null, null, null, null, "RoleArn isn't set")]
    [InlineData(null, null, null, null, "x", "ExternalId is set")]
    [InlineData((AwsSignInMethod)7, null, null, null, null, "isn't known")]
    public void Resolve_RefusesWhatIsIncompleteOrContradicts(
        AwsSignInMethod? method, string? accessKey, string? secretKey, string? role, string? externalId, string message)
        => SignIn(method, accessKey, secretKey, role, externalId).Invoking(s => s.CreateCredentials())
            .Should().Throw<AwsSignInException>().WithMessage($"*{message}*");

    [Fact]
    public void Storage_StartsWithoutKeys()
    {
        var config = Storage();

        config.Invoking(c => c.Validate()).Should().NotThrow();
        using var store = new S3BlobStore(config);
    }

    [Theory]
    [InlineData("k", "")]
    [InlineData("", "s")]
    public void Storage_RefusesHalfAPairOfKeys(string accessKey, string secretKey)
    {
        var config = Storage();
        config.AccessKey = accessKey;
        config.SecretKey = secretKey;

        config.Invoking(c => c.Validate()).Should().Throw<InvalidOperationException>().WithMessage("S3Configuration: *isn't*");
    }

    [Fact]
    public void Connection_RefusesHalfAPairOfKeys_AndSaysWhichConnection()
        => Factory(new StorageConnectionDescriptor("prod", "s3", AccessKey: "AKIDVALUE"))
            .Invoking(f => f.CreateS3Client("prod"))
            .Should().Throw<CloudModuleException>().WithMessage("*'prod'*SecretKey isn't*").Which.Message.Should().NotContain("AKIDVALUE");

    [Fact]
    public void Node_RefusesHalfAPairOfKeys()
    {
        Factory().Invoking(f => f.CreateS3Client(null, accessKey: "k")).Should().Throw<CloudModuleException>().WithMessage("*The S3 node*");

        var half = new Dictionary<string, object?> { ["operation"] = "list", ["bucket"] = "b", ["accessKey"] = "k" };
        new S3Module().ValidateConfiguration(half).Errors.Should().ContainSingle(e => e.Code == "KEYS_INCOMPLETE" && e.PropertyName == "secretKey");

        half["storageConnectionId"] = "prod";
        new S3Module().ValidateConfiguration(half).IsValid.Should().BeTrue("the node's own keys aren't used then");
    }

    [Fact]
    public void Connection_TakesTheRoleFromTheConfiguration_AndHidesTheExternalId()
    {
        var section = CloudStorageOptions.SectionName + ":Connections:0:";
        var options = new CloudStorageOptions();
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [section + "Id"] = "other",
            [section + "Kind"] = "s3",
            [section + "SignIn"] = "role",
            [section + "RoleArn"] = Role,
            [section + "ExternalId"] = "partner-7",
        }).Build().GetSection(CloudStorageOptions.SectionName).Bind(options);

        var connection = options.Connections.Should().ContainSingle().Subject;
        connection.SignIn.Should().Be(AwsSignInMethod.Role);
        connection.RoleArn.Should().Be(Role);
        connection.ExternalId.Should().Be("partner-7");
        connection.ToString().Should().Contain(Role).And.NotContain("partner-7");
    }

    private static AwsSignIn SignIn(AwsSignInMethod? method, string? accessKey, string? secretKey, string? role, string? externalId)
        => new() { Method = method, AccessKey = accessKey, SecretKey = secretKey, RoleArn = role, ExternalId = externalId };

    private static S3Configuration Storage() => new() { BucketName = "b", Region = "us-east-1" };

    private static DefaultStorageClientFactory Factory(params StorageConnectionDescriptor[] connections)
    {
        var options = new CloudStorageOptions();
        options.Connections.AddRange(connections);
        return new DefaultStorageClientFactory(new InMemoryStorageConnectionRegistry(Options.Create(options)));
    }
}
