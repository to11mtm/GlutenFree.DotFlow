// <copyright file="UiTestContext.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.UI;

using System.Threading.Tasks;
using Bunit;
using Xunit;

/// <summary>
/// The base of the component tests. xUnit 2 disposes a test class synchronously, and bUnit 2 then
/// refuses services that can only be disposed asynchronously (<c>RealTimeClient</c>). xUnit calls
/// <see cref="IAsyncLifetime.DisposeAsync"/> first, so everything is disposed there.
/// </summary>
public abstract class UiTestContext : BunitContext, IAsyncLifetime
{
    /// <inheritdoc/>
    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    /// <inheritdoc/>
    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();
}
