// <copyright file="InProcessDistributedLock.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.Abstractions;

/// <summary>
/// <see cref="IDistributedLock"/> for hosts without a shared database: it really excludes, but only
/// within this process. Same contract as the database locks, with the monotonic clock as "the store clock".
/// </summary>
public sealed class InProcessDistributedLock : IDistributedLock
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    /// <summary>Initializes a new instance of the <see cref="InProcessDistributedLock"/> class.</summary>
    /// <param name="time">Clock source; defaults to the system clock.</param>
    public InProcessDistributedLock(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc/>
    public Task<ILockLease?> TryAcquireAsync(string name, TimeSpan ttl, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "ttl must be positive");
        }

        ct.ThrowIfCancellationRequested();
        var owner = Guid.NewGuid();
        long token;
        lock (_gate)
        {
            var now = _time.GetTimestamp();
            _entries.TryGetValue(name, out var entry);
            if (entry is not null && entry.ExpiresAt > now)
            {
                return Task.FromResult<ILockLease?>(null);
            }

            token = (entry?.Token ?? 0) + 1;
            _entries[name] = new Entry(owner, token, now + ToTicks(ttl));
        }

        return Task.FromResult<ILockLease?>(new DistributedLockLease(
            name,
            token,
            (t, c) => Task.FromResult(Renew(name, owner, token, t)),
            c => Task.FromResult(Release(name, owner, token))));
    }

    private long ToTicks(TimeSpan span) => (long)(span.TotalSeconds * _time.TimestampFrequency);

    private bool Renew(string name, Guid owner, long token, TimeSpan ttl)
    {
        lock (_gate)
        {
            var now = _time.GetTimestamp();
            if (!_entries.TryGetValue(name, out var e) || e.Owner != owner || e.Token != token || e.ExpiresAt <= now)
            {
                return false;
            }

            _entries[name] = e with { ExpiresAt = now + ToTicks(ttl) };
            return true;
        }
    }

    private bool Release(string name, Guid owner, long token)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(name, out var e) || e.Owner != owner || e.Token != token)
            {
                return false;
            }

            // Keep the entry (and its token); just make it expired.
            _entries[name] = e with { ExpiresAt = 0 };
            return true;
        }
    }

    private sealed record Entry(Guid Owner, long Token, long ExpiresAt);
}
