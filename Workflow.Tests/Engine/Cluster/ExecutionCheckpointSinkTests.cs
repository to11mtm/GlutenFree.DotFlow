// <copyright file="ExecutionCheckpointSinkTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Engine.Cluster;

using FluentAssertions;
using Microsoft.Extensions.Logging;
using Workflow.Core.Models;
using Workflow.Engine.Cluster;
using Workflow.Engine.Models;
using Workflow.Engine.Serialization;
using Workflow.Persistence.Abstractions;
using Workflow.Persistence.Models;
using Xunit;

/// <summary>Phase 4.4 — saving checkpoints, and deciding what to do when a save matched no row.</summary>
public sealed class ExecutionCheckpointSinkTests
{
    private const string Me = "me:1#1";
    private readonly InMemoryExecutionOwnershipStore store = new();
    private readonly Guid id = Guid.NewGuid();
    private readonly CapturingLogger logger = new();

    [Fact]
    public async Task ASavedCheckpoint_IsEncryptedBeforeItReachesTheStore()
    {
        await this.store.TryCreateAsync(this.id, Guid.NewGuid(), Me, true);
        var plain = new byte[] { 1, 2, 3, 4 };
        var sink = this.Sink(codec: new ExecutionCheckpointCodec(_ => plain, _ => throw new NotSupportedException()));

        (await sink.SaveAsync(this.Checkpoint(1))).Should().BeTrue();

        (await this.store.GetAsync(this.id))!.Checkpoint.Should().Equal(4, 3, 2, 1).And.NotEqual(plain);
    }

    [Fact]
    public async Task ASaveWhoseReplyWasLost_ReturnsTrue_BecauseTheRowHoldsThisVerySequence()
    {
        await this.store.TryCreateAsync(this.id, Guid.NewGuid(), Me, true);
        var sink = this.Sink();
        (await sink.SaveAsync(this.Checkpoint(5))).Should().BeTrue();

        // the retry of the same save: the store matches no row (the stored sequence is not lower) ...
        (await this.store.TrySaveCheckpointAsync(this.id, Me, 5, new byte[] { 9 })).Should().BeFalse();

        // ... but we still own the row and it holds sequence 5: not lost
        (await sink.SaveAsync(this.Checkpoint(5))).Should().BeTrue();
    }

    [Fact]
    public async Task WhenAnotherNodeOwnsTheRow_TheSaveReturnsFalse()
    {
        await this.store.TryCreateAsync(this.id, Guid.NewGuid(), Me, true);
        await this.store.TryClaimAsync(this.id, Me, "other:2#2");

        (await this.Sink().SaveAsync(this.Checkpoint(1))).Should().BeFalse();
    }

    [Fact]
    public async Task WhenTheRowIsGone_TheSaveReturnsFalse()
    {
        (await this.Sink().SaveAsync(this.Checkpoint(1))).Should().BeFalse();
    }

    [Fact]
    public async Task WhenTheRowIsReleased_TheSaveReturnsFalse()
    {
        await this.store.TryCreateAsync(this.id, Guid.NewGuid(), Me, true);
        await this.store.TryClaimAsync(this.id, Me, ExecutionOwner.Released);

        (await this.Sink().SaveAsync(this.Checkpoint(1))).Should().BeFalse();
    }

