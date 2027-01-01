// <copyright file="IMessageConnectionStore.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Abstractions;

/// <summary>How to reach message brokers (docs/architecture/plans/15a-approvals-and-triggers.md, T4).</summary>
public interface IMessageConnectionStore
{
    /// <summary>Gets a connection.</summary>
    /// <param name="id">Its name, exactly.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The connection; <c>null</c> when there is none.</returns>
    Task<MessageConnection?> GetAsync(string id, CancellationToken ct = default);

    /// <summary>Lists all connections, by name.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The connections.</returns>
    Task<IReadOnlyList<MessageConnection>> ListAsync(CancellationToken ct = default);

    /// <summary>Adds or replaces a connection. One from the server's settings is replaced only by another from there.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> when the settings have it and <paramref name="connection"/> isn't from there; nothing has changed then.</returns>
    Task<bool> SaveAsync(MessageConnection connection, CancellationToken ct = default);

    /// <summary>Deletes a connection.</summary>
    /// <param name="id">Its name.</param>
    /// <param name="fromSettings">Whether to delete one that is from the server's settings. Others are left alone then, and the other way round.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether it was there.</returns>
    Task<bool> DeleteAsync(string id, bool fromSettings, CancellationToken ct = default);
}

/// <summary>How to reach a message broker.</summary>
/// <param name="Id">Its name (<see cref="Workflow.Core.Models.WaitTypeId"/> says what it can look like).</param>
/// <param name="Kind">What it is, such as <c>nats</c>.</param>
/// <param name="Settings">The address and the credentials. Encrypt them.</param>
/// <param name="FromSettings">Whether the server's settings define it. The UI can't change it then.</param>
/// <param name="Workflows">The workflows that may ask through it; <c>null</c>: all. Sources have a list of their own.</param>
public sealed record MessageConnection(string Id, string Kind, byte[] Settings, bool FromSettings = false, IReadOnlyList<Guid>? Workflows = null);
