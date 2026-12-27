// ────────────────────────────────────────────────────────────────────────────────
// Copyright © GlutenFree 2025. Made with love by Ami-Chan! UwU 💖
// Licensed under the MIT License.
// ────────────────────────────────────────────────────────────────────────────────

using System.Globalization;
using System.Text.Json;
using Akka.Actor;
using FluentAssertions;
using LanguageExt;
using MessagePack;
using Workflow.Core.Models;
using Workflow.Engine.Messages;
using Workflow.Engine.Serialization;
using Workflow.Engine.Serialization.JsonConverters;
using static LanguageExt.Prelude;

namespace Workflow.Tests.Engine;

/// <summary>
/// Tests the serialization HOCON through a real ActorSystem, so a serializer that can't load
/// (as Akka.Serialization.MessagePack2 can't on Akka 1.6) fails here~ 📦
/// </summary>
public sealed class WorkflowMessagePackSerializerTests : IDisposable
{
    private readonly ActorSystem system =
        ActorSystem.Create("msgpack-tests", MsgPack2Setup.CreateSerializationConfig());

    /// <inheritdoc/>
    public void Dispose() => this.system.Dispose();

    [Theory]
    [InlineData(typeof(IWorkflowMessage))]
    [InlineData(typeof(WorkflowDefinition))]
    [InlineData(typeof(NodeDefinition))]
    [InlineData(typeof(ConnectionDefinition))]
    [InlineData(typeof(VariableDefinition))]
    [InlineData(typeof(NodeExecutionState))]
    public void BoundTypes_UseTheWorkflowSerializer(Type type) =>
        this.system.Serialization.FindSerializerForType(type).Should().BeOfType<WorkflowMessagePackSerializer>();

    [Fact]
    public void SimpleMessage_RoundTrips()
    {
        var original = new CancelExecution(Guid.NewGuid());

        this.RoundTrip(original).Should().Be(original);
    }

    [Fact]
    public void StatusResponse_RoundTripsLanguageExtMembers()
    {
        var original = new WorkflowStatusResponse(
            Guid.NewGuid(),
            ExecutionState.Running,
            Progress: 50,
            HashMap(("node1", NodeExecutionState.Completed)),
            StartTime: DateTimeOffset.UtcNow,
            EndTime: None,
            Error: Some("oops"));

        var result = this.RoundTrip(original);

        result.ExecutionId.Should().Be(original.ExecutionId);
        result.NodeStates["node1"].Should().Be(NodeExecutionState.Completed);
        result.EndTime.IsNone.Should().BeTrue();
        (result.Error == Some("oops")).Should().BeTrue();
    }

    [Fact]
    public void CreateWorkflowInstance_RoundTripsTheDefinition()
    {
        var original = new CreateWorkflowInstance(
            Guid.NewGuid(),
            new WorkflowDefinition(
                Id: Guid.NewGuid(),
                Name: "Test Workflow",
                Description: "round trip",
                Version: new Version(1, 2, 3),
                Nodes: new Arr<NodeDefinition>(),
                Connections: new Arr<ConnectionDefinition>(),
                Variables: HashMap<string, VariableDefinition>()),
            HashMap(("input1", (object?)"value1")));

        var result = this.RoundTrip(original);

        result.Definition.Name.Should().Be("Test Workflow");
        result.Definition.Version.Should().Be(new Version(1, 2, 3));
        result.Inputs["input1"].Should().Be("value1");
    }

