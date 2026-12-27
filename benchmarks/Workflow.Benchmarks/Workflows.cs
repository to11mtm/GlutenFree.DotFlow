namespace Workflow.Benchmarks;

using System.Text.Json;
using LanguageExt;
using Workflow.Core.Models;
using Workflow.Modules.Abstractions;

/// <summary>The workflows that are measured.</summary>
internal static class Workflows
{
    public static readonly IReadOnlyDictionary<string, Func<WorkflowDefinition>> All = new Dictionary<string, Func<WorkflowDefinition>>(StringComparer.OrdinalIgnoreCase)
    {
        ["chain1"] = () => Chain(1),
        ["chain10"] = () => Chain(10),
        ["chain100"] = () => Chain(100),
        ["wide100"] = () => Wide(100),
        ["loop1000"] = () => Loop(1000),
    };

    /// <summary>Nodes in a row. Each hands on its input and nothing else.</summary>
    public static WorkflowDefinition Chain(int nodes, bool resumable = false, string module = PassModule.Id)
        => Define(
            $"chain{nodes}",
            Enumerable.Range(0, nodes).Select(i => Node($"n{i}", module)),
            Enumerable.Range(1, nodes - 1).Select(i => Edge($"n{i - 1}", "output", $"n{i}", "input")),
            resumable);

    /// <summary>One node, then many side by side.</summary>
    public static WorkflowDefinition Wide(int branches)
        => Define(
            $"wide{branches}",
            Enumerable.Range(0, branches).Select(i => Node($"b{i}", PassModule.Id)).Prepend(Node("start", PassModule.Id)),
            Enumerable.Range(0, branches).Select(i => Edge("start", "output", $"b{i}", "input")));

    /// <summary>A for-each over numbers with one node as its body, and one node after it.</summary>
    public static WorkflowDefinition Loop(int items, int? limit = null)
        => Define(
            $"loop{items}",
            new[]
            {
                Node("loop", "builtin.loop.foreach", ("collection", Enumerable.Range(0, items).ToArray()), ("maxIterations", limit ?? items + 1)),
                Node("body", PassModule.Id),
                Node("after", PassModule.Id),
            },
            new[] { Edge("loop", "loopBody", "body", "input"), Edge("loop", "done", "after", "input") });

    /// <summary>A node that makes a text of this size, then nodes that hand it on.</summary>
    public static WorkflowDefinition Payload(int bytes, int nodes, bool resumable = false)
        => Define(
            $"payload{bytes}x{nodes}",
            Enumerable.Range(0, nodes).Select(i => i == 0 ? Node("n0", BlobModule.Id, ("bytes", bytes)) : Node($"n{i}", PassModule.Id)),
            Enumerable.Range(1, nodes - 1).Select(i => Edge($"n{i - 1}", "output", $"n{i}", "input")),
            resumable);

    /// <summary>A step, a wait, a step.</summary>
    public static WorkflowDefinition Waiting()
        => Define(
            "waiting",
            new[] { Node("before", PassModule.Id), Node("wait", "builtin.wait", ("deadline", "30d")), Node("after", PassModule.Id) },
            new[] { Edge("before", "output", "wait", "input"), Edge("wait", "received", "after", "input") });

    private static NodeDefinition Node(string id, string module, params (string Name, object Value)[] properties)
        => new(id, module, id, properties.Select(p => (p.Name, JsonSerializer.SerializeToElement(p.Value))).ToHashMap());

    private static ConnectionDefinition Edge(string from, string port, string to, string input) => new(from, port, to, input);

    private static WorkflowDefinition Define(string name, IEnumerable<NodeDefinition> nodes, IEnumerable<ConnectionDefinition> connections, bool resumable = false)
        => new(
            Guid.NewGuid(),
            name,
            null,
            new Version(1, 0),
            nodes.ToArr(),
            connections.ToArr(),
            HashMap<string, VariableDefinition>.Empty,
            ResumeOnFailover: resumable);
}

/// <summary>Hands on its input as one output. Unlike builtin.passthrough, which repeats everything it was given.</summary>
internal sealed class PassModule : BenchModule
{
    public const string Id = "bench.pass";

    public override string ModuleId => Id;

    public override Task<ModuleResult> ExecuteAsync(ModuleExecutionContext context, CancellationToken cancellationToken = default)
        => Task.FromResult(ModuleResult.Ok(new Dictionary<string, object?> { ["output"] = context.Inputs.GetValueOrDefault("input") ?? "x" }));
}

/// <summary>Makes a text of the size it is told.</summary>
internal sealed class BlobModule : BenchModule
{
    public const string Id = "bench.blob";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> Texts = new();

    public override string ModuleId => Id;

    public override Task<ModuleResult> ExecuteAsync(ModuleExecutionContext context, CancellationToken cancellationToken = default)
        => Task.FromResult(ModuleResult.Ok(new Dictionary<string, object?>
        {
            ["output"] = Texts.GetOrAdd(Convert.ToInt32(context.Properties["bytes"], System.Globalization.CultureInfo.InvariantCulture), Text),
        }));

    // Hard to compress: both Postgres and the checkpoint format would make a repeated letter vanish.
    private static string Text(int size)
    {
        var bytes = new byte[size * 3 / 4];
        new Random(1).NextBytes(bytes);
        return Convert.ToBase64String(bytes).Replace('+', 'a').Replace('/', 'b');
    }
}

internal abstract class BenchModule : IWorkflowModule
{
    public abstract string ModuleId { get; }

    public string DisplayName => this.ModuleId;

    public string Category => "Benchmark";

    public string Description => "Only for measuring";

    public string Icon => string.Empty;

    public Version Version => new(1, 0, 0);

    public ModuleSchema Schema { get; } = new(
        Inputs: Arr.create(new PortDefinition("input", "Input", typeof(object), IsRequired: false)),
        Outputs: Arr.create(new PortDefinition("output", "Output", typeof(object), IsRequired: false)),
        Properties: Arr.create(new ModulePropertyDefinition("bytes", "Bytes", typeof(int), "Size", false)));

    public ValidationResult ValidateConfiguration(IReadOnlyDictionary<string, object?> configuration) => ValidationResult.Success();

    public abstract Task<ModuleResult> ExecuteAsync(ModuleExecutionContext context, CancellationToken cancellationToken = default);
}
