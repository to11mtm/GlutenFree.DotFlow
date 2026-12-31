// <copyright file="SettingsTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Tests.Api;

using FluentAssertions;
using Processes.Api;

/// <summary>Where answers may go. A mistake here would let a caller make this server call anything.</summary>
public sealed class SettingsTests
{
    [Theory]
    [InlineData("https://dotflow.example/api/v1/signals/abc", true)]
    [InlineData("https://DOTFLOW.example:443/api/v1/signals/abc?x=1", true)]
    [InlineData("https://dotflow.example/api/v1/signals/a/../b", true)]
    [InlineData("http://dotflow.example/api/v1/signals/abc", false)]
    [InlineData("https://dotflow.example.evil.example/api/v1/signals/abc", false)]
    [InlineData("https://dotflow.example@evil.example/api/v1/signals/abc", false)]
    [InlineData("https://user@dotflow.example/api/v1/signals/abc", false)]
    [InlineData("https://dotflow.example:444/api/v1/signals/abc", false)]
    [InlineData("https://dotflow.example/api/v1/signals/../workflows", false)]
    [InlineData("https://dotflow.example/api/v1/signals/%2e%2e/workflows", false)]
    [InlineData("https://dotflow.example/api/v1/signals/..%2fworkflows", false)]
    [InlineData("https://dotflow.example/api/v1/signals/..%5cworkflows", false)]
    [InlineData("https://dotflow.example/api/v1/signals", false)]
    [InlineData("https://dotflow.example/api/v1/signalsX/abc", false)]
    [InlineData("https://127.0.0.1/api/v1/signals/abc", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("/api/v1/signals/abc", false)]
    public void OnlyAllowedAddresses(string address, bool allowed) => new AllowedAddresses(["https://dotflow.example/api/v1/signals"]).Allows(address).Should().Be(allowed);

    [Fact]
    public void WithoutASetting_NothingIsAllowed() => new AllowedAddresses([]).Allows("https://dotflow.example/").Should().BeFalse();

    [Theory]
    [InlineData("dotflow.example")]
    [InlineData("ftp://dotflow.example")]
    [InlineData("https://user@dotflow.example")]
    public void AWrongSetting_IsSaidAtTheStart(string beginning) => FluentActions.Invoking(() => new AllowedAddresses([beginning])).Should().Throw<InvalidOperationException>();
}
