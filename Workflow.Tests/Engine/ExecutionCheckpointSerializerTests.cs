// <copyright file="ExecutionCheckpointSerializerTests.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using System.Buffers.Binary;
using System.Text.Json;
using Akka.Actor;
using FluentAssertions;
using LanguageExt;
using LinqToDB.Data;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Workflow.Core.Models;
using Workflow.Engine.Messages;
using Workflow.Engine.Models;
using Workflow.Engine.Serialization;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Builtin;
using Workflow.Modules.Builtin.Flow;
using Workflow.Modules.Builtin.Http;
using Workflow.Modules.Builtin.Script;
using Workflow.Modules.Database.Abstractions;
using Workflow.Modules.Database.Builtin;
using Workflow.Modules.Database.Configuration;
using Workflow.Modules.Database.Connections;
using Workflow.Modules.Database.Linq.Execution;
using Workflow.Modules.Database.Models;
using Workflow.Modules.Database.Providers;
using Workflow.Scripting;
using Workflow.Scripting.Lua;
using Workflow.Scripting.Roslyn;
using static LanguageExt.Prelude;

namespace Workflow.Tests.Engine;

/// <summary>
/// The checkpoint serializer: full round trip, every supported value type, outputs captured from real
/// modules, refusals, bad versions and bytes, and a golden payload that pins the format.
/// </summary>
public sealed class ExecutionCheckpointSerializerTests
{
    // A checkpoint of format version 1 written by this serializer. If a change makes this fail, the format
    // changed: bump ExecutionCheckpoint.CurrentVersion, keep a reader for this version, and add a constant for the
    // new one (see GoldenPayload_Regenerate). Never regenerate this one: it stands for runs that are waiting out there.
    private const string GoldenBase64 =
        "AAAAAZPHCmLSAAAD7dIAAAKoxQLh8wPeABarRXhlY3V0aW9uSWTZJDIBABAtCAALBQAEAQDwAqhTZXF1ZW5jZQOqRGVmaW5pPQCz" +
        "xQHIeyJpZCI6IjMBABAtCAALBQAEAQDwCyIsIm5hbWUiOiJHb2xkZW4iLCJkZXNjcmlwTADyCCI6InBpbm5lZCBmb3JtYXQiLCJ2" +
        "ZXJzGgAwMS4yPgBzb2RlcyI6W3QAsGEiLCJtb2R1bGVJgwCwYnVpbHRpbi5sb2csAAJqAMBBIiwicHJvcGVydGk8AIB7Im1lc3Nh" +
        "Z4YA4GhpIn19XSwiY29ubmVjhAACXQCSc291cmNlTm9kWAAAZwACEwBSUG9ydE5YACBvdaEAZXRhcmdldCoAFWITAAcqABBp6ACw" +
        "cHJpb3JpdHkiOjByAHJ2YXJpYWJskQBEdiI6exkBEHZCAIF5cGUiOjEsImUBYmFsVmFsdREA8SdzZWVkIjowLCJpc1NlY3JldCI6" +
        "ZmFsc2V9fSwiY3JlYXRlZEF0IjoiMjAyNi0wMS0wMVQwMDoDABErBgD0BCIsInJlc3VtZU9uRmFpbG92ZXJDAPEEqUlucHV0S2V5" +
        "c5KhaaRsaXN0qxIAAX4A8AtzkoWjVGFno2kzMqRUZXh0oTGlQnl0ZXPApDEAgcClSXRlbXPAJAAgpXQ8AAEmAE+jc3RyKAAAEZEo" +
        "AAAdAAEmAC+heCQAAIHArFN0YXJ0TxoC0XOCqENhbGxlcklkpmc6AiOxVkEBsVdyaXRlTW9kZQCpMQAAAQEl2SEAAcIyVDAzOjA0" +
        "OjA1LjABAHQrMDE6MDCsQAAAvwBkkqF2oWSuEgAK8AAiNjSkAB8ypAABAcgAUaRkYXRlJQAWqncADy4AAbCuQ29tcGxldGVkTscC" +
        "QJGhYauEAQMPAHOQrFNraXBwDgCRkaFjq091dHB1XAIALAASqg8AALAA8AeRlKRyb3dzpmNvdW50c6VlcnJvcqVijwESrCUAAsMA" +
        "cJGUhaNUYWfFAWXwHaV0bGlzdKRUZXh0pnJvZGljdKVCeXRlc8CkS2V5c8ClSXRlbXORhaNUYWekHgABKgAYwCQAkpKiaWSkbmFt" +
        "ZSwAEZIsAEGjaTY0KwAooTEsAANQABLAJAAyc3RyJAAfbiQABiWldHUASKNpMzIoADKRoWFyAAKeAAAfAAJOAA9yAAdSpXdmZXJ0" +
        "AAnDAAOXABuWlwAYRW8AAyQADLsAH20kABAfYSQABlGkbnVsbLYAD5AAAQNsADFkdG8jAPII2SEyMDI2LTAxLTAyVDAzOjA0OjA1" +
        "LjABAG8rMDA6MDBpACogpWL5AQFrAAOOAEjEAgECCALwBMCtSW5hY3RpdmVFZGdlc5EBrkEOAPMDYXRlZE5vZGVzkaFiqlJldHJ5" +
        "DgAhYasOANdDb3VudHORAaxTdGFyLADxBrJOb3RSZXN1bWFibGVSZWFzb27AthEA8ANlc1dpdGhvdXRQcm9ncmVzcwI=";

    public static TheoryData<string, object?> SupportedValues() => WorkflowMessagePackSerializerTests.SupportedValues();

    public static TheoryData<string, object> RefusedValues() => WorkflowMessagePackSerializerTests.UnsupportedValues();

    [Fact]
    public void FullCheckpoint_RoundTripsEveryField()
    {
        var original = FullCheckpoint();

        var result = RoundTrip(original);

        AssertSameCheckpoint(original, result);
        result.Version.Should().Be(ExecutionCheckpoint.CurrentVersion);
    }

