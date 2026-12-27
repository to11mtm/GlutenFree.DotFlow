// <copyright file="ExecutionOwnershipStoreContract.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Tests.Persistence;

using FluentAssertions;
using Workflow.Persistence.Abstractions;
using Xunit;

/// <summary>
/// Behaviour every <see cref="IExecutionOwnershipStore"/> must have. Subclasses supply the store
/// (the Postgres subclass lives in Workflow.Tests.Integration, which links this file).
/// </summary>
public abstract class ExecutionOwnershipStoreContract
{
    private const string A = "127.0.0.1:1#1";
    private const string B = "127.0.0.1:2#2";

    protected abstract IExecutionOwnershipStore Store { get; }

    [Fact]
    public async Task Create_twice_second_fails_and_first_row_kept()
    {
        var id = Guid.NewGuid();
        var wf = Guid.NewGuid();
        (await Store.TryCreateAsync(id, wf, A, resumable: true)).Should().BeTrue();
        (await Store.TryCreateAsync(id, Guid.NewGuid(), B, resumable: false)).Should().BeFalse();

        var row = await Store.GetAsync(id);
        row.Should().NotBeNull();
        row!.WorkflowId.Should().Be(wf);
        row.Owner.Should().Be(A);
        row.Resumable.Should().BeTrue();
        row.Sequence.Should().Be(0);
        row.Checkpoint.Should().BeNull();
    }

    [Fact]
    public async Task List_leaves_out_parked_runs()
    {
        var (parked, other) = (await NewAsync(), await NewAsync());
        (await Store.TryClaimAsync(parked, A, IRunWaitStore.ParkedOwner)).Should().BeTrue();

        (await Store.ListAsync()).Select(r => r.ExecutionId).Should().Contain(other).And.NotContain(parked);
    }

    [Fact]
    public async Task Get_unknown_returns_null()
        => (await Store.GetAsync(Guid.NewGuid())).Should().BeNull();

    [Fact]
    public async Task Save_by_owner_with_higher_sequence_succeeds()
    {
        var id = await NewAsync();
        (await Store.TrySaveCheckpointAsync(id, A, 1, [1, 2, 3])).Should().BeTrue();
        (await Store.TrySaveCheckpointAsync(id, A, 5, [9])).Should().BeTrue();

        var row = await Store.GetAsync(id);
        row!.Sequence.Should().Be(5);
        row.Checkpoint.Should().Equal(9);
    }

    [Fact]
    public async Task Save_by_non_owner_fails_and_changes_nothing()
    {
        var id = await NewAsync();
        (await Store.TrySaveCheckpointAsync(id, B, 1, [7])).Should().BeFalse();

        var row = await Store.GetAsync(id);
        row!.Sequence.Should().Be(0);
        row.Checkpoint.Should().BeNull();
    }

    [Fact]
    public async Task Save_with_equal_or_lower_sequence_fails()
    {
        var id = await NewAsync();
        (await Store.TrySaveCheckpointAsync(id, A, 3, [3])).Should().BeTrue();
        (await Store.TrySaveCheckpointAsync(id, A, 3, [4])).Should().BeFalse();
        (await Store.TrySaveCheckpointAsync(id, A, 2, [5])).Should().BeFalse();

        var row = await Store.GetAsync(id);
        row!.Sequence.Should().Be(3);
        row.Checkpoint.Should().Equal(3);
    }

    [Fact]
    public async Task Save_for_unknown_execution_fails()
        => (await Store.TrySaveCheckpointAsync(Guid.NewGuid(), A, 1, [1])).Should().BeFalse();

    [Fact]
    public async Task Claim_with_wrong_expected_owner_fails()
    {
        var id = await NewAsync();
        (await Store.TryClaimAsync(id, B, "C")).Should().BeFalse();
        (await Store.GetAsync(id))!.Owner.Should().Be(A);
    }

    [Fact]
    public async Task Claim_keeps_checkpoint_and_sequence()
    {
        var id = await NewAsync();
        await Store.TrySaveCheckpointAsync(id, A, 4, [4, 4]);

        (await Store.TryClaimAsync(id, A, B)).Should().BeTrue();

        var row = await Store.GetAsync(id);
        row!.Owner.Should().Be(B);
        row.Sequence.Should().Be(4);
        row.Checkpoint.Should().Equal(4, 4);
    }