    [Fact]
    public async Task AnUnexplainedRefusal_ThrowsInsteadOfGuessing()
    {
        var sink = new ExecutionCheckpointSink(new RefusingStore(this.id, storedSequence: 1), Me, new ReversingProtector(), FakeCodec.Create(), this.logger);

        var act = () => sink.SaveAsync(this.Checkpoint(3));

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task AValueThatCannotBeStored_SavesAnEmptyNotResumableCheckpoint_WarnsOnce_AndTheRunGoesOn()
    {
        await this.store.TryCreateAsync(this.id, Guid.NewGuid(), Me, true);
        ExecutionCheckpoint? written = null;
        var codec = new ExecutionCheckpointCodec(
            cp =>
            {
                if (cp.NotResumableReason is null)
                {
                    throw new WireSerializationException("variable 'handle' holds a System.IO.FileStream");
                }

                written = cp;
                return new byte[] { 1 };
            },
            _ => throw new NotSupportedException());
        var sink = this.Sink(codec: codec);

        (await sink.SaveAsync(this.Checkpoint(1, new Dictionary<string, object?> { ["handle"] = 1 }))).Should().BeTrue();
        (await sink.SaveAsync(this.Checkpoint(2, new Dictionary<string, object?> { ["handle"] = 1 }))).Should().BeTrue();

        written!.NotResumableReason.Should().Contain("handle");
        written.Variables.Should().BeEmpty();
        written.Inputs.Should().BeEmpty();
        written.NodeOutputs.Should().BeEmpty();
        written.Sequence.Should().Be(2);
        (await this.store.GetAsync(this.id))!.Sequence.Should().Be(2);
        this.logger.Warnings.Should().Be(1);
    }

    private ExecutionCheckpointSink Sink(ExecutionCheckpointCodec? codec = null)
        => new(this.store, Me, new ReversingProtector(), codec ?? FakeCodec.Create(), this.logger);

    private ExecutionCheckpoint Checkpoint(long sequence, IReadOnlyDictionary<string, object?>? variables = null) => new()
    {
        ExecutionId = this.id,
        Sequence = sequence,
        Definition = ClusterHarness.Definition(resumable: true),
        Inputs = new Dictionary<string, object?> { ["a"] = 1 },
        StartedAt = DateTimeOffset.UtcNow,
        Variables = variables ?? new Dictionary<string, object?>(),
        CompletedNodes = Array.Empty<string>(),
        FailedNodes = Array.Empty<string>(),
        SkippedNodes = Array.Empty<string>(),
        NodeOutputs = new Dictionary<string, IReadOnlyDictionary<string, object?>> { ["n"] = new Dictionary<string, object?> { ["o"] = 1 } },
        InactiveEdges = Array.Empty<int>(),
        ActivatedNodes = Array.Empty<string>(),
        RetryAttempts = new Dictionary<string, int>(),
        StartedNodes = Array.Empty<string>(),
    };

    private sealed class CapturingLogger : ILogger
    {
        public int Warnings { get; private set; }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                this.Warnings++;
            }
        }
    }

    /// <summary>Refuses every save while the row (owned by the caller) holds a lower sequence.</summary>
    private sealed class RefusingStore : IExecutionOwnershipStore
    {
        private readonly Guid id;
        private readonly long storedSequence;

        public RefusingStore(Guid id, long storedSequence)
        {
            this.id = id;
            this.storedSequence = storedSequence;
        }

        public Task<bool> TryCreateAsync(Guid executionId, Guid workflowId, string owner, bool resumable, CancellationToken ct = default) => Task.FromResult(false);

        public Task<bool> TrySaveCheckpointAsync(Guid executionId, string owner, long sequence, byte[] checkpoint, CancellationToken ct = default) => Task.FromResult(false);

        public Task<bool> TryClaimAsync(Guid executionId, string expectedOwner, string newOwner, CancellationToken ct = default) => Task.FromResult(false);

        public Task<ExecutionOwnership?> GetAsync(Guid executionId, CancellationToken ct = default)
            => Task.FromResult<ExecutionOwnership?>(new ExecutionOwnership(this.id, Guid.NewGuid(), Me, true, this.storedSequence, null));

        public Task<IReadOnlyList<ExecutionOwnership>> ListAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ExecutionOwnership>>(Array.Empty<ExecutionOwnership>());

        public Task<bool> TryRemoveAsync(Guid executionId, string owner, CancellationToken ct = default) => Task.FromResult(false);
    }
}