    [Fact]
    public void EmptyCheckpoint_RoundTrips()
    {
        var original = Checkpoint();

        var result = RoundTrip(original);

        AssertSameCheckpoint(original, result);
        result.StartOptions.Should().BeNull();
        result.NotResumableReason.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(SupportedValues))]
    public void Value_ArrivesWithTheSameClrTypeAsVariableInputAndNodeOutput(string name, object? value)
    {
        _ = name;
        var checkpoint = Checkpoint(
            inputs: new Dictionary<string, object?> { ["plain"] = value, ["inList"] = new List<object?> { value } },
            variables: new Dictionary<string, object?> { ["plain"] = value, ["inDict"] = new Dictionary<string, object?> { ["v"] = value } },
            outputs: new Dictionary<string, IReadOnlyDictionary<string, object?>>
            {
                ["n1"] = new Dictionary<string, object?> { ["plain"] = value, ["inDict"] = new Dictionary<string, object?> { ["v"] = value }, ["inList"] = new List<object?> { value } },
            });

        var result = RoundTrip(checkpoint);

        WorkflowMessagePackSerializerTests.AssertSame(value, result.Inputs["plain"], "input plain");
        WorkflowMessagePackSerializerTests.AssertSame(value, ((List<object?>)result.Inputs["inList"]!)[0], "input inList");
        WorkflowMessagePackSerializerTests.AssertSame(value, result.Variables["plain"], "variable plain");
        WorkflowMessagePackSerializerTests.AssertSame(value, ((Dictionary<string, object?>)result.Variables["inDict"]!)["v"], "variable inDict");
        var n1 = result.NodeOutputs["n1"];
        WorkflowMessagePackSerializerTests.AssertSame(value, n1["plain"], "output plain");
        WorkflowMessagePackSerializerTests.AssertSame(value, ((Dictionary<string, object?>)n1["inDict"]!)["v"], "output inDict");
        WorkflowMessagePackSerializerTests.AssertSame(value, ((List<object?>)n1["inList"]!)[0], "output inList");
    }

    [Fact]
    public void SharedValue_ComesBackAsTwoEqualCopies()
    {
        var shared = new List<object?> { 1, "a" };
        var checkpoint = Checkpoint(variables: new Dictionary<string, object?> { ["a"] = shared, ["b"] = shared });

        var result = RoundTrip(checkpoint);

        var a = (List<object?>)result.Variables["a"]!;
        var b = (List<object?>)result.Variables["b"]!;
        a.Should().Equal(shared);
        b.Should().Equal(shared);
        ReferenceEquals(a, b).Should().BeFalse();
    }

    [Fact]
    public void CyclicValue_IsRefusedByTheDepthCapNamingTheOutput()
    {
        var cycle = new Dictionary<string, object?>();
        cycle["self"] = cycle;
        var checkpoint = Checkpoint(outputs: new Dictionary<string, IReadOnlyDictionary<string, object?>> { ["n1"] = new Dictionary<string, object?> { ["loop"] = cycle } });

        var act = () => ExecutionCheckpointSerializer.Serialize(checkpoint);

        act.Should().Throw<WireSerializationException>().Which.Message.Should().Contain("node 'n1' output 'loop'").And.Contain("refers to itself");
    }

    #region Outputs of real modules

    [Fact]
    public async Task SqliteQueryOutputs_RoundTrip()
    {
        using var db = new SqliteFixture();
        var result = await db.RunQueryAsync("SELECT id, name, score, data, missing FROM t ORDER BY id");
        result.Success.Should().BeTrue(result.ErrorMessage);
        result.Outputs["rows"].Should().BeOfType<List<IReadOnlyDictionary<string, object?>>>();
        result.Outputs["columns"].Should().BeOfType<List<string>>();

        var restored = RoundTripOutputs("db", result.Outputs);

        restored["rows"].Should().BeOfType<List<IReadOnlyDictionary<string, object?>>>();
        var rows = (List<IReadOnlyDictionary<string, object?>>)restored["rows"]!;
        rows.Should().HaveCount(2);
        rows[0]["id"].Should().Be(1L);
        rows[0]["name"].Should().Be("alice");
        rows[0]["score"].Should().Be(1.5);
        ((byte[])rows[0]["data"]!).Should().Equal(1, 2, 3);
        rows[0]["missing"].Should().BeNull();
        rows[0].Should().BeOfType<Dictionary<string, object?>>();
    }

    [Fact]
    public async Task SqliteExecuteOutputs_RoundTrip()
    {
        using var db = new SqliteFixture();
        var result = await new DatabaseExecuteModule().ExecuteAsync(
            db.Context(new Dictionary<string, object?> { ["connectionId"] = "TestDb", ["command"] = "INSERT INTO t (id, name) VALUES (9, 'z')" }),
            CancellationToken.None);
        result.Success.Should().BeTrue(result.ErrorMessage);

        RoundTripOutputs("exec", result.Outputs);
    }

    [Fact]
    public async Task ScriptModuleResults_RoundTripForEachLanguage()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflowScripting();
        services.AddRoslynScripting();
        services.AddLuaScripting();
        using var provider = services.BuildServiceProvider();

        var scripts = new (string Language, string Code)[]
        {
            ("lua", "return { a = 1, b = { 1, 2, 3 }, c = 'x', d = { e = true } }"),
            ("javascript", "return { a: 1, b: [1, 2, 3], c: 'x', d: { e: true }, f: 1.5 };"),
            ("csharp", "return new Dictionary<string, object?> { [\"a\"] = 1, [\"b\"] = new List<object?> { 1, 2 }, [\"c\"] = \"x\" };"),
            ("csharp", "return new List<string> { \"a\", \"b\" };"),
        };
        foreach (var (language, code) in scripts)
        {
            var result = await new ScriptModule().ExecuteAsync(
                new ModuleExecutionContext
                {
                    Inputs = new Dictionary<string, object?>(),
                    Properties = new Dictionary<string, object?> { ["language"] = language, ["code"] = code },
                    Variables = new Dictionary<string, object?>(),
                    Logger = NullLogger.Instance,
                    Services = provider,
                    ExecutionId = Guid.NewGuid(),
                    NodeId = "script",
                },
                CancellationToken.None);

            result.Success.Should().BeTrue($"{language}: {result.ErrorMessage}");
            RoundTripOutputs($"script-{language}", result.Outputs);
        }
    }

    [Fact]
    public async Task FanInOutputs_RoundTripInEveryMode()
    {
        var branches = new List<Dictionary<string, object?>>
        {
            new() { ["rows"] = new List<object?> { new Dictionary<string, object?> { ["id"] = 1L } }, ["n"] = 1 },
            new() { ["rows"] = new List<object?>(), ["n"] = 2 },
        };
        var meta = new List<Dictionary<string, object?>>
        {
            new() { ["sourceNodeId"] = "a", ["sourcePortName"] = "rows" },
            new() { ["sourceNodeId"] = "b", ["sourcePortName"] = "rows" },
        };

        foreach (var mode in new[] { "Concat", "Merge", "Named", "First", "Last" })
        {
            foreach (var metaMode in new[] { "separate", "embedded", "hidden" })
            {
                var result = await new FanInModule().ExecuteAsync(
                    new ModuleExecutionContext
                    {
                        Inputs = new Dictionary<string, object?> { ["__incomingBranches__"] = branches, ["__incomingBranchMeta__"] = meta },
                        Properties = new Dictionary<string, object?> { ["mode"] = mode, ["meta"] = metaMode },
                        Variables = new Dictionary<string, object?>(),
                        Logger = NullLogger.Instance,
                        Services = new ServiceCollection().BuildServiceProvider(),
                        ExecutionId = Guid.NewGuid(),
                        NodeId = "fanin",
                    },
                    CancellationToken.None);

                result.Success.Should().BeTrue();
                RoundTripOutputs($"fanin-{mode}-{metaMode}", result.Outputs);
            }
        }
    }

    [Fact]
    public async Task PartitionAndMergedOutputs_RoundTrip()
    {
        var result = await new PartitionModule().ExecuteAsync(
            new ModuleExecutionContext
            {
                Inputs = new Dictionary<string, object?> { ["items"] = new List<object?> { "a", "b", "a", "c" } },
                Properties = new Dictionary<string, object?> { ["rules"] = "[{\"match\":\"a\",\"port\":\"left\"},{\"match\":\"b\",\"port\":\"right\"}]", ["defaultPort"] = "other" },
                Variables = new Dictionary<string, object?>(),
                Logger = NullLogger.Instance,
                Services = new ServiceCollection().BuildServiceProvider(),
                ExecutionId = Guid.NewGuid(),
                NodeId = "partition",
            },
            CancellationToken.None);
        result.Success.Should().BeTrue(result.ErrorMessage);
        result.Outputs["counts"].Should().BeOfType<Dictionary<string, int>>();

        RoundTripOutputs("partition", result.Outputs);

        // The engine's merged output mode wraps the outputs in one dictionary.
        RoundTripOutputs("merged", OutputShaping.Merge(result.Outputs));
    }

    [Fact]
    public async Task HttpOutputs_RoundTrip()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/items").UsingGet()).RespondWith(
            Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithHeader("X-Trace", "t-1")
                .WithBody("""{"items":[{"id":1,"name":"a","price":1.5,"tags":["x"]},{"id":2,"name":null}],"ok":true}"""));
        server.Given(Request.Create().WithPath("/bin").UsingGet()).RespondWith(
            Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/octet-stream").WithBody(new byte[] { 1, 2, 3 }));
        var sc = new ServiceCollection();
        sc.AddHttpModules();
        sc.AddSingleton<Workflow.Core.Http.IOutboundHttpPolicyProvider>(Workflow.Core.Http.StaticOutboundHttpPolicyProvider.Unrestricted);
        using var services = sc.BuildServiceProvider();

        foreach (var (path, extra) in new[] { ("/items", true), ("/bin", false) })
        {
            var props = new Dictionary<string, object?> { ["url"] = $"{server.Url}{path}", ["method"] = "GET" };
            if (extra)
            {
                props["responseExtract"] = new Dictionary<string, string> { ["ids"] = "$.items[*].id", ["first"] = "$.items[0]", ["ok"] = "$.ok" };
                props["headerExtract"] = new Dictionary<string, string> { ["trace"] = "X-Trace" };
            }

            var result = await new HttpRequestModule().ExecuteAsync(
                new ModuleExecutionContext
                {
                    Inputs = new Dictionary<string, object?>(),
                    Properties = props,
                    Variables = new Dictionary<string, object?>(),
                    Logger = NullLogger.Instance,
                    Services = services,
                    ExecutionId = Guid.NewGuid(),
                    NodeId = "http",
                },
                CancellationToken.None);

            result.Success.Should().BeTrue(result.ErrorMessage);
            var restored = RoundTripOutputs($"http{path}", result.Outputs);
            restored["headers"].Should().BeOfType<Dictionary<string, string>>();
            if (extra)
            {
                restored["body"].Should().BeOfType<Dictionary<string, object?>>();
                restored["ids"].Should().BeOfType<List<object?>>();
            }
            else
            {
                restored["body"].Should().BeOfType<byte[]>();
            }
        }
    }

    [Fact]
    public void EngineBuiltOutputShapes_RoundTrip()
    {
        // Shapes the engine builds itself: LoopExecutorActor, ParallelExecutionCoordinator,
        // TryCatchExecutorActor, TransactionExecutorActor and the streaming region's item errors.
        var error = WorkflowError.FromException(new WorkflowUserException("Validation", "bad input", new Dictionary<string, object?> { ["field"] = "email" }), "n7");
        var outputs = new Dictionary<string, object?>
        {
            ["results"] = new List<object?> { new Dictionary<string, object?> { ["value"] = 1 }, null },
            ["count"] = 2,
            ["errors"] = new List<string> { "boom" },
            ["success"] = false,
            ["error"] = error,
            ["thrown"] = WorkflowError.FromException(ThrowAndCatch(), "n8"),
            ["durationMs"] = 12L,
            ["committed"] = false,
            ["errorCount"] = 1L,
            ["streamErrors"] = new List<IReadOnlyDictionary<string, object?>>
            {
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["schemaVersion"] = 1,
                    ["error"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["message"] = "m", ["errorType"] = "IOException", ["nodeId"] = "s" },
                    ["item"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["index"] = 3L },
                    ["offset"] = null,
                },
            },
        };

        var restored = RoundTripOutputs("engine", outputs);

        ((WorkflowError)restored["thrown"]!).StackTrace.Should().NotBeNullOrEmpty();
        ((WorkflowError)restored["error"]!).Data.Should().BeOfType<Dictionary<string, object?>>();
    }

    [Fact]
    public void LinqMaterializedRows_RoundTrip()
    {
        var pocos = new[]
        {
            new LinqRow { Id = 1, Name = "a", Day = new DateOnly(2026, 1, 2), Amount = 2.5m, Tags = new[] { "x", "y" } },
            new LinqRow { Id = 2, Name = null, Day = new DateOnly(2026, 1, 3), Amount = 0m, Tags = System.Array.Empty<string>() },
        };

        foreach (var materialized in new[] { LinqResultMaterializer.Materialize(pocos), LinqResultMaterializer.Materialize(pocos[0]), LinqResultMaterializer.Materialize(new[] { 1, 2 }) })
        {
            RoundTripOutputs(
                "linq",
                new Dictionary<string, object?> { ["rows"] = materialized.Rows, ["result"] = materialized.Result, ["rowCount"] = materialized.RowCount ?? 0 });
        }
    }

    #endregion

    #region Refusals

    [Theory]
    [MemberData(nameof(RefusedValues))]
    public void RefusedValue_NamesTheNodeTheOutputAndTheType(string name, object value)
    {
        _ = name;
        var checkpoint = Checkpoint(outputs: new Dictionary<string, IReadOnlyDictionary<string, object?>>
        {
            ["ok"] = new Dictionary<string, object?> { ["v"] = 1 },
            ["db1"] = new Dictionary<string, object?> { ["rows"] = new List<object?> { 1, value } },
        });

        var act = () => ExecutionCheckpointSerializer.Serialize(checkpoint);

        act.Should().Throw<WireSerializationException>()
            .Which.Message.Should().Contain("node 'db1' output 'rows'[1]").And.Contain(value.GetType().FullName!);
    }

    [Fact]
    public void RefusedVariableAndInput_NameThemAndTheType()
    {
        var input = Checkpoint(inputs: new Dictionary<string, object?> { ["f"] = new MemoryStream() });
        var variable = Checkpoint(variables: new Dictionary<string, object?> { ["v"] = new Dictionary<string, object?> { ["e"] = new InvalidOperationException("x") } });

        var inputAct = () => ExecutionCheckpointSerializer.Serialize(input);
        var variableAct = () => ExecutionCheckpointSerializer.Serialize(variable);

        inputAct.Should().Throw<WireSerializationException>().Which.Message.Should().Contain("input 'f'").And.Contain("System.IO.MemoryStream");
        variableAct.Should().Throw<WireSerializationException>().Which.Message.Should().Contain("variable 'v'['e']").And.Contain("System.InvalidOperationException");
    }

    [Fact]
    public void ModuleRecordsTheEngineCantSee_AreRefusedNamingTheType()
    {
        // DatabaseTransactionModule puts these in its 'results' output: they live in
        // Workflow.Modules.Database, which the engine doesn't reference.
        var checkpoint = Checkpoint(outputs: new Dictionary<string, IReadOnlyDictionary<string, object?>>
        {
            ["tx"] = new Dictionary<string, object?> { ["results"] = new List<DbOperationResult> { new(1, null, false, 0) } },
        });

        var act = () => ExecutionCheckpointSerializer.Serialize(checkpoint);

        act.Should().Throw<WireSerializationException>().Which.Message.Should().Contain("node 'tx' output 'results'").And.Contain("DbOperationResult");
    }

    [Fact]
    public void VersionOtherThanCurrent_IsRefusedOnWrite()
    {
        var act = () => ExecutionCheckpointSerializer.Serialize(Checkpoint() with { Version = 1 });

        act.Should().Throw<ArgumentException>();
    }

    #endregion

    #region Bad bytes

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public void OtherVersion_IsRefusedBeforeAnythingElseIsRead(int version)
    {
        var bytes = new byte[40];
        BinaryPrimitives.WriteInt32BigEndian(bytes, version);

        var act = () => ExecutionCheckpointSerializer.Deserialize(bytes);

        var ex = act.Should().Throw<ExecutionCheckpointFormatException>().Which;
        ex.FoundVersion.Should().Be(version);
        ex.IsOtherVersion.Should().BeTrue();
        ex.Message.Should().Contain($"version {version}");
        ex.Message.Should().Contain("reads versions 1 to 2");
    }

    [Fact]
    public void EveryTruncation_IsRefused()
    {
        EveryTruncationIsRefused(FullCheckpoint());
        EveryTruncationIsRefused(FullCheckpoint() with { Waits = Waits });
    }

    private static void EveryTruncationIsRefused(ExecutionCheckpoint checkpoint)
    {
        var bytes = ExecutionCheckpointSerializer.Serialize(checkpoint);

        for (var length = 0; length < bytes.Length; length++)
        {
            var truncated = bytes[..length];
            var act = () => ExecutionCheckpointSerializer.Deserialize(truncated);
            act.Should().Throw<ExecutionCheckpointFormatException>($"length {length} of {bytes.Length}");
        }
    }

    [Fact]
    public void CorruptBodies_AreRefused()
    {
        var version = ExecutionCheckpointSerializer.Serialize(Checkpoint())[..4];
        var garbage = version.Concat(new byte[] { 0xC7, 0x05, 0x64, 1, 2, 3, 4, 5 }).ToArray();
        var wrongShape = version.Concat(MessagePackSerializer.Serialize("not a checkpoint", MsgPack2Setup.WorkflowOptions)).ToArray();
        var random = new byte[200];
        new Random(7).NextBytes(random);

        foreach (var bytes in new[] { garbage, wrongShape, version, version.Concat(random).ToArray() })
        {
            var act = () => ExecutionCheckpointSerializer.Deserialize(bytes);
            var ex = act.Should().Throw<ExecutionCheckpointFormatException>().Which;
            ex.FoundVersion.Should().Be(1);
            ex.IsOtherVersion.Should().BeFalse();
        }
    }

    [Fact]
    public void WellFormedBodyWithAHostileValueOrDefinition_IsRefused()
    {
        var wire = ToWire(Checkpoint(variables: new Dictionary<string, object?> { ["v"] = 1 }));
        var unknownTag = wire with { VariableValues = new[] { new WireValue(typeof(object).AssemblyQualifiedName!, "x") } };
        var mismatched = wire with { VariableKeys = new[] { "a", "b" } };
        var badDefinition = wire with { Definition = "{ not json"u8.ToArray() };
        var duplicate = wire with { OutputNodes = new[] { "n", "n" }, OutputKeys = new[] { System.Array.Empty<string>(), System.Array.Empty<string>() }, OutputValues = new[] { System.Array.Empty<WireValue>(), System.Array.Empty<WireValue>() } };
        var badTime = wire with { StartedAt = "yesterday" };
        var elementMismatch = wire with { VariableValues = new[] { new WireValue("tlist", "i32", Items: new[] { new WireValue("str", "x") }) } };

        // Dictionary<string, string> is an IReadOnlyDictionary<string, object?> by covariance but is not the plain dictionary a rodict slot holds.
        var slotMismatch = wire with { VariableValues = new[] { new WireValue("tlist", "rodict", Items: new[] { new WireValue("sdict", Keys: new[] { "a" }, Items: new[] { new WireValue("str", "b") }) }) } };

        foreach (var bad in new[] { unknownTag, mismatched, badDefinition, duplicate, badTime, elementMismatch, slotMismatch })
        {
            var act = () => ExecutionCheckpointSerializer.Deserialize(WithBody(bad));
            act.Should().Throw<ExecutionCheckpointFormatException>();
        }
    }

    #endregion

    [Fact]
    public void WorkflowMessages_StillRoundTripThroughTheMessageSerializer()
    {
        using var system = ActorSystem.Create("checkpoint-tests", MsgPack2Setup.CreateSerializationConfig());
        var inputs = HashMap(("rows", (object?)new List<IReadOnlyDictionary<string, object?>> { new Dictionary<string, object?> { ["a"] = 1L } }), ("when", (object?)new DateOnly(2026, 1, 2)));
        var message = new CreateWorkflowInstance(Guid.NewGuid(), SimpleDefinition(), inputs, new ExecutionStartOptions("c", VariableWriteMode.Dual));
        var serializer = system.Serialization.FindSerializerFor(message);

        var result = (CreateWorkflowInstance)serializer.FromBinary(serializer.ToBinary(message), typeof(CreateWorkflowInstance));

        result.Inputs["rows"].Should().BeOfType<List<IReadOnlyDictionary<string, object?>>>();
        result.Inputs["when"].Should().Be(new DateOnly(2026, 1, 2));
        result.StartOptions.Should().Be(message.StartOptions);
    }

    [Fact]
    public void Checkpoint_KeepsTheWorkflowRevision_SoAResumedRunStillNamesIt()
    {
        var original = GoldenCheckpoint();

        RoundTrip(original with { Definition = original.Definition with { Revision = 5 } }).Definition.Revision.Should().Be(5);
    }

    [Fact]
    public void GoldenPayload_StillDeserializesAndReserializesToTheSameBytes()
    {
        var bytes = Convert.FromBase64String(GoldenBase64);

        var restored = ExecutionCheckpointSerializer.Deserialize(bytes);

        AssertSameCheckpoint(GoldenCheckpoint(), restored);
        ExecutionCheckpointSerializer.Serialize(restored).Should().Equal(bytes, "a changed layout must bump ExecutionCheckpoint.CurrentVersion");
        BinaryPrimitives.ReadInt32BigEndian(bytes).Should().Be(1);
    }

    // The same checkpoint written before ResumesWithoutProgress existed (nothing was released with that layout).
    private const string GoldenBeforeResumeCount =
        "AAAAAZPHCmLSAAAD7dIAAAKQxQLh8wPeABWrRXhlY3V0aW9uSWTZJDIBABAtCAALBQAEAQDwAqhTZXF1ZW5jZQOqRGVmaW5pPQCz" +
        "xQHIeyJpZCI6IjMBABAtCAALBQAEAQDwCyIsIm5hbWUiOiJHb2xkZW4iLCJkZXNjcmlwTADyCCI6InBpbm5lZCBmb3JtYXQiLCJ2" +
        "ZXJzGgAwMS4yPgBzb2RlcyI6W3QAsGEiLCJtb2R1bGVJgwCwYnVpbHRpbi5sb2csAAJqAMBBIiwicHJvcGVydGk8AIB7Im1lc3Nh" +
        "Z4YA4GhpIn19XSwiY29ubmVjhAACXQCSc291cmNlTm9kWAAAZwACEwBSUG9ydE5YACBvdaEAZXRhcmdldCoAFWITAAcqABBp6ACw" +
        "cHJpb3JpdHkiOjByAHJ2YXJpYWJskQBEdiI6exkBEHZCAIF5cGUiOjEsImUBYmFsVmFsdREA8SdzZWVkIjowLCJpc1NlY3JldCI6" +
        "ZmFsc2V9fSwiY3JlYXRlZEF0IjoiMjAyNi0wMS0wMVQwMDoDABErBgD0BCIsInJlc3VtZU9uRmFpbG92ZXJDAPEEqUlucHV0S2V5" +
        "c5KhaaRsaXN0qxIAAX4A8AtzkoWjVGFno2kzMqRUZXh0oTGlQnl0ZXPApDEAgcClSXRlbXPAJAAgpXQ8AAEmAE+jc3RyKAAAEZEo" +
        "AAAdAAEmAC+heCQAAIHArFN0YXJ0TxoC0XOCqENhbGxlcklkpmc6AiOxVkEBsVdyaXRlTW9kZQCpMQAAAQEl2SEAAcIyVDAzOjA0" +
        "OjA1LjABAHQrMDE6MDCsQAAAvwBkkqF2oWSuEgAK8AAiNjSkAB8ypAABAcgAUaRkYXRlJQAWqncADy4AAbCuQ29tcGxldGVkTscC" +
        "QJGhYauEAQMPAHOQrFNraXBwDgCRkaFjq091dHB1XAIALAASqg8AALAA8AeRlKRyb3dzpmNvdW50c6VlcnJvcqVijwESrCUAAsMA" +
        "cJGUhaNUYWfFAU7wHaV0bGlzdKRUZXh0pnJvZGljdKVCeXRlc8CkS2V5c8ClSXRlbXORhaNUYWekHgABKgAYwCQAkpKiaWSkbmFt" +
        "ZSwAEZIsAEGjaTY0KwAooTEsAANQABLAJAAyc3RyJAAfbiQABiWldHUASKNpMzIoADKRoWFyAAKeAAAfAAJOAA9yAAdSpXdmZXJ0" +
        "AAnDAAOXABuWlwAYRW8AAyQADLsAH20kABAfYSQABlGkbnVsbLYAD5AAAQNsADFkdG8jAPII2SEyMDI2LTAxLTAyVDAzOjA0OjA1" +
        "LjABAG8rMDA6MDBpACogpWL5AQFrAAOOAEjEAgECCALwBMCtSW5hY3RpdmVFZGdlc5EBrkEOAPMDYXRlZE5vZGVzkaFiqlJldHJ5" +
        "DgAhYasOANdDb3VudHORAaxTdGFyLADwBbJOb3RSZXN1bWFibGVSZWFzb27A";

    [Fact]
    public void APayloadWrittenBeforeTheResumeCountExisted_ReadsAsZero()
    {
        var restored = ExecutionCheckpointSerializer.Deserialize(Convert.FromBase64String(GoldenBeforeResumeCount));

        restored.ResumesWithoutProgress.Should().Be(0);
        restored.ExecutionId.Should().Be(GoldenCheckpoint().ExecutionId);
        restored.Sequence.Should().Be(GoldenCheckpoint().Sequence);
    }

    // Format version 2: the same checkpoint with two waits. Never regenerate it either.
    private const string GoldenWithWaits =
        "AAAAApPHCmLSAAAD+dIAAAL3xQLt8w+DqkNoZWNrcG9pbnTeABarRXhlY3V0aW9uSWTZJDIBABAtCAALBQAEAQDwAqhTZXF1ZW5jZQOq" +
        "RGVmaW5pPQCzxQHIeyJpZCI6IjMBABAtCAALBQAEAQDwCyIsIm5hbWUiOiJHb2xkZW4iLCJkZXNjcmlwTADyCCI6InBpbm5lZCBmb3Jt" +
        "YXQiLCJ2ZXJzGgAwMS4yPgBzb2RlcyI6W3QAsGEiLCJtb2R1bGVJgwCwYnVpbHRpbi5sb2csAAJqAMBBIiwicHJvcGVydGk8AIB7Im1l" +
        "c3NhZ4YA4GhpIn19XSwiY29ubmVjhAACXQCSc291cmNlTm9kWAAAZwACEwBSUG9ydE5YACBvdaEAZXRhcmdldCoAFWITAAcqABBp6ACw" +
        "cHJpb3JpdHkiOjByAHJ2YXJpYWJskQBEdiI6exkBEHZCAIF5cGUiOjEsImUBYmFsVmFsdREA8SdzZWVkIjowLCJpc1NlY3JldCI6ZmFs" +
        "c2V9fSwiY3JlYXRlZEF0IjoiMjAyNi0wMS0wMVQwMDoDABErBgD0BCIsInJlc3VtZU9uRmFpbG92ZXJDAPEEqUlucHV0S2V5c5KhaaRs" +
        "aXN0qxIAAX4A8AtzkoWjVGFno2kzMqRUZXh0oTGlQnl0ZXPApDEAgcClSXRlbXPAJAAgpXQ8AAEmAE+jc3RyKAAAEZEoAAAdAAEmAC+h" +
        "eCQAAIHArFN0YXJ0TxoC0XOCqENhbGxlcklkpmc6AiOxVkEBsVdyaXRlTW9kZQCpMQAAAQEl2SEAAcIyVDAzOjA0OjA1LjABAHQrMDE6" +
        "MDCsQAAAvwBkkqF2oWSuEgAK8AAiNjSkAB8ypAABAcgAUaRkYXRlJQAWqncADy4AAbCuQ29tcGxldGVkTscCQJGhYauEAQMPAHOQrFNr" +
        "aXBwDgCRkaFjq091dHB1XAIALAASqg8AALAA8AeRlKRyb3dzpmNvdW50c6VlcnJvcqVijwESrCUAAsMAcJGUhaNUYWfFAazwHaV0bGlz" +
        "dKRUZXh0pnJvZGljdKVCeXRlc8CkS2V5c8ClSXRlbXORhaNUYWekHgABKgAYwCQAkpKiaWSkbmFtZSwAEZIsAEGjaTY0KwAooTEsAANQ" +
        "ABLAJAAyc3RyJAAfbiQABiWldHUASKNpMzIoADKRoWFyAAKeAAAfAAJOAA9yAAdSpXdmZXJ0AAnDAAOXABuWlwAYRW8AAyQADLsAH20k" +
        "ABAfYSQABlGkbnVsbLYAD5AAAQNsADFkdG8jAPII2SEyMDI2LTAxLTAyVDAzOjA0OjA1LjABAG8rMDA6MDBpACogpWL5AQFrAAOOAEjE" +
        "AgECCALwBMCtSW5hY3RpdmVFZGdlc5EBrkEOAPMDYXRlZE5vZGVzkaFiqlJldHJ5DgAhYasOANdDb3VudHORAaxTdGFyLADxBrJOb3RS" +
        "ZXN1bWFibGVSZWFzb27AthEA8Qhlc1dpdGhvdXRQcm9ncmVzcwKpV2FpdFcA8ASSqGFwcHJvdmFsp2ZvcmV2ZXKtHACkRGVhZGxpbmVz" +
        "kigBUTItMDNUJQHwAzowNi4wMDcwMDAwKzAxOjAwwA==";

    [Fact]
    public void GoldenPayloadWithWaits_StillDeserializesAndReserializesToTheSameBytes()
    {
        var bytes = Convert.FromBase64String(GoldenWithWaits);

        var restored = ExecutionCheckpointSerializer.Deserialize(bytes);

        AssertSameCheckpoint(GoldenCheckpoint() with { Waits = Waits }, restored);
        ExecutionCheckpointSerializer.Serialize(restored).Should().Equal(bytes, "a changed layout must bump ExecutionCheckpoint.CurrentVersion");
        BinaryPrimitives.ReadInt32BigEndian(bytes).Should().Be(2);
    }

    [Fact]
    public void ACheckpointWithWaits_RoundTripsEveryField_AndWaitsThatDoNotMatchAreRefused()
    {
        var original = FullCheckpoint() with { Waits = Waits };
        var bytes = ExecutionCheckpointSerializer.Serialize(original);

        AssertSameCheckpoint(original, ExecutionCheckpointSerializer.Deserialize(bytes));

        var wire = MessagePackSerializer.Deserialize<ExecutionCheckpointWire2>(bytes[4..], MsgPack2Setup.WorkflowOptions);
        foreach (var bad in new[]
        {
            wire with { WaitNodes = new[] { "only one" } },
            wire with { WaitNodes = new[] { "same", "same" } },
            wire with { WaitDeadlines = new[] { "tomorrow", null } },
        })
        {
            var body = MessagePackSerializer.Serialize(bad, MsgPack2Setup.WorkflowOptions);
            var act = () => ExecutionCheckpointSerializer.Deserialize(bytes[..4].Concat(body).ToArray());
            act.Should().Throw<ExecutionCheckpointFormatException>().Which.IsOtherVersion.Should().BeFalse();
        }
    }

    [Fact(Skip = "Run by hand to print a new golden payload after a deliberate format change.")]
    public void GoldenPayload_Regenerate() =>
        throw new InvalidOperationException(Convert.ToBase64String(ExecutionCheckpointSerializer.Serialize(GoldenCheckpoint() with { Waits = Waits })));

    #region Helpers

    private static readonly Dictionary<string, DateTimeOffset?> Waits = new()
    {
        ["approval"] = new DateTimeOffset(2026, 2, 3, 4, 5, 6, 7, TimeSpan.FromHours(1)),
        ["forever"] = null,
    };

    private static ExecutionCheckpoint RoundTrip(ExecutionCheckpoint checkpoint) =>
        ExecutionCheckpointSerializer.Deserialize(ExecutionCheckpointSerializer.Serialize(checkpoint));

    private static IReadOnlyDictionary<string, object?> RoundTripOutputs(string node, IReadOnlyDictionary<string, object?> outputs)
    {
        var original = new Dictionary<string, object?>(outputs);
        var result = RoundTrip(Checkpoint(outputs: new Dictionary<string, IReadOnlyDictionary<string, object?>> { [node] = original }));
        var restored = result.NodeOutputs[node];
        restored.Keys.Should().Equal(original.Keys);
        foreach (var (key, value) in original)
        {
            WorkflowMessagePackSerializerTests.AssertSame(value, restored[key], $"{node}.{key}");
        }

        return restored;
    }

    private static Exception ThrowAndCatch()
    {
        try
        {
            throw new IOException("disk gone");
        }
        catch (IOException ex)
        {
            return ex;
        }
    }

    private static byte[] WithBody(ExecutionCheckpointWire wire)
    {
        var body = MessagePackSerializer.Serialize(wire, MsgPack2Setup.WorkflowOptions);
        var bytes = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(bytes, 1);
        body.CopyTo(bytes, 4);
        return bytes;
    }

    private static ExecutionCheckpointWire ToWire(ExecutionCheckpoint checkpoint) =>
        MessagePackSerializer.Deserialize<ExecutionCheckpointWire>(ExecutionCheckpointSerializer.Serialize(checkpoint)[4..], MsgPack2Setup.WorkflowOptions);

    private static WorkflowDefinition SimpleDefinition() => new(
        Guid.Parse("11111111-1111-1111-1111-111111111111"), "Simple", null, new Version(1, 0), default, default, HashMap<string, VariableDefinition>());

    private static ExecutionCheckpoint Checkpoint(
        Dictionary<string, object?>? inputs = null,
        Dictionary<string, object?>? variables = null,
        Dictionary<string, IReadOnlyDictionary<string, object?>>? outputs = null) => new()
    {
        ExecutionId = Guid.NewGuid(),
        Sequence = 1,
        Definition = SimpleDefinition(),
        Inputs = inputs ?? new Dictionary<string, object?>(),
        StartedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
        Variables = variables ?? new Dictionary<string, object?>(),
        CompletedNodes = System.Array.Empty<string>(),
        FailedNodes = System.Array.Empty<string>(),
        SkippedNodes = System.Array.Empty<string>(),
        NodeOutputs = outputs ?? new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
        InactiveEdges = System.Array.Empty<int>(),
        ActivatedNodes = System.Array.Empty<string>(),
        RetryAttempts = new Dictionary<string, int>(),
        StartedNodes = System.Array.Empty<string>(),
    };

    private static ExecutionCheckpoint FullCheckpoint() => new()
    {
        ExecutionId = Guid.NewGuid(),
        Sequence = 42,
        Definition = WorkflowMessagePackSerializerTests.RichDefinition() with { ResumeOnFailover = true },
        Inputs = new Dictionary<string, object?>
        {
            ["id"] = 7,
            ["__webhook__"] = new Dictionary<string, object?>
            {
                ["body"] = new Dictionary<string, object?> { ["n"] = 5L },
                ["headers"] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["X-A"] = "1" },
                ["receivedAt"] = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.FromHours(2)),
            },
        },
        StartOptions = new ExecutionStartOptions("caller", VariableWriteMode.Dual),
        StartedAt = new DateTimeOffset(2026, 3, 4, 5, 6, 7, 8, TimeSpan.FromHours(-5)),
        Variables = new Dictionary<string, object?>
        {
            ["count"] = 3L,
            ["secret"] = "s3",
            ["rows"] = new List<IReadOnlyDictionary<string, object?>> { new Dictionary<string, object?> { ["a"] = 1L } },
            ["nothing"] = null,
        },
        CompletedNodes = new[] { "start", "loop" },
        FailedNodes = new[] { "child" },
        SkippedNodes = new[] { "onError" },
        NodeOutputs = new Dictionary<string, IReadOnlyDictionary<string, object?>>
        {
            ["start"] = new Dictionary<string, object?> { ["value"] = JsonDocument.Parse("{\"a\":[1,2]}").RootElement.Clone() },
            ["loop"] = new Dictionary<string, object?>
            {
                ["results"] = new List<object?> { new Dictionary<string, object?> { ["x"] = 1 } },
                ["count"] = 1,
                ["errors"] = new List<string>(),
                ["error"] = WorkflowError.FromException(new WorkflowUserException("E", "m", 5), "child"),
            },
            ["empty"] = new Dictionary<string, object?>(),
        },
        InactiveEdges = new[] { 2, 0 },
        ActivatedNodes = new[] { "loop", "child" },
        RetryAttempts = new Dictionary<string, int> { ["start"] = 2, ["loop"] = 0 },
        StartedNodes = new[] { "child" },
        NotResumableReason = "a loop is in flight",
    };

    private static ExecutionCheckpoint GoldenCheckpoint() => new()
    {
        ExecutionId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
        Sequence = 3,
        Definition = new WorkflowDefinition(
            Guid.Parse("33333333-3333-3333-3333-333333333333"),
            "Golden",
            "pinned format",
            new Version(1, 2),
            new[] { new NodeDefinition("a", "builtin.log", "A", HashMap(("message", JsonDocument.Parse("\"hi\"").RootElement.Clone()))) }.ToArr(),
            new[] { new ConnectionDefinition("a", "out", "b", "in") }.ToArr(),
            HashMap(("v", new VariableDefinition("v", PropertyType.Int, JsonDocument.Parse("1").RootElement.Clone()))),
            CreatedAt: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
        Inputs = new Dictionary<string, object?> { ["i"] = 1, ["list"] = new List<string> { "x" } },
        StartOptions = new ExecutionStartOptions("golden", VariableWriteMode.Execution),
        StartedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(1)),
        Variables = new Dictionary<string, object?> { ["v"] = 2L, ["d"] = new DateOnly(2026, 1, 2) },
        CompletedNodes = new[] { "a" },
        FailedNodes = System.Array.Empty<string>(),
        SkippedNodes = new[] { "c" },
        NodeOutputs = new Dictionary<string, IReadOnlyDictionary<string, object?>>
        {
            ["a"] = new Dictionary<string, object?>
            {
                ["rows"] = new List<IReadOnlyDictionary<string, object?>> { new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = 1L, ["name"] = "n" } },
                ["counts"] = new Dictionary<string, int>(StringComparer.Ordinal) { ["a"] = 1 },
                ["error"] = new WorkflowError("E", "m", "a", null, new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero)),
                ["bytes"] = new byte[] { 1, 2 },
            },
        },
        InactiveEdges = new[] { 1 },
        ActivatedNodes = new[] { "b" },
        RetryAttempts = new Dictionary<string, int> { ["a"] = 1 },
        StartedNodes = new[] { "b" },
        NotResumableReason = null,
        ResumesWithoutProgress = 2,
    };

    private static void AssertSameCheckpoint(ExecutionCheckpoint expected, ExecutionCheckpoint actual)
    {
        actual.Version.Should().Be(expected.Version);
        actual.ExecutionId.Should().Be(expected.ExecutionId);
        actual.Sequence.Should().Be(expected.Sequence);
        WorkflowMessagePackSerializerTests.CanonicalJson(actual.Definition).Should().Be(WorkflowMessagePackSerializerTests.CanonicalJson(expected.Definition));
        actual.Definition.ResumeOnFailover.Should().Be(expected.Definition.ResumeOnFailover);
        actual.StartOptions.Should().Be(expected.StartOptions);
        actual.StartedAt.Should().Be(expected.StartedAt);
        actual.StartedAt.Offset.Should().Be(expected.StartedAt.Offset);
        actual.CompletedNodes.Should().Equal(expected.CompletedNodes);
        actual.FailedNodes.Should().Equal(expected.FailedNodes);
        actual.SkippedNodes.Should().Equal(expected.SkippedNodes);
        actual.InactiveEdges.Should().Equal(expected.InactiveEdges);
        actual.ActivatedNodes.Should().Equal(expected.ActivatedNodes);
        actual.StartedNodes.Should().Equal(expected.StartedNodes);
        actual.Waits.Should().Equal(expected.Waits);
        actual.RetryAttempts.Should().Equal(expected.RetryAttempts);
        actual.NotResumableReason.Should().Be(expected.NotResumableReason);
        actual.ResumesWithoutProgress.Should().Be(expected.ResumesWithoutProgress);

        AssertSameValues(expected.Inputs, actual.Inputs, "input");
        AssertSameValues(expected.Variables, actual.Variables, "variable");
        actual.NodeOutputs.Keys.Should().Equal(expected.NodeOutputs.Keys);
        foreach (var (node, outputs) in expected.NodeOutputs)
        {
            AssertSameValues(outputs, actual.NodeOutputs[node], $"node {node}");
        }
    }

    private static void AssertSameValues(IReadOnlyDictionary<string, object?> expected, IReadOnlyDictionary<string, object?> actual, string what)
    {
        actual.Keys.Should().Equal(expected.Keys, what);
        foreach (var (key, value) in expected)
        {
            WorkflowMessagePackSerializerTests.AssertSame(value, actual[key], $"{what} {key}");
        }
    }

    private sealed class LinqRow
    {
        public int Id { get; set; }

        public string? Name { get; set; }

        public DateOnly Day { get; set; }

        public decimal Amount { get; set; }

        public string[] Tags { get; set; } = System.Array.Empty<string>();
    }

    private sealed class SqliteFixture : IDisposable
    {
        private readonly string path = Path.Combine(Path.GetTempPath(), $"dotflow-checkpoint-{Guid.NewGuid():N}.db");

        public SqliteFixture()
        {
            using var db = this.Factory().CreateAsync("sqlite", this.ConnectionString).AsTask().GetAwaiter().GetResult();
            db.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, score REAL, data BLOB, missing TEXT)");
            db.Execute("INSERT INTO t (id, name, score, data) VALUES (1, 'alice', 1.5, x'010203'), (2, 'bob', 2.5, x'04')");
        }

        private string ConnectionString => $"Data Source={this.path};Pooling=False";

        public void Dispose()
        {
            if (File.Exists(this.path))
            {
                File.Delete(this.path);
            }
        }

        public Task<ModuleResult> RunQueryAsync(string query) =>
            new DatabaseQueryModule().ExecuteAsync(
                this.Context(new Dictionary<string, object?> { ["connectionId"] = "TestDb", ["query"] = query }),
                CancellationToken.None);

        public ModuleExecutionContext Context(Dictionary<string, object?> properties) => new()
        {
            Inputs = new Dictionary<string, object?>(),
            Properties = properties,
            Variables = new Dictionary<string, object?>(),
            Logger = NullLogger.Instance,
            Services = new FactoryServices(this.Factory()),
            ExecutionId = Guid.NewGuid(),
            NodeId = "db",
        };

        private DefaultDbConnectionFactory Factory()
        {
            var options = new DatabaseConnectionsOptions();
            options.Connections["TestDb"] = new DbConnectionDescriptor("TestDb", "sqlite", this.ConnectionString);
            return new DefaultDbConnectionFactory(new InMemoryDbConnectionRegistry(Options.Create(options)), new DefaultDbProviderRegistry());
        }
    }

    private sealed class FactoryServices(IDbConnectionFactory factory) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(IDbConnectionFactory) ? factory : null;
    }

    #endregion
}
