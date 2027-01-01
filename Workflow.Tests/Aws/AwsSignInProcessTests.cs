// <copyright file="AwsSignInProcessTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Aws;

using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

/// <summary>
/// The S3 file storage and the S3 module sign in to a stand-in for AWS, from a process of their own.
/// </summary>
public sealed class AwsSignInProcessTests : IAsyncLifetime
{
    private const string Role = "arn:aws:iam::000000000000:role/other-account";
    private const string PodRole = "arn:aws:iam::000000000000:role/pod";

    private AwsStandIn aws = null!;
    private AwsProbe probe = null!;

    public async Task InitializeAsync()
    {
        this.aws = await AwsStandIn.StartAsync();
        this.probe = new AwsProbe(this.aws);
    }

    public async Task DisposeAsync()
    {
        this.probe.Dispose();
        await this.aws.DisposeAsync();
    }

    [Fact]
    public async Task Keys_AreUsedAsTheyAre_AlsoWhereTheServerHasAnIdentity()
    {
        this.probe.InContainer().With("AccessKey", "MYKEY").With("SecretKey", "my-secret");

        AllWorked(await this.probe.RunAsync("store", "module"));

        this.aws.S3Calls.Should().HaveCount(2).And.OnlyContain(c => c.AccessKey == "MYKEY" && c.SessionToken.Length == 0);
        this.aws.ContainerCalls.Should().BeEmpty();
        this.aws.StsCalls.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("hosted")]
    public async Task Hosted_UsesTheIdentityOfTheContainer(string? signIn)
    {
        this.probe.InContainer();
        if (signIn is not null)
        {
            this.probe.With("SignIn", signIn);
        }

        AllWorked(await this.probe.RunAsync("store", "module"));

        this.aws.S3Calls.Should().HaveCount(2).And.OnlyContain(c => c.AccessKey == "HOSTED1" && c.SessionToken == "HOSTED1-token");
        this.aws.ContainerCalls.Should().ContainSingle("the storage and the module share the identity of the server");
    }

    [Fact]
    public async Task Hosted_ExpiredCredentials_AreRenewed()
    {
        this.aws.Lifetime = TimeSpan.FromSeconds(63);
        this.probe.InContainer();

        AllWorked(await this.probe.RunAsync("store", "wait", "store"));

        this.ShouldHaveRenewed();
    }

    [Fact]
    public async Task Role_IsTakenOnByTheHostedIdentity_WithTheExternalId_OnceForAll()
    {
        this.aws.ExternalId = "partner-7";
        this.probe.InContainer().With("SignIn", "role").With("RoleArn", Role).With("ExternalId", "partner-7");

        AllWorked(await this.probe.RunAsync("module", "module", "store"));

        var call = this.aws.StsCalls.Should().ContainSingle("every run of an S3 node would ask again otherwise").Subject;
        call.Action.Should().Be("AssumeRole");
        call.AccessKey.Should().Be("HOSTED1");
        call.Form["RoleArn"].Should().Be(Role);
        call.Form["ExternalId"].Should().Be("partner-7");
        call.Form["RoleSessionName"].Should().Be("DotFlow");
        this.aws.S3Calls.Should().HaveCount(3).And.OnlyContain(c => c.AccessKey == "ROLE2" && c.SessionToken == "ROLE2-token");
    }

    [Fact]
    public async Task Role_ExpiredCredentials_AreRenewed()
    {
        this.aws.Lifetime = TimeSpan.FromSeconds(63);
        this.probe.InContainer().With("RoleArn", Role);

        AllWorked(await this.probe.RunAsync("module", "wait", "module"));

        this.ShouldHaveRenewed();
    }