    public static TheoryData<string, object?> SupportedValues() => new()
    {
        { "null", null },
        { "string", "héllo" },
        { "bool", true },
        { "sbyte", (sbyte)-5 },
        { "byte", (byte)5 },
        { "short", (short)-300 },
        { "ushort", (ushort)300 },
        { "int", 5 },
        { "uint", 5u },
        { "long", 5L },
        { "long-big", long.MaxValue },
        { "ulong", ulong.MaxValue },
        { "float", 1.1f },
        { "double", 0.1 },
        { "double-nan", double.NaN },
        { "decimal", 79228162514264337593543950335m },
        { "decimal-scale", 1.500m },
        { "char", 'x' },
        { "guid", Guid.NewGuid() },
        { "datetime-utc", new DateTime(2026, 1, 2, 3, 4, 5, 6, DateTimeKind.Utc) },
        { "datetime-local", new DateTime(2026, 1, 2, 3, 4, 5, 6, DateTimeKind.Local) },
        { "datetime-unspecified", new DateTime(2026, 1, 2, 3, 4, 5, 6, DateTimeKind.Unspecified) },
        { "datetimeoffset", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(5.5)) },
        { "timespan", TimeSpan.FromMilliseconds(1234.5) },
        { "bytes", new byte[] { 0, 1, 255 } },
        { "json-object", JsonDocument.Parse("{\"a\":[1,2.50,{\"b\":null}]}").RootElement },
        { "json-number", JsonDocument.Parse("12345678901234567890.5").RootElement },
        { "json-string", JsonDocument.Parse("\"s\"").RootElement },
        { "object-array", new object?[] { 1, "a", null } },
        { "list", new List<object?> { 1, 2L, "a", null, new List<object?> { 3.5 } } },
        { "dict", new Dictionary<string, object?> { ["a"] = 1, ["b"] = null, ["c"] = new Dictionary<string, object?> { ["d"] = (byte)1 } } },
        { "dict-ignore-case", new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Key"] = 1 } },
        { "string-dict", new Dictionary<string, string> { ["a"] = "b" } },
        { "string-dict-ignore-case", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Content-Type"] = "x" } },
        { "dateonly", new DateOnly(2026, 1, 2) },
        { "timeonly", new TimeOnly(3, 4, 5, 6) },
        { "uri-absolute", new Uri("http://x/a b?q=1#f") },
        { "uri-relative", new Uri("a/b?q=1", UriKind.Relative) },
        { "json-object-node", System.Text.Json.Nodes.JsonNode.Parse("{\"a\":[1,2.50,{\"b\":null}]}") },
        { "json-array-node", System.Text.Json.Nodes.JsonNode.Parse("[1,\"x\",null,{\"k\":true}]") },
        { "workflow-error", new WorkflowError("ValidationError", "bad", "n1", new Dictionary<string, object?> { ["code"] = 7, ["tags"] = new List<object?> { "a" } }, new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), "at x") },
        { "workflow-error-minimal", new WorkflowError("IOException", "m", null, null, new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(1))) },
        { "string-array", new[] { "a", null!, "c" } },
        { "int-array", new[] { 1, 2, 3 } },
        { "long-array", new[] { 1L, long.MaxValue } },
        { "double-array", new[] { 0.5, double.NaN } },
        { "bool-array", new[] { true, false } },
        { "guid-array", new[] { Guid.NewGuid(), Guid.Empty } },
        { "empty-int-array", System.Array.Empty<int>() },
        { "string-list", new List<string> { "a", null!, "b" } },
        { "int-list", new List<int> { 1, 2 } },
        { "double-list", new List<double> { 1.5 } },
        { "decimal-list", new List<decimal> { 1.50m } },
        { "datetime-list", new List<DateTime> { new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc) } },
        { "dateonly-list", new List<DateOnly> { new(2026, 1, 2) } },
        { "dict-list", new List<Dictionary<string, object?>> { new() { ["a"] = 1 }, new(StringComparer.Ordinal) { ["b"] = null } } },
        { "readonly-dict-list", new List<IReadOnlyDictionary<string, object?>> { new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = 1L, ["name"] = "x", ["blob"] = new byte[] { 1 } } } },
        { "readonly-dict-array", new IReadOnlyDictionary<string, object?>[] { new Dictionary<string, object?> { ["id"] = 1L } } },
        { "empty-readonly-dict-array", System.Array.Empty<IReadOnlyDictionary<string, object?>>() },
        { "dict-array", new[] { new Dictionary<string, object?> { ["a"] = "b" } } },
        { "int-dict", new Dictionary<string, int>(StringComparer.Ordinal) { ["a"] = 1, ["b"] = 2 } },
        { "int-dict-ignore-case", new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["A"] = 1 } },
        { "double-dict", new Dictionary<string, double> { ["pi"] = 3.14 } },
        { "dict-of-dicts", new Dictionary<string, Dictionary<string, object?>> { ["x"] = new() { ["y"] = 1 } } },
    };

    [Theory]
    [MemberData(nameof(SupportedValues))]
    public void InputValue_ArrivesWithTheSameClrTypeAndValue(string name, object? value)
    {
        _ = name;
        var inputs = HashMap(
            ("plain", value),
            ("inDict", (object?)new Dictionary<string, object?> { ["v"] = value }),
            ("inList", (object?)new List<object?> { value }));

        var result = this.RoundTrip(new CreateWorkflowInstance(Guid.NewGuid(), SimpleDefinition(), inputs));

        AssertSame(value, result.Inputs["plain"], "plain");
        AssertSame(value, ((Dictionary<string, object?>)result.Inputs["inDict"]!)["v"], "inDict");
        AssertSame(value, ((List<object?>)result.Inputs["inList"]!)[0], "inList");
    }

    [Fact]
    public void InputValue_IgnoreCaseComparerSurvives()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Content-Type"] = "x" };
        var result = this.RoundTrip(new CreateWorkflowInstance(Guid.NewGuid(), SimpleDefinition(), HashMap(("h", (object?)headers))));

        ((Dictionary<string, string>)result.Inputs["h"]!)["content-type"].Should().Be("x");
    }

    [Fact]
    public void WebhookShapedInputs_RoundTrip()
    {
        var payload = new Dictionary<string, object?>
        {
            ["body"] = new Dictionary<string, object?> { ["n"] = 5L, ["tags"] = new List<object?> { "a", 1.5, true, null } },
            ["headers"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["X-A"] = "1" },
            ["query"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            ["method"] = "POST",
            ["receivedAt"] = DateTimeOffset.UtcNow,
        };

        var result = this.RoundTrip(new CreateWorkflowInstance(Guid.NewGuid(), SimpleDefinition(), HashMap(("__webhook__", (object?)payload))));

        AssertSame(payload, result.Inputs["__webhook__"], "__webhook__");
    }

    [Fact]
    public void CreateWorkflowInstance_CarriesTheRequestedRevisionAndTheDefinitionsOwn()
    {
        var result = this.RoundTrip(new CreateWorkflowInstance(
            Guid.NewGuid(), SimpleDefinition() with { Revision = 4 }, HashMap<string, object?>(), Revision: 3));

        (result.Revision, result.Definition.Revision).Should().Be((3, 4));
    }

    [Fact]
    public void CreateWorkflowInstance_CarriesTheStartOptions()
    {
        var options = new ExecutionStartOptions("caller", VariableWriteMode.Dual);

        var result = this.RoundTrip(new CreateWorkflowInstance(Guid.NewGuid(), SimpleDefinition(), HashMap<string, object?>(), options));

        result.StartOptions.Should().Be(options);
        this.RoundTrip(new CreateWorkflowInstance(Guid.NewGuid(), SimpleDefinition(), HashMap<string, object?>())).StartOptions.Should().BeNull();
    }

    [Fact]
    public void RichDefinition_RoundTripsToAnEqualDefinition()
    {
        var original = RichDefinition();

        var result = this.RoundTrip(new CreateWorkflowInstance(original.Id, original, HashMap<string, object?>())).Definition;

        CanonicalJson(result).Should().Be(CanonicalJson(original));
        result.Version.Should().Be(original.Version);
        result.Nodes.Count.Should().Be(original.Nodes.Count);
        result.Tags!.Value.ToArray().Should().Equal(original.Tags!.Value.ToArray());
        result.CreatedAt.Should().Be(original.CreatedAt);
        result.ErrorHandling.Should().Be(original.ErrorHandling);
        result.Trigger!.Configuration!.Value["path"].Should().Be("/hook");
        foreach (var (before, after) in original.Nodes.Zip(result.Nodes))
        {
            after.Id.Should().Be(before.Id);
            after.Position.Should().Be(before.Position);
            after.RetryPolicy.Should().Be(before.RetryPolicy);
            after.ErrorHandling.Should().Be(before.ErrorHandling);
            after.Timeout.Should().Be(before.Timeout);
            after.RegionId.Should().Be(before.RegionId);
            (after.Metadata is null).Should().Be(before.Metadata is null);
            after.Properties.Count.Should().Be(before.Properties.Count);
            foreach (var (key, value) in before.Properties)
            {
                after.Properties[key].ValueKind.Should().Be(value.ValueKind, key);
                after.Properties[key].GetRawText().Should().Be(value.GetRawText(), key);
            }
        }

        result.Connections.ToArray().Should().Equal(original.Connections.ToArray());
        result.Connections.Count(c => c.IsRunAfter).Should().Be(1);
        result.Variables["secret"].IsSecret.Should().BeTrue();
        result.Variables["count"].InitialValue!.Value.GetInt32().Should().Be(3);
        result.Variables["none"].InitialValue.Should().BeNull();
    }

    [Fact]
    public void DefinitionModels_RoundTripOnTheirOwn()
    {
        var definition = RichDefinition();

        this.RoundTrip(definition).Should().Match<WorkflowDefinition>(d => CanonicalJson(d) == CanonicalJson(definition));
        var node = definition.Nodes[0];
        this.RoundTrip(node).Properties.Count.Should().Be(node.Properties.Count);
        this.RoundTrip(definition.Connections[0]).Should().Be(definition.Connections[0]);
        this.RoundTrip(definition.Variables["count"]).InitialValue!.Value.GetInt32().Should().Be(3);
    }

    [Fact]
    public void AllSupervisorMessages_RoundTrip()
    {
        var id = Guid.NewGuid();
        var wf = Guid.NewGuid();

        this.RoundTrip(new WorkflowInstanceCreated(id, wf)).Should().Be(new WorkflowInstanceCreated(id, wf));
        this.RoundTrip(new GetWorkflowStatus(id)).Should().Be(new GetWorkflowStatus(id));
        this.RoundTrip(new CancelExecution(id)).Should().Be(new CancelExecution(id));
        this.RoundTrip(new CancelExecution(id, "ann")).Should().Be(new CancelExecution(id, "ann"));

        var failed = this.RoundTrip(new WorkflowInstanceCreationFailed(wf, new[] { "a", "b" }.ToArr()));
        failed.WorkflowId.Should().Be(wf);
        failed.Errors.ToArray().Should().Equal("a", "b");

        var status = this.RoundTrip(new WorkflowStatusResponse(
            id, ExecutionState.Failed, 100, HashMap(("n", NodeExecutionState.Failed)), DateTimeOffset.UtcNow, Some(DateTimeOffset.UtcNow), Some("boom")));
        status.State.Should().Be(ExecutionState.Failed);
        status.EndTime.IsSome.Should().BeTrue();
        status.Error.IfNone(string.Empty).Should().Be("boom");
    }

    [Fact]
    public void StatusFailure_CrossesTheWireWithItsMessage()
    {
        var original = new Status.Failure(new InvalidOperationException("nope"));

        var result = (Status.Failure)Akka.Serialization.Serialization.WithTransport(
            (ExtendedActorSystem)this.system,
            () =>
            {
                var serializer = this.system.Serialization.FindSerializerFor(original);
                var manifest = Akka.Serialization.Serialization.ManifestFor(serializer, original);
                return this.system.Serialization.Deserialize(serializer.ToBinary(original), serializer.Identifier, manifest);
            });

        result.Cause.Message.Should().Contain("nope");
    }

    public static TheoryData<string, object> UnsupportedValues() => new()
    {
        { "HashSet", new System.Collections.Generic.HashSet<string> { "a" } },
        { "custom", new Sentinel() },
        { "dict-int-keys", new Dictionary<int, object?> { [1] = 1 } },
        { "stream", new MemoryStream() },
        { "exception", new InvalidOperationException("boom") },
        { "delegate", new Func<int>(() => 1) },
        { "task", Task.CompletedTask },
        { "enum", DayOfWeek.Monday },
        { "hashmap", HashMap(("a", 1)) },
        { "arr", Arr.create(1, 2) },
        { "nullable-list", new List<int?> { 1 } },
        { "custom-list", new List<Sentinel> { new() } },
        { "custom-array", new[] { new Sentinel() } },
        { "jagged-array", new[] { new[] { 1 } } },
        { "keyvalue-pair", new KeyValuePair<string, object?>("a", 1) },
        { "json-value", System.Text.Json.Nodes.JsonValue.Create("s")! },
        { "enumerable", Enumerable.Range(1, 2).Select(i => i) },
        { "custom-dict-value", new Dictionary<string, Sentinel> { ["a"] = new() } },
        { "readonly-dict-impl", new System.Collections.ObjectModel.ReadOnlyDictionary<string, object?>(new Dictionary<string, object?>()) },
    };

    [Theory]
    [MemberData(nameof(UnsupportedValues))]
    public void UnsupportedInput_FailsAtTheSenderNamingTheInputAndType(string name, object value)
    {
        _ = name;
        var message = new CreateWorkflowInstance(
            Guid.NewGuid(),
            SimpleDefinition(),
            HashMap(("good", (object?)1), ("bad", (object?)new Dictionary<string, object?> { ["list"] = new List<object?> { 1, value } })));

        var act = () => this.system.Serialization.FindSerializerFor(message).ToBinary(message);

        act.Should().Throw<WireSerializationException>()
            .Which.Message.Should().Contain("input 'bad'['list'][1]").And.Contain(value.GetType().FullName!);
        var check = () => WorkflowMessagePackSerializer.EnsureSendable(message);
        check.Should().Throw<WireSerializationException>();
    }

    [Fact]
    public void CustomComparerDictionary_FailsAtTheSender()
    {
        var dict = new Dictionary<string, object?>(StringComparer.CurrentCultureIgnoreCase) { ["a"] = 1 };
        var message = new CreateWorkflowInstance(Guid.NewGuid(), SimpleDefinition(), HashMap(("d", (object?)dict)));

        var act = () => WorkflowMessagePackSerializer.EnsureSendable(message);

        act.Should().Throw<WireSerializationException>().Which.Message.Should().Contain("input 'd'").And.Contain("comparer");
    }

    [Fact]
    public void UndefinedJsonElements_FailAtTheSenderNamingTheProperty()
    {
        var definition = SimpleDefinition() with
        {
            Nodes = new[] { new NodeDefinition("n1", "m", "N", HashMap(("prop", default(JsonElement)))) }.ToArr(),
        };
        var act = () => WorkflowMessagePackSerializer.EnsureSendable(new CreateWorkflowInstance(Guid.NewGuid(), definition, HashMap<string, object?>()));
        act.Should().Throw<WireSerializationException>().Which.Message.Should().Contain("node 'n1'").And.Contain("'prop'");

        var inputs = () => WorkflowMessagePackSerializer.EnsureSendable(
            new CreateWorkflowInstance(Guid.NewGuid(), SimpleDefinition(), HashMap(("je", (object?)default(JsonElement)))));
        inputs.Should().Throw<WireSerializationException>().Which.Message.Should().Contain("input 'je'");
    }

    [Fact]
    public void DeepInputs_FailAtTheSenderAndDeepNestingBelowTheCapWorks()
    {
        var ok = Nest(WireValues.MaxDepth + 1);
        var tooDeep = Nest(WireValues.MaxDepth + 2);

        this.RoundTrip(new CreateWorkflowInstance(Guid.NewGuid(), SimpleDefinition(), HashMap(("d", (object?)ok)))).Inputs["d"].Should().NotBeNull();
        var act = () => WorkflowMessagePackSerializer.EnsureSendable(
            new CreateWorkflowInstance(Guid.NewGuid(), SimpleDefinition(), HashMap(("d", (object?)tooDeep))));
        act.Should().Throw<WireSerializationException>().Which.Message.Should().Contain("input 'd'").And.Contain("deeper");

        var cyclic = new List<object?>();
        cyclic.Add(cyclic);
        var cycle = () => WorkflowMessagePackSerializer.EnsureSendable(
            new CreateWorkflowInstance(Guid.NewGuid(), SimpleDefinition(), HashMap(("c", (object?)cyclic))));
        cycle.Should().Throw<WireSerializationException>();
    }

    [Fact]
    public void PayloadNamingAClrType_CannotInstantiateIt()
    {
        Sentinel.Created = false;
        var hostile = new CreateWorkflowInstanceWire(
            Guid.NewGuid(),
            JsonSerializer.SerializeToUtf8Bytes(SimpleDefinition(), JsonSerializerOptionsExtensions.CreateWorkflowJsonOptions()),
            new[] { "x" },
            new[] { new WireValue(typeof(Sentinel).AssemblyQualifiedName!, typeof(Sentinel).AssemblyQualifiedName) },
            null);
        var bytes = MessagePackSerializer.Serialize(hostile, MsgPack2Setup.WorkflowOptions);
        var serializer = this.system.Serialization.FindSerializerForType(typeof(CreateWorkflowInstance));

        var act = () => serializer.FromBinary(bytes, typeof(CreateWorkflowInstance));

        act.Should().Throw<InvalidDataException>().Which.Message.Should().Contain("unknown tag");
        Sentinel.Created.Should().BeFalse();
    }

    [Fact]
    public void ManifestNamingANonWorkflowType_IsRejected()
    {
        Sentinel.Created = false;
        var serializer = this.system.Serialization.FindSerializerForType(typeof(IWorkflowMessage));
        var bytes = MessagePackSerializer.Serialize(new Sentinel(), MsgPack2Setup.WorkflowOptions);
        Sentinel.Created = false;

        var act = () => serializer.FromBinary(bytes, typeof(Sentinel));
        var process = () => serializer.FromBinary(bytes, typeof(System.Diagnostics.ProcessStartInfo));

        act.Should().Throw<NotSupportedException>();
        process.Should().Throw<NotSupportedException>();
        Sentinel.Created.Should().BeFalse();
    }

    [Fact]
    public void MalformedPayloads_FailWithAnExceptionAndNothingElse()
    {
        var serializer = this.system.Serialization.FindSerializerForType(typeof(CreateWorkflowInstance));
        var garbage = new byte[] { 0xC7, 0x05, 0x64, 1, 2, 3, 4, 5 }; // an ext-type payload, as typeless would write

        var act = () => serializer.FromBinary(garbage, typeof(CreateWorkflowInstance));
        var tooDeep = () => serializer.FromBinary(
            MessagePackSerializer.Serialize(
                new CreateWorkflowInstanceWire(Guid.NewGuid(), System.Array.Empty<byte>(), new[] { "k" }, new[] { NestWire(WireValues.MaxDepth + 5) }, null),
                MsgPack2Setup.WorkflowOptions),
            typeof(CreateWorkflowInstance));

        act.Should().Throw<Exception>();
        tooDeep.Should().Throw<Exception>();
    }

    [Fact]
    public void NullInAStringDictionary_RoundTrips()
    {
        var headers = new Dictionary<string, string> { ["a"] = null!, ["b"] = string.Empty };

        var result = this.RoundTrip(new CreateWorkflowInstance(Guid.NewGuid(), SimpleDefinition(), HashMap(("h", (object?)headers))));

        result.Inputs["h"].Should().BeOfType<Dictionary<string, string>>().Which.Should().Equal(headers);
    }

    [Fact]
    public void DeeplyNestedJson_IsReadableByTheReceiverOrRefusedAtTheSender()
    {
        static CreateWorkflowInstance With(int depth)
        {
            var options = new JsonDocumentOptions { MaxDepth = 1000 };
            var json = JsonDocument.Parse(new string('[', depth) + new string(']', depth), options).RootElement.Clone();
            return new CreateWorkflowInstance(Guid.NewGuid(), SimpleDefinition(), HashMap(("j", (object?)json)));
        }

        this.RoundTrip(With(200)).Inputs["j"].Should().BeOfType<JsonElement>();

        var tooDeep = () => WorkflowMessagePackSerializer.EnsureSendable(With(300));
        tooDeep.Should().Throw<WireSerializationException>().WithMessage("*input 'j'*");
    }

    private static WireValue NestWire(int depth)
    {
        var value = new WireValue("null");
        for (var i = 0; i < depth; i++)
        {
            value = new WireValue("list", Items: new[] { value });
        }

        return value;
    }

    private static List<object?> Nest(int depth)
    {
        var inner = new List<object?>();
        var current = inner;
        for (var i = 1; i < depth; i++)
        {
            var next = new List<object?>();
            current.Add(next);
            current = next;
        }

        return inner;
    }

    internal static string CanonicalJson(WorkflowDefinition definition) =>
        JsonSerializer.Serialize(definition, JsonSerializerOptionsExtensions.CreateWorkflowJsonOptions());

    private static WorkflowDefinition SimpleDefinition() => new(
        Guid.NewGuid(), "Simple", null, new Version(1, 0), default, default, HashMap<string, VariableDefinition>());

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    internal static WorkflowDefinition RichDefinition()
    {
        var nodes = new[]
        {
            new NodeDefinition(
                "start", "core.http", "Fetch",
                HashMap(
                    ("url", Json("\"https://example.com/{{input.id}}\"")),
                    ("retries", Json("3")),
                    ("ratio", Json("0.25")),
                    ("flag", Json("false")),
                    ("nothing", Json("null")),
                    ("headers", Json("{\"A\":[1,2,{\"deep\":true}]}"))),
                new Position(12.5, -40),
                new ErrorHandling(ErrorBehavior.UseErrorHandler, "onError", 4),
                Timeout: 30000,
                RetryPolicy: new RetryPolicy(5, 250, 1.5, 9000),
                Metadata: HashMap(("streaming", "true"), ("note", "ünï")),
                RegionId: null),
            new NodeDefinition("loop", "core.loop", "Loop", HashMap(("items", Json("[1,2,3]")))),
            new NodeDefinition(
                "child", "core.log", "Child", HashMap(("message", Json("\"hi\""))),
                new Position(0, 0), null, null, null, HashMap(("buffer", "16")), RegionId: "loop"),
            new NodeDefinition("onError", "core.log", "Handler", HashMap<string, JsonElement>()),
        };
        var connections = new[]
        {
            new ConnectionDefinition("start", "out", "loop", "in"),
            new ConnectionDefinition("loop", "item", "child", "in", Condition: "item > 1", Priority: 2, BufferCapacity: 32),
            new ConnectionDefinition("child", "done", "onError", "in", Kind: ConnectionKind.RunAfter),
        };

        return new WorkflowDefinition(
            Guid.NewGuid(),
            "Rich",
            "everything set",
            new Version(2, 3, 4),
            nodes.ToArr(),
            connections.ToArr(),
            HashMap(
                ("count", new VariableDefinition("count", PropertyType.Int, Json("3"), "a count", VariableSeedMode.AlwaysOverride)),
                ("secret", new VariableDefinition("secret", PropertyType.String, Json("\"s3\""), null, VariableSeedMode.SeedOnly, true)),
                ("none", new VariableDefinition("none", PropertyType.Object))),
            new TriggerDefinition(TriggerType.Webhook, HashMap(("path", "/hook"))),
            new ErrorHandling(ErrorBehavior.Retry, null, 2),
            new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.FromHours(2)),
            new DateTimeOffset(2026, 3, 5, 5, 6, 7, TimeSpan.Zero),
            new[] { "a", "b" }.ToArr());
    }

    internal static void AssertSame(object? expected, object? actual, string path)
    {
        if (expected is null)
        {
            actual.Should().BeNull(path);
            return;
        }

        actual.Should().NotBeNull(path);
        actual!.GetType().Should().Be(expected.GetType(), path);
        switch (expected)
        {
            case double d when double.IsNaN(d):
                double.IsNaN((double)actual).Should().BeTrue(path);
                break;
            case JsonElement je:
                ((JsonElement)actual).GetRawText().Should().Be(je.GetRawText(), path);
                break;
            case DateTime dt:
                ((DateTime)actual).Kind.Should().Be(dt.Kind, path);
                ((DateTime)actual).Ticks.Should().Be(dt.Ticks, path);
                break;
            case byte[] bytes:
                ((byte[])actual).Should().Equal(bytes, path);
                break;
            case decimal m:
                actual.Should().Be(m, path);
                decimal.GetBits((decimal)actual).Should().Equal(decimal.GetBits(m), path);
                break;
            case Dictionary<string, object?> dict:
                var got = (Dictionary<string, object?>)actual;
                got.Keys.Should().Equal(dict.Keys, path);
                got.Comparer.Equals("A", "a").Should().Be(dict.Comparer.Equals("A", "a"), path);
                foreach (var (k, v) in dict)
                {
                    AssertSame(v, got[k], $"{path}.{k}");
                }

                break;
            case System.Collections.IDictionary idict when expected is not Dictionary<string, string>:
                var gotDict = (System.Collections.IDictionary)actual;
                gotDict.Count.Should().Be(idict.Count, path);
                foreach (System.Collections.DictionaryEntry entry in idict)
                {
                    AssertSame(entry.Value, gotDict[entry.Key], $"{path}['{entry.Key}']");
                }

                var comparerOf = (object o) => o.GetType().GetProperty("Comparer")!.GetValue(o)!;
                ((StringComparer)(comparerOf(actual) as StringComparer ?? StringComparer.Ordinal)).Equals("A", "a")
                    .Should().Be(((StringComparer)(comparerOf(expected) as StringComparer ?? StringComparer.Ordinal)).Equals("A", "a"), path);
                break;
            case System.Text.Json.Nodes.JsonNode node:
                ((System.Text.Json.Nodes.JsonNode)actual).ToJsonString().Should().Be(node.ToJsonString(), path);
                break;
            case WorkflowError error:
                var gotError = (WorkflowError)actual;
                gotError.ErrorType.Should().Be(error.ErrorType, path);
                gotError.Message.Should().Be(error.Message, path);
                gotError.NodeId.Should().Be(error.NodeId, path);
                gotError.OccurredAt.Should().Be(error.OccurredAt, path);
                gotError.OccurredAt.Offset.Should().Be(error.OccurredAt.Offset, path);
                gotError.StackTrace.Should().Be(error.StackTrace, path);
                AssertSame(error.Data, gotError.Data, $"{path}.Data");
                break;
            case Dictionary<string, string> sdict:
                var sgot = (Dictionary<string, string>)actual;
                sgot.Should().Equal(sdict, path);
                sgot.Comparer.Equals("A", "a").Should().Be(sdict.Comparer.Equals("A", "a"), path);
                break;
            case System.Collections.IList list:
                var gotList = (System.Collections.IList)actual;
                gotList.Count.Should().Be(list.Count, path);
                for (var i = 0; i < list.Count; i++)
                {
                    AssertSame(list[i], gotList[i], $"{path}[{i}]");
                }

                break;
            default:
                actual.Should().Be(expected, path);
                break;
        }
    }

    private sealed class Sentinel
    {
        public Sentinel() => Created = true;

        public static bool Created { get; set; }
    }

    private T RoundTrip<T>(T message)
        where T : notnull
    {
        var serializer = this.system.Serialization.FindSerializerFor(message);
        return (T)serializer.FromBinary(serializer.ToBinary(message), typeof(T));
    }
}
