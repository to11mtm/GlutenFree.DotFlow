namespace Workflow.Benchmarks.Micro;

using System.Reflection;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using LanguageExt;
using Microsoft.Extensions.Logging.Abstractions;
using Workflow.Core.Abstractions;
using Workflow.Core.Models;
using Workflow.Engine.Actors;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;
using Workflow.Engine.Serialization;
using Workflow.Engine.Services;
using Workflow.Engine.Streaming;
using Workflow.Modules.Binding;

/// <summary>What the engine does once per run or once per node, for a chain of this many nodes.</summary>
[MemoryDiagnoser]
public class EngineMicro
{
    private delegate UpstreamView ViewFor(WorkflowDefinition definition, string nodeId, params IReadOnlyDictionary<string, Dictionary<string, object?>>?[] sources);

    // Internal to the engine, and the benchmarks change no production code to get at it.
    private static readonly ViewFor Ancestry = typeof(WorkflowExecutor).Assembly
        .GetType("Workflow.Engine.Actors.NodeAncestry", throwOnError: true)!
        .GetMethod("ViewFor", BindingFlags.Public | BindingFlags.Static)!
        .CreateDelegate<ViewFor>();

    private readonly WorkflowValidator validator = new();
    private WorkflowDefinition chain = null!;
    private string json = null!;
    private JsonSerializerOptions options = null!;
    private Dictionary<string, Dictionary<string, object?>> outputs = null!;
    private ExecutionCheckpoint checkpoint = null!;

    [Params(10, 100)]
    public int Nodes { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        this.chain = Workflows.Chain(this.Nodes);
        this.options = Workflow.Persistence.Postgres.Serialization.WorkflowJsonOptions.Create();
        this.json = JsonSerializer.Serialize(this.chain, this.options);
        this.outputs = this.chain.Nodes.ToDictionary(n => n.Id, _ => new Dictionary<string, object?> { ["output"] = "x" });
        this.checkpoint = new ExecutionCheckpoint
        {
            ExecutionId = Guid.NewGuid(),
            Sequence = 1,
            Definition = this.chain,
            Inputs = new Dictionary<string, object?>(),
            StartedAt = DateTimeOffset.UtcNow,
            Variables = new Dictionary<string, object?>(),
            CompletedNodes = this.chain.Nodes.Select(n => n.Id).ToList(),
            FailedNodes = Array.Empty<string>(),
            SkippedNodes = Array.Empty<string>(),
            NodeOutputs = this.outputs.ToDictionary(o => o.Key, o => (IReadOnlyDictionary<string, object?>)o.Value),
            InactiveEdges = Array.Empty<int>(),
            ActivatedNodes = Array.Empty<string>(),
            RetryAttempts = new Dictionary<string, int>(),
            StartedNodes = Array.Empty<string>(),
        };
    }

    [Benchmark(Description = "definition from JSON (2 per start)")]
    public WorkflowDefinition? ReadDefinition() => JsonSerializer.Deserialize<WorkflowDefinition>(this.json, this.options);

    [Benchmark(Description = "validate (1 per start, in the supervisor)")]
    public object Validate() => this.validator.Validate(this.chain);

    [Benchmark(Description = "stream regions (1 per run and per loop iteration)")]
    public object Regions() => StreamRegionDetector.Regions(this.chain, _ => null);

    [Benchmark(Description = "ancestry of all nodes, new definition (1 per run)")]
    public int AncestryCold()
    {
        // Every start reads a new definition object, and the cache goes by object.
        var definition = this.chain with { Description = null };
        var sum = 0;
        foreach (var node in definition.Nodes)
        {
            sum += Ancestry(definition, node.Id, this.outputs).Ancestors.Count;
        }

        return sum;
    }

    [Benchmark(Description = "ancestry of all nodes, known definition")]
    public int AncestryWarm()
    {
        var sum = 0;
        foreach (var node in this.chain.Nodes)
        {
            sum += Ancestry(this.chain, node.Id, this.outputs).Ancestors.Count;
        }

        return sum;
    }

    [Benchmark(Description = "checkpoint to bytes (1 per finished node)")]
    public byte[] Checkpoint() => ExecutionCheckpointSerializer.Serialize(this.checkpoint);
}

/// <summary>Values and expressions.</summary>
[MemoryDiagnoser]
public class BindingMicro
{
    private static readonly SecretRedactor Secrets = SecretRedactor.For(Workflows.Chain(1), null, new[] { "password" }).With("password", "hunter2hunter2");

    private readonly JintExpressionEvaluator jint = new(NullLogger<JintExpressionEvaluator>.Instance);
    private readonly PropertyBinder binder = new();
    private readonly Dictionary<string, object?> variables = new() { ["count"] = 7, ["name"] = "x" };
    private readonly Arr<ModulePropertyDefinition> schema = Arr.create(new ModulePropertyDefinition("text", "Text", typeof(string), "Text", false, SupportsTemplates: true));
    private readonly Dictionary<string, object?> properties = new() { ["text"] = "Hello {{Variable.name}}" };
    private readonly Dictionary<string, object?> large = new() { ["output"] = new string('v', 102400) };
    private readonly Dictionary<string, object?> largeJson = new() { ["output"] = JsonSerializer.SerializeToElement(Enumerable.Range(0, 5000).Select(i => new { id = i, text = "value" }).ToArray()) };

    [Benchmark(Description = "expression {{count > 5}} in Jint")]
    public async Task<object?> Expression() => await this.jint.EvaluateAsync("count > 5", this.variables);

    [Benchmark(Description = "property with one reference")]
    public async Task<object> Template() => await this.binder.BindModulePropertiesAsync(this.properties, this.schema, new PropertyBindingContext(this.variables, new Dictionary<string, IReadOnlyDictionary<string, object?>>(), null!));

    [Benchmark(Description = "redact 100 KB of text, one secret")]
    public object? Redact() => Secrets.Map(this.large);

    [Benchmark(Description = "redact a JSON array of 5,000 objects, one secret")]
    public object? RedactJson() => Secrets.Map(this.largeJson);
}

/// <summary>What a store call costs before it reaches the database.</summary>
[MemoryDiagnoser]
public class StoreMicro
{
    private Store store = null!;
    private Guid run;

    [Params("sqlite", "postgres")]
    public string Kind { get; set; } = "sqlite";

    [GlobalSetup]
    public async Task Setup()
    {
        this.store = await Store.OpenAsync(this.Kind);
        this.run = await this.store.Provider!.ExecutionHistory.CreateExecutionAsync(new Workflow.Persistence.Models.ExecutionRecord(Guid.NewGuid(), Guid.NewGuid(), ExecutionState.Running, DateTimeOffset.UtcNow));
    }

    [GlobalCleanup]
    public async Task Cleanup() => await this.store.DisposeAsync();

    [Benchmark(Baseline = true, Description = "SELECT 1 on a pooled connection")]
    public Task<Workflow.Persistence.Models.HealthCheckResult> Bare() => this.store.Provider!.HealthCheckAsync();

    [Benchmark(Description = "read one run by id")]
    public Task<Workflow.Persistence.Models.ExecutionRecord?> Read() => this.store.Provider!.ExecutionHistory.GetExecutionAsync(this.run);
}