    [Fact]
    public async Task Role_Refused_SaysWhichRoleAndWhy()
    {
        this.aws.ExternalId = "partner-7";
        this.probe.InContainer().With("RoleArn", Role);

        var steps = await this.probe.RunAsync("store", "module");

        steps.Should().OnlyContain(s => s.Error!.Contains(Role) && s.Error.Contains("not authorized") && s.Error.Contains("external id"));
        this.aws.S3Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task WebIdentity_ServiceAccountOnEks_GetsItsRole()
    {
        this.probe.AsServiceAccount(PodRole, "pod-token");

        AllWorked(await this.probe.RunAsync("store", "module"));

        var call = this.aws.StsCalls.Should().ContainSingle().Subject;
        call.Action.Should().Be("AssumeRoleWithWebIdentity");
        call.Form["RoleArn"].Should().Be(PodRole);
        call.Form["WebIdentityToken"].Should().Be("pod-token");
        this.aws.S3Calls.Should().HaveCount(2).And.OnlyContain(c => c.AccessKey == "WEB1" && c.SessionToken == "WEB1-token");
    }

    [Fact]
    public async Task WebIdentity_Refused_SaysWhy()
    {
        this.aws.ExternalId = "a service account never sends one";
        this.probe.AsServiceAccount(PodRole, "pod-token");

        var steps = await this.probe.RunAsync("store", "module");

        steps.Should().OnlyContain(s => s.Error!.Contains("has an AWS identity") && s.Error.Contains("not authorized"));
    }

    [Fact]
    public async Task WebIdentity_ExpiredCredentials_AreRenewed()
    {
        this.aws.Lifetime = TimeSpan.FromSeconds(63);
        this.probe.AsServiceAccount(PodRole, "pod-token");

        AllWorked(await this.probe.RunAsync("store", "wait", "store"));

        this.ShouldHaveRenewed();
    }

    [Fact]
    public async Task WebIdentity_TakesOnAnotherRole()
    {
        this.probe.AsServiceAccount(PodRole, "pod-token").With("RoleArn", Role);

        AllWorked(await this.probe.RunAsync("module"));

        this.aws.StsCalls.Select(c => (c.Action, c.AccessKey)).Should()
            .Equal(("AssumeRoleWithWebIdentity", string.Empty), ("AssumeRole", "WEB1"));
        this.aws.S3Calls.Should().ContainSingle().Which.AccessKey.Should().Be("ROLE2");
    }

    /// <summary>
    /// Why Workflow.Aws has the package AWSSDK.SecurityToken, although no code names it.
    /// </summary>
    [Fact]
    public async Task WithoutThePackageSecurityToken_RolesFail_ButOnlyAtTheFirstRequest()
    {
        this.probe.AsServiceAccount(PodRole, "pod-token").WithoutSecurityToken();
        var webIdentity = await this.probe.RunAsync("store", "module");

        using var container = new AwsProbe(this.aws).InContainer().WithoutSecurityToken();
        var hosted = await container.RunAsync("store", "module");
        var role = await container.With("RoleArn", Role).RunAsync("store", "module");

        webIdentity.Concat(role).Should().HaveCount(4).And.OnlyContain(s => s.Error!.Contains("AWSSDK.SecurityToken could not be found or loaded"));
        this.aws.StsCalls.Should().BeEmpty();
        AllWorked(hosted);
    }

    [Fact]
    public async Task NoCredentials_SaysWhatToDo()
    {
        var steps = await this.probe.RunAsync("store", "module");

        steps.Should().HaveCount(2).And.OnlyContain(s => s.Error!.Contains("No AWS credentials found for this server")
            && s.Error.Contains("AccessKey and SecretKey") && !s.Error.Contains('\n'));
        this.aws.S3Calls.Should().BeEmpty();
    }

    private static void AllWorked(AwsProbe.Step[] steps)
        => steps.Should().NotBeEmpty().And.OnlyContain(s => s.Error == null && s.Result == "True");

    private void ShouldHaveRenewed()
    {
        var calls = this.aws.S3Calls.ToArray();
        calls.Should().HaveCount(2);
        calls[1].AccessKey.Should().NotBe(calls[0].AccessKey);
        calls[1].SessionToken.Should().Be($"{calls[1].AccessKey}-token");
    }
}
