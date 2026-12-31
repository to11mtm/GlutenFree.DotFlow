// <copyright file="RealTimeClient.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.UI.Client.Api;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Client;
using Workflow.UI.Client.Api.Dtos;

/// <summary>
/// 📡 Phase 3.3.a.0 — Thin wrapper over the SignalR <c>HubConnection</c> to the Phase 3.2
/// <c>/hubs/workflow</c> hub. Exposes typed C# events for the run overlay (3.3.c) and auto
/// re-subscribes on reconnect (3.2 D9). Framework-free (no Blazor types)~ ✨.
/// </summary>
public sealed class RealTimeClient : IAsyncDisposable
{
    private readonly ApiClientOptions options;
    private readonly SessionClient session;

    // One attempt at a time: whoever asks during an attempt that fails must make its own, not rely on that one.
    private readonly SemaphoreSlim connecting = new(1, 1);
    private HubConnection? connection;
    private Guid? subscribedExecution;
    private bool subscribedAll;

    /// <summary>Initializes a new instance of the <see cref="RealTimeClient"/> class~ 📡.</summary>
    /// <param name="options">The API options (for the hub URL).</param>
    /// <param name="session">Where the access token comes from.</param>
    public RealTimeClient(ApiClientOptions options, SessionClient session)
    {
        this.options = options;
        this.session = session;
    }

    /// <summary>Raised when an execution starts~ 🚀.</summary>
    public event Action<ExecutionStartedEvent>? ExecutionStarted;

    /// <summary>Raised when an execution completes~ 🎊.</summary>
    public event Action<ExecutionCompletedEvent>? ExecutionCompleted;

    /// <summary>Raised when an execution fails~ 😿.</summary>
    public event Action<ExecutionFailedEvent>? ExecutionFailed;

    /// <summary>Raised when a user cancels an execution~ 🛑.</summary>
    public event Action<ExecutionCancelledEvent>? ExecutionCancelled;

    /// <summary>Raised when a node starts~ ⚡.</summary>
    public event Action<NodeStartedEvent>? NodeStarted;

    /// <summary>Raised when a node completes~ ✅.</summary>
    public event Action<NodeCompletedEvent>? NodeCompleted;

    /// <summary>Raised when a node fails~ ⚠️.</summary>
    public event Action<NodeFailedEvent>? NodeFailed;

    /// <summary>Raised when a node begins to wait for an answer or a deadline.</summary>
    public event Action<NodeWaitingEvent>? NodeWaiting;

    /// <summary>Raised when only waits are left of an execution.</summary>
    public event Action<ExecutionWaitingEvent>? ExecutionWaiting;

    /// <summary>Raised when an execution goes on after a wait.</summary>
    public event Action<ExecutionContinuedEvent>? ExecutionContinued;

    /// <summary>Raised on progress updates~ 💫.</summary>
    public event Action<ExecutionProgressEvent>? ExecutionProgress;

    /// <summary>📡 Stage 7.6 — raised with streaming-region item counts (live and final).</summary>
    public event Action<StreamProgressEvent>? StreamProgress;

    /// <summary>Raised with the initial snapshot after subscribing~ 📸.</summary>
    public event Action<ExecutionSnapshotEvent>? ExecutionSnapshot;

    /// <summary>Raised when the connection drops and is retrying~ 🔁.</summary>
    public event Action? Reconnecting;

    /// <summary>Raised when the connection is re-established~ 🟢.</summary>
    public event Action? Reconnected;

    /// <summary>Gets a value indicating whether the hub is currently connected.</summary>
    public bool IsConnected => this.connection?.State == HubConnectionState.Connected;

