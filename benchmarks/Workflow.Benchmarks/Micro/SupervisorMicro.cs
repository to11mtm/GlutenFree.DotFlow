namespace Workflow.Benchmarks.Micro;

using Akka.Actor;
using BenchmarkDotNet.Attributes;

/// <summary>
/// The search that the supervisor does for every executor that stops: the same loop as in its HandleTerminated, over as many
/// executors as stay in their 60 seconds.
/// </summary>
[MemoryDiagnoser]
public class SupervisorMicro
{
    private readonly Dictionary<Guid, IActorRef> active = new();
    private IActorRef[] all = Array.Empty<IActorRef>();
    private ActorSystem system = null!;
    private int next;

    [Params(1_000, 75_000)]
    public int Executors { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        this.system = ActorSystem.Create("bench");
        for (var i = 0; i < this.Executors; i++)
        {
            var id = Guid.NewGuid();
            this.active[id] = this.system.ActorOf(Props.Create(() => new Idle()), $"executor-{id:N}");
        }

        this.all = this.active.Values.ToArray();
        new Random(1).Shuffle(this.all);
    }

    [GlobalCleanup]
    public async Task Cleanup() => await this.system.Terminate();

    [Benchmark(Description = "find the executor that stopped (1 per run)")]
    public Guid Find()
    {
        var stopped = this.all[this.next++ % this.all.Length];
        foreach (var (id, executor) in this.active)
        {
            if (executor.Equals(stopped))
            {
                return id;
            }
        }

        return Guid.Empty;
    }

    private sealed class Idle : ReceiveActor
    {
    }
}