    [Fact]
    public async Task Old_owner_cannot_save_or_remove_after_claim()
    {
        var id = await NewAsync();
        await Store.TryClaimAsync(id, A, B);

        (await Store.TrySaveCheckpointAsync(id, A, 1, [1])).Should().BeFalse();
        (await Store.TryRemoveAsync(id, A)).Should().BeFalse();

        (await Store.GetAsync(id))!.Owner.Should().Be(B);
        (await Store.TrySaveCheckpointAsync(id, B, 1, [1])).Should().BeTrue();
    }

    [Fact]
    public async Task Concurrent_claims_have_exactly_one_winner()
    {
        for (var round = 0; round < 10; round++)
        {
            var id = await NewAsync();
            var claims = Enumerable.Range(0, 8)
                .Select(i => Task.Run(() => Store.TryClaimAsync(id, A, $"node-{i}")))
                .ToArray();
            var results = await Task.WhenAll(claims);

            results.Count(r => r).Should().Be(1);
            var winner = Array.FindIndex(results, r => r);
            (await Store.GetAsync(id))!.Owner.Should().Be($"node-{winner}");
        }
    }

    [Fact]
    public async Task Save_racing_a_claim_never_lets_old_owner_succeed_after_the_claim()
    {
        for (var round = 0; round < 20; round++)
        {
            var id = await NewAsync();
            using var go = new ManualResetEventSlim();
            var saver = Task.Run(async () =>
            {
                go.Wait();
                var wins = 0;
                for (long seq = 1; seq <= 20; seq++)
                {
                    if (await Store.TrySaveCheckpointAsync(id, A, seq, BitConverter.GetBytes(seq)))
                    {
                        wins++;
                    }
                }

                return wins;
            });
            var claimer = Task.Run(async () =>
            {
                go.Wait();
                return await Store.TryClaimAsync(id, A, B);
            });
            go.Set();
            (await claimer).Should().BeTrue();
            await saver;

            // Whatever the old owner got in before the claim is kept; nothing after it.
            var after = await Store.GetAsync(id);
            after!.Owner.Should().Be(B);
            (await Store.TrySaveCheckpointAsync(id, A, 100, [1])).Should().BeFalse();
            (await Store.GetAsync(id))!.Sequence.Should().Be(after.Sequence);
        }
    }

    [Fact]
    public async Task Remove_by_owner_deletes_and_non_owner_cannot()
    {
        var id = await NewAsync();
        (await Store.TryRemoveAsync(id, B)).Should().BeFalse();
        (await Store.GetAsync(id)).Should().NotBeNull();

        (await Store.TryRemoveAsync(id, A)).Should().BeTrue();
        (await Store.GetAsync(id)).Should().BeNull();
        (await Store.TryRemoveAsync(id, A)).Should().BeFalse();
        (await Store.TryCreateAsync(id, Guid.NewGuid(), B, false)).Should().BeTrue();
    }

    [Fact]
    public async Task List_returns_rows_without_checkpoints()
    {
        var id = await NewAsync();
        await Store.TrySaveCheckpointAsync(id, A, 2, [1, 2, 3]);

        var rows = await Store.ListAsync();

        var row = rows.Single(r => r.ExecutionId == id);
        row.Owner.Should().Be(A);
        row.Sequence.Should().Be(2);
        row.Checkpoint.Should().BeNull();
    }

    [Fact]
    public async Task Checkpoint_of_several_megabytes_round_trips()
    {
        var id = await NewAsync();
        var bytes = new byte[5 * 1024 * 1024];
        new Random(42).NextBytes(bytes);

        (await Store.TrySaveCheckpointAsync(id, A, 1, bytes)).Should().BeTrue();

        (await Store.GetAsync(id))!.Checkpoint.Should().Equal(bytes);
    }

    private async Task<Guid> NewAsync()
    {
        var id = Guid.NewGuid();
        (await Store.TryCreateAsync(id, Guid.NewGuid(), A, resumable: true)).Should().BeTrue();
        return id;
    }
}