    /// <summary>Connects to the hub (idempotent)~ 🔌.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        await this.connecting.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await this.ConnectOnceAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            this.connecting.Release();
        }
    }

    /// <summary>Subscribes to a specific execution's events~ ⚡.</summary>
    /// <param name="executionId">The execution id.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task SubscribeToExecutionAsync(Guid executionId, CancellationToken ct = default)
    {
        await this.ConnectAsync(ct).ConfigureAwait(false);
        this.subscribedExecution = executionId;
        await this.connection!.InvokeAsync("SubscribeToExecution", executionId, ct).ConfigureAwait(false);
    }

    /// <summary>Unsubscribes from the currently-subscribed execution, if any~ ⚡.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task UnsubscribeAsync(CancellationToken ct = default)
    {
        if (this.connection is not null && this.subscribedExecution is Guid execId && this.IsConnected)
        {
            await this.connection.InvokeAsync("UnsubscribeFromExecution", execId, ct).ConfigureAwait(false);
        }

        this.subscribedExecution = null;
    }

    /// <summary>
    /// Subscribes to the global <c>all</c> firehose (every execution's events). Requires the admin
    /// policy server-side; throws <see cref="Microsoft.AspNetCore.SignalR.HubException"/> otherwise
    /// so callers can fall back to polling (3.5 D10)~ 🌐.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task SubscribeToAllAsync(CancellationToken ct = default)
    {
        await this.ConnectAsync(ct).ConfigureAwait(false);
        await this.connection!.InvokeAsync("SubscribeToAll", ct).ConfigureAwait(false);
        this.subscribedAll = true;
    }

    /// <summary>Unsubscribes from the global firehose, if subscribed~ 🌐.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task UnsubscribeFromAllAsync(CancellationToken ct = default)
    {
        if (this.connection is not null && this.subscribedAll && this.IsConnected)
        {
            await this.connection.InvokeAsync("UnsubscribeFromAll", ct).ConfigureAwait(false);
        }

        this.subscribedAll = false;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (this.connection is not null)
        {
            await this.connection.DisposeAsync().ConfigureAwait(false);
            this.connection = null;
        }
    }

    private async Task ConnectOnceAsync(CancellationToken ct)
    {
        if (this.connection is not null)
        {
            if (this.connection.State == HubConnectionState.Disconnected)
            {
                await this.connection.StartAsync(ct).ConfigureAwait(false);
            }

            return;
        }

        var builder = new HubConnectionBuilder()
            .WithUrl(this.options.HubUrl, o =>
            {
                // SignalR asks again for every connect and reconnect, so an expired token is renewed by then.
                o.AccessTokenProvider = () => this.session.GetTokenAsync();
            })
            .WithAutomaticReconnect();

        this.connection = builder.Build();
        this.RegisterHandlers(this.connection);

        this.connection.Reconnecting += _ =>
        {
            this.Reconnecting?.Invoke();
            return Task.CompletedTask;
        };
        this.connection.Reconnected += async _ =>
        {
            // Re-subscribe: the server holds no durable per-connection state across reconnects (3.2 D9)~
            if (this.subscribedExecution is Guid execId)
            {
                await this.connection!.InvokeAsync("SubscribeToExecution", execId).ConfigureAwait(false);
            }

            if (this.subscribedAll)
            {
                await this.connection!.InvokeAsync("SubscribeToAll").ConfigureAwait(false);
            }

            this.Reconnected?.Invoke();
        };

        await this.connection.StartAsync(ct).ConfigureAwait(false);
    }

    private void RegisterHandlers(HubConnection conn)
    {
        conn.On<ExecutionStartedEvent>("ExecutionStarted", e => this.ExecutionStarted?.Invoke(e));
        conn.On<ExecutionCompletedEvent>("ExecutionCompleted", e => this.ExecutionCompleted?.Invoke(e));
        conn.On<ExecutionFailedEvent>("ExecutionFailed", e => this.ExecutionFailed?.Invoke(e));
        conn.On<ExecutionCancelledEvent>("ExecutionCancelled", e => this.ExecutionCancelled?.Invoke(e));
        conn.On<NodeStartedEvent>("NodeStarted", e => this.NodeStarted?.Invoke(e));
        conn.On<NodeCompletedEvent>("NodeCompleted", e => this.NodeCompleted?.Invoke(e));
        conn.On<NodeFailedEvent>("NodeFailed", e => this.NodeFailed?.Invoke(e));
        conn.On<NodeWaitingEvent>("NodeWaiting", e => this.NodeWaiting?.Invoke(e));
        conn.On<ExecutionWaitingEvent>("ExecutionWaiting", e => this.ExecutionWaiting?.Invoke(e));
        conn.On<ExecutionContinuedEvent>("ExecutionContinued", e => this.ExecutionContinued?.Invoke(e));
        conn.On<ExecutionProgressEvent>("ExecutionProgress", e => this.ExecutionProgress?.Invoke(e));
        conn.On<StreamProgressEvent>("StreamProgress", e => this.StreamProgress?.Invoke(e));
        conn.On<ExecutionSnapshotEvent>("ExecutionSnapshot", e => this.ExecutionSnapshot?.Invoke(e));
    }
}
