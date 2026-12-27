namespace Workflow.Benchmarks;

using System.Text.Json;
using System.Threading.Channels;
using LinqToDB.Data;
using Workflow.Persistence.Models;

/// <summary>
/// An experiment, not the product: node records of all runs go through one writer, which saves whatever has arrived in one
/// transaction. A call still returns only when its record is saved, so nothing that waits for it changes.
/// </summary>
internal sealed class NodeBatches
{
    private const int MaxRows = 500;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Channel<(NodeExecutionRecord Record, TaskCompletionSource Saved)> queue = Channel.CreateUnbounded<(NodeExecutionRecord, TaskCompletionSource)>();

    public NodeBatches(Store store, SemaphoreSlim? gate)
    {
        _ = Task.Run(async () =>
        {
            var batch = new List<(NodeExecutionRecord Record, TaskCompletionSource Saved)>();
            while (await this.queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                batch.Clear();
                while (batch.Count < MaxRows && this.queue.Reader.TryRead(out var item))
                {
                    batch.Add(item);
                }

                await (gate?.WaitAsync() ?? Task.CompletedTask).ConfigureAwait(false);
                try
                {
                    await SaveAsync(store, batch.Select(b => b.Record)).ConfigureAwait(false);
                    batch.ForEach(b => b.Saved.SetResult());
                }
                catch (Exception ex)
                {
                    batch.ForEach(b => b.Saved.SetException(ex));
                }
                finally
                {
                    gate?.Release();
                }
            }
        });
    }

    public Task SaveAsync(NodeExecutionRecord record)
    {
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this.queue.Writer.TryWrite((record, saved));
        return saved.Task;
    }

    private static async Task SaveAsync(Store store, IEnumerable<NodeExecutionRecord> records)
    {
        var options = new BulkCopyOptions { BulkCopyType = BulkCopyType.MultipleRows };
        if (store.Kind.StartsWith("postgres", StringComparison.Ordinal))
        {
            await using var db = new Workflow.Persistence.Postgres.Data.WorkflowDataConnectionFactory(store.ConnectionString!).Create();
            await using var tx = await db.BeginTransactionAsync().ConfigureAwait(false);
            await db.BulkCopyAsync(options, records.Select(r => new Workflow.Persistence.Postgres.Data.Entities.ExecutionNodeEntity
            {
                ExecutionId = r.ExecutionId,
                NodeId = r.NodeId,
                State = r.State.ToString(),
                StartedAt = r.StartedAt,
                CompletedAt = r.CompletedAt,
                Inputs = r.Inputs is null ? null : JsonSerializer.Serialize(r.Inputs, Json),
                Outputs = r.Outputs is null ? null : JsonSerializer.Serialize(r.Outputs, Json),
                DurationMs = (long)r.Duration.TotalMilliseconds,
            }).ToList()).ConfigureAwait(false);
            await tx.CommitAsync().ConfigureAwait(false);
        }
        else
        {
            await using var db = new Workflow.Persistence.Sqlite.Data.WorkflowDataConnectionFactory(store.ConnectionString!).Create();
            await using var tx = await db.BeginTransactionAsync().ConfigureAwait(false);
            await db.BulkCopyAsync(options, records.Select(r => new Workflow.Persistence.Sqlite.Data.Entities.ExecutionNodeEntity
            {
                ExecutionId = r.ExecutionId.ToString(),
                NodeId = r.NodeId,
                State = r.State.ToString(),
                StartedAt = r.StartedAt.ToString("O"),
                CompletedAt = r.CompletedAt?.ToString("O"),
                Inputs = r.Inputs is null ? null : JsonSerializer.Serialize(r.Inputs, Json),
                Outputs = r.Outputs is null ? null : JsonSerializer.Serialize(r.Outputs, Json),
                DurationMs = (long)r.Duration.TotalMilliseconds,
            }).ToList()).ConfigureAwait(false);
            await tx.CommitAsync().ConfigureAwait(false);
        }
    }
}
