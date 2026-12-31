// <copyright file="WireValues.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LanguageExt;
using MessagePack;
using Workflow.Core.Models;
using Workflow.Engine.Messages;
using Workflow.Engine.Serialization.JsonConverters;

namespace Workflow.Engine.Serialization;

/// <summary>
/// A workflow value (input, variable or node output) in wire form: a tag from a closed set plus its payload. The tag only
/// selects one of the fixed decoders in <see cref="WireValues"/>; it never names a CLR type.
/// </summary>
/// <param name="Tag">The value kind, see <see cref="WireValues"/>.</param>
/// <param name="Text">The invariant-culture text of a scalar, or the element kind of a typed collection.</param>
/// <param name="Bytes">The payload of a byte array.</param>
/// <param name="Keys">The keys of a dictionary, in order.</param>
/// <param name="Items">The children of a list, array or dictionary.</param>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record WireValue(
    string Tag,
    string? Text = null,
    byte[]? Bytes = null,
    string[]? Keys = null,
    WireValue[]? Items = null);

/// <summary>
/// <see cref="CreateWorkflowInstance"/> as it travels: the definition as the project's JSON and the
/// inputs as <see cref="WireValue"/> trees, so no <c>object</c> slot reaches MessagePack.
/// </summary>
/// <param name="WorkflowId">The workflow id.</param>
/// <param name="Definition">The definition as UTF-8 JSON.</param>
/// <param name="InputKeys">The input names.</param>
/// <param name="InputValues">The input values, parallel to <paramref name="InputKeys"/>.</param>
/// <param name="StartOptions">The start options, if any.</param>
/// <param name="Revision">The requested workflow revision, if any.</param>
/// <param name="ExecutionId">The id the run was accepted under, if any.</param>
[MessagePackObject(keyAsPropertyName: true)]
public sealed record CreateWorkflowInstanceWire(
    Guid WorkflowId,
    byte[] Definition,
    string[] InputKeys,
    WireValue[] InputValues,
    ExecutionStartOptions? StartOptions,
    int? Revision = null,
    Guid? ExecutionId = null);

/// <summary>Thrown at the sender when a message holds something that can't be sent to another node.</summary>
public sealed class WireSerializationException : InvalidOperationException
{
    /// <summary>Initializes a new instance of the <see cref="WireSerializationException"/> class.</summary>
    /// <param name="message">What can't be sent and where it is.</param>
    public WireSerializationException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="WireSerializationException"/> class.</summary>
    /// <param name="message">What can't be sent and where it is.</param>
    /// <param name="inner">The underlying failure.</param>
    public WireSerializationException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>
/// Converts workflow definitions and input values to and from their wire form.
/// </summary>
/// <remarks>
/// <para>
/// A value comes back with the exact CLR type and value it had at the sender. Supported values:
/// <c>null</c>, <c>string</c>, <c>bool</c>, <c>sbyte</c>, <c>byte</c>, <c>short</c>,
/// <c>ushort</c>, <c>int</c>, <c>uint</c>, <c>long</c>, <c>ulong</c>, <c>float</c>, <c>double</c>,
/// <c>decimal</c>, <c>char</c>, <c>Guid</c>, <c>DateTime</c> (kind kept), <c>DateTimeOffset</c>,
/// <c>TimeSpan</c>, <c>DateOnly</c>, <c>TimeOnly</c>, <c>Uri</c> (absolute or relative), <c>byte[]</c>,
/// <c>JsonElement</c>, <c>JsonObject</c>, <c>JsonArray</c> (not <c>JsonValue</c>: its concrete type is internal),
/// <see cref="WorkflowError"/> (including its <c>Data</c>), <c>object?[]</c>, <c>List&lt;object?&gt;</c>,
/// <c>Dictionary&lt;string, object?&gt;</c> and <c>Dictionary&lt;string, string&gt;</c> (the last two
/// with an ordinal or ordinal-ignore-case comparer), nested to at most <see cref="MaxDepth"/> levels.
/// </para>
/// <para>
/// Typed collections of plain data also round-trip with their exact generic type: <c>List&lt;T&gt;</c> and
/// <c>T[]</c> for <c>T</c> any scalar above except <c>byte[]</c> and the JSON/error types, or
/// <c>Dictionary&lt;string, object?&gt;</c> (what database rows and loop results are) or
/// <c>IReadOnlyDictionary&lt;string, object?&gt;</c> (a slot that holds a <c>Dictionary&lt;string, object?&gt;</c>;
/// any other implementation is refused); and <c>Dictionary&lt;string, T&gt;</c> for those <c>T</c> except
/// <c>string</c> (own tag). These cover what the execution endpoints (<c>JsonValueConverter</c> output),
/// the webhook launcher and the built-in modules put in inputs, variables and node outputs: HTTP bodies and
/// headers, database and CSV rows, loop and parallel results, FanIn/Partition/Aggregate results, script
/// results, and the error of a try/catch or transaction. Anything else throws a
/// <see cref="WireSerializationException"/> at the sender naming the input, variable or node output and its
/// type. That includes everything that holds live state or is not plain data: streams, <c>IAsyncEnumerable</c>,
/// connections, delegates, tasks, exceptions, enums, LanguageExt <c>HashMap</c>/<c>Arr</c>, other
/// collections (<c>HashSet</c>, immutable and read-only wrappers), nullable value types and user classes.
/// </para>
/// <para>
/// A value is copied, not shared: the wire form is a tree. A value that appears in two places comes back as
/// two equal but separate instances, and a value that refers to itself runs into the <see cref="MaxDepth"/> cap
/// and is refused with a "nested deeper than ... (or refers to itself)" error.
/// </para>
/// <para>
/// Decoding only ever builds the types above, chosen by a fixed switch on the tag. A payload can't
/// make it load or construct any other type.
/// </para>
/// <para>
/// The definition travels as the project's workflow JSON (<see cref="JsonSerializerOptionsExtensions"/>),
/// which keeps <c>JsonElement</c> property values intact.
/// </para>
/// </remarks>
public static class WireValues
{
    /// <summary>The deepest nesting of input values that can be sent.</summary>
    public const int MaxDepth = 100;

    private const int MaxJsonDepth = 256;

    private static readonly JsonSerializerOptions DefinitionJson = CreateDefinitionJson();

    private static readonly JsonDocumentOptions JsonInput = new() { MaxDepth = MaxJsonDepth };

    // The element types a typed collection may have, with the tag each element's wire form carries.
    private static readonly Dictionary<Type, string> ElementKinds = new()
    {
        [typeof(string)] = "str",
        [typeof(bool)] = "bool",
        [typeof(sbyte)] = "i8",
        [typeof(byte)] = "u8",
        [typeof(short)] = "i16",
        [typeof(ushort)] = "u16",
        [typeof(int)] = "i32",
        [typeof(uint)] = "u32",
        [typeof(long)] = "i64",
        [typeof(ulong)] = "u64",
        [typeof(float)] = "f32",
        [typeof(double)] = "f64",
        [typeof(decimal)] = "dec",
        [typeof(char)] = "char",
        [typeof(Guid)] = "guid",
        [typeof(DateTime)] = "dt",
        [typeof(DateTimeOffset)] = "dto",
        [typeof(TimeSpan)] = "ts",
        [typeof(DateOnly)] = "date",
        [typeof(TimeOnly)] = "time",
        [typeof(Dictionary<string, object?>)] = "dict",
        [typeof(IReadOnlyDictionary<string, object?>)] = "rodict",
    };

    /// <summary>Converts a create message to its wire form.</summary>
    /// <param name="message">The message.</param>
    /// <returns>The wire form.</returns>
    public static CreateWorkflowInstanceWire ToWire(CreateWorkflowInstance message)
    {
        var keys = new List<string>();
        var values = new List<WireValue>();
        foreach (var (key, value) in message.Inputs)
        {
            keys.Add(key);
            values.Add(Encode(value, $"input '{key}'", 0));
        }

        return new CreateWorkflowInstanceWire(
            message.WorkflowId,
            EncodeDefinitionPart(message.Definition),
            keys.ToArray(),
            values.ToArray(),
            message.StartOptions,
            message.Revision,
            message.ExecutionId);
    }

    /// <summary>Converts the wire form back to a create message.</summary>
    /// <param name="wire">The wire form.</param>
    /// <returns>The message.</returns>
    public static CreateWorkflowInstance FromWire(CreateWorkflowInstanceWire wire)
    {
        if (wire.InputKeys.Length != wire.InputValues.Length)
        {
            throw new InvalidDataException("Malformed create message: input keys and values differ in count.");
        }

        var inputs = HashMap<string, object?>.Empty;
        for (var i = 0; i < wire.InputKeys.Length; i++)
        {
            inputs = inputs.AddOrUpdate(wire.InputKeys[i], Decode(wire.InputValues[i], 0));
        }

        return new CreateWorkflowInstance(
            wire.WorkflowId,
            JsonSerializer.Deserialize<WorkflowDefinition>(wire.Definition, DefinitionJson)
                ?? throw new InvalidDataException("Malformed create message: no definition."),
            inputs,
            wire.StartOptions,
            wire.Revision,
            wire.ExecutionId);
    }

    /// <summary>Serializes a definition model type (definition, node, connection or variable) as JSON.</summary>
    /// <param name="model">The model.</param>
    /// <returns>UTF-8 JSON.</returns>
    public static byte[] ModelToJson(object model)
    {
        if (model is WorkflowDefinition definition)
        {
            return EncodeDefinitionPart(definition);
        }

        if (model is NodeDefinition node)
        {
            CheckNode(node, $"node '{node.Id}'");
        }
        else if (model is VariableDefinition variable)
        {
            CheckVariable(variable, $"variable '{variable.Name}'");
        }

        return Json(model, model.GetType(), model.GetType().Name);
    }

    /// <summary>Reads a definition model type from JSON.</summary>
    /// <param name="bytes">UTF-8 JSON.</param>
    /// <param name="type">The model type.</param>
    /// <returns>The model.</returns>
    public static object ModelFromJson(byte[] bytes, Type type) =>
        JsonSerializer.Deserialize(bytes, type, DefinitionJson)
            ?? throw new InvalidDataException($"Malformed {type.Name} payload.");

    /// <summary>Encodes one input value.</summary>
    /// <param name="value">The value.</param>
    /// <param name="path">Where the value sits, for error messages.</param>
    /// <param name="depth">The current nesting level.</param>
    /// <returns>The wire form.</returns>
    public static WireValue Encode(object? value, string path, int depth)
    {
        if (depth > MaxDepth)
        {
            throw new WireSerializationException(
                $"Workflow {path} is nested deeper than {MaxDepth} levels (or refers to itself) and can't be sent to another node.");
        }

        switch (value)
        {
            case null:
                return new WireValue("null");
            case string s:
                return new WireValue("str", s);
            case bool b:
                return new WireValue("bool", b ? "true" : "false");
            case sbyte v:
                return Scalar("i8", v);
            case byte v:
                return Scalar("u8", v);
            case short v:
                return Scalar("i16", v);
            case ushort v:
                return Scalar("u16", v);
            case int v:
                return Scalar("i32", v);
            case uint v:
                return Scalar("u32", v);
            case long v:
                return Scalar("i64", v);
            case ulong v:
                return Scalar("u64", v);
            case float v:
                return new WireValue("f32", v.ToString("R", CultureInfo.InvariantCulture));
            case double v:
                return new WireValue("f64", v.ToString("R", CultureInfo.InvariantCulture));
            case decimal v:
                return Scalar("dec", v);
            case char c:
                return new WireValue("char", c.ToString());
            case Guid g:
                return new WireValue("guid", g.ToString("D", CultureInfo.InvariantCulture));
            case DateTime dt:
                return new WireValue("dt", dt.ToString("O", CultureInfo.InvariantCulture));
            case DateTimeOffset dto:
                return new WireValue("dto", dto.ToString("O", CultureInfo.InvariantCulture));
            case TimeSpan ts:
                return new WireValue("ts", ts.ToString("c", CultureInfo.InvariantCulture));
            case DateOnly d:
                return new WireValue("date", d.ToString("O", CultureInfo.InvariantCulture));
            case TimeOnly t:
                return new WireValue("time", t.ToString("O", CultureInfo.InvariantCulture));
            case Uri uri:
                return new WireValue("uri", uri.IsAbsoluteUri ? uri.AbsoluteUri : uri.OriginalString);
            case byte[] bytes:
                return new WireValue("bytes", Bytes: bytes);
            case JsonObject or JsonArray:
                return new WireValue(value is JsonObject ? "jobj" : "jarr", NodeText((JsonNode)value, path));
            case WorkflowError error:
                return new WireValue(
                    "wferr",
                    Items: new[]
                    {
                        Encode(error.ErrorType, path, depth + 1),
                        Encode(error.Message, path, depth + 1),
                        Encode(error.NodeId, path, depth + 1),
                        Encode(error.Data, $"{path}.Data", depth + 1),
                        Encode(error.OccurredAt, path, depth + 1),
                        Encode(error.StackTrace, path, depth + 1),
                    });
            case JsonElement je:
                if (je.ValueKind == JsonValueKind.Undefined)
                {
                    throw new WireSerializationException(
                        $"Workflow {path} is an undefined System.Text.Json.JsonElement and can't be sent to another node.");
                }

                var raw = je.GetRawText();
                try
                {
                    // The receiver parses it with the same limit: refuse here rather than fail there.
                    using var check = JsonDocument.Parse(raw, JsonInput);
                }
                catch (JsonException ex)
                {
                    throw new WireSerializationException($"Workflow {path} is JSON that can't be sent to another node: {ex.Message}", ex);
                }

                return new WireValue("json", raw);
        }

        var type = value.GetType();
        if (type == typeof(List<object?>))
        {
            return new WireValue("list", Items: EncodeItems((List<object?>)value, path, depth));
        }

        if (type == typeof(object[]))
        {
            return new WireValue("array", Items: EncodeItems((object?[])value, path, depth));
        }

        if (type == typeof(Dictionary<string, object?>))
        {
            var d = (Dictionary<string, object?>)value;
            var ignoreCase = IgnoreCase(d.Comparer, path, type);
            var keys = d.Keys.ToArray();
            var items = keys.Select(k => Encode(d[k], $"{path}['{k}']", depth + 1)).ToArray();
            return new WireValue(ignoreCase ? "dict-ic" : "dict", Keys: keys, Items: items);
        }

        if (type == typeof(Dictionary<string, string>))
        {
            var d = (Dictionary<string, string>)value;
            var ignoreCase = IgnoreCase(d.Comparer, path, type);
            var keys = d.Keys.ToArray();
            var items = keys.Select(k => Encode(d[k], path, depth + 1)).ToArray();
            return new WireValue(ignoreCase ? "sdict-ic" : "sdict", Keys: keys, Items: items);
        }

        if (type.IsSZArray && ElementKinds.TryGetValue(type.GetElementType()!, out var arrayKind))
        {
            return new WireValue("tarr", arrayKind, Items: EncodeItems((IList)value, path, depth));
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) &&
            ElementKinds.TryGetValue(type.GetGenericArguments()[0], out var listKind))
        {
            return new WireValue("tlist", listKind, Items: EncodeItems((IList)value, path, depth));
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>) &&
            type.GetGenericArguments()[0] == typeof(string) &&
            ElementKinds.TryGetValue(type.GetGenericArguments()[1], out var valueKind) && valueKind != "str")
        {
            var d = (IDictionary)value;
            var ignoreCase = IgnoreCase(type.GetProperty("Comparer")!.GetValue(value)!, path, type);
            var keys = new List<string>(d.Count);
            var items = new List<WireValue>(d.Count);
            foreach (DictionaryEntry entry in d)
            {
                keys.Add((string)entry.Key);
                items.Add(Encode(entry.Value, $"{path}['{entry.Key}']", depth + 1));
            }

            return new WireValue(ignoreCase ? "tdict-ic" : "tdict", valueKind, Keys: keys.ToArray(), Items: items.ToArray());
        }

        throw new WireSerializationException(
            $"Workflow {path} has type {type.FullName}, which can't be sent to another node or stored in a checkpoint. " +
            "Supported: null, string, bool, the integer and floating-point types, decimal, char, Guid, DateTime, " +
            "DateTimeOffset, TimeSpan, DateOnly, TimeOnly, Uri, byte[], JsonElement, JsonObject, JsonArray, WorkflowError, " +
            "object[], List<object?>, Dictionary<string, object?>, Dictionary<string, string> (ordinal or ordinal-ignore-case " +
            "comparer) and arrays, lists and string-keyed dictionaries of those scalars or of Dictionary<string, object?>. " +
            "Streams, enumerators, connections, delegates, tasks, exceptions, enums and user classes hold live state or " +
            "are not plain data and are never supported.");
    }

    /// <summary>Decodes one input value.</summary>
    /// <param name="wire">The wire form.</param>
    /// <param name="depth">The current nesting level.</param>
    /// <returns>The value.</returns>
    public static object? Decode(WireValue wire, int depth)
    {
        if (depth > MaxDepth)
        {
            throw new InvalidDataException($"Malformed workflow value: nested deeper than {MaxDepth} levels.");
        }

        try
        {
            var text = wire.Text;
            var inv = CultureInfo.InvariantCulture;
            switch (wire.Tag)
            {
                case "null":
                    return null;
                case "str":
                    return Required(text);
                case "bool":
                    return Required(text) switch
                    {
                        "true" => true,
                        "false" => false,
                        _ => throw new FormatException("not a bool"),
                    };
                case "i8":
                    return sbyte.Parse(Required(text), inv);
                case "u8":
                    return byte.Parse(Required(text), inv);
                case "i16":
                    return short.Parse(Required(text), inv);
                case "u16":
                    return ushort.Parse(Required(text), inv);
                case "i32":
                    return int.Parse(Required(text), inv);
                case "u32":
                    return uint.Parse(Required(text), inv);
                case "i64":
                    return long.Parse(Required(text), inv);
                case "u64":
                    return ulong.Parse(Required(text), inv);
                case "f32":
                    return float.Parse(Required(text), inv);
                case "f64":
                    return double.Parse(Required(text), inv);
                case "dec":
                    return decimal.Parse(Required(text), inv);
                case "char":
                    return Required(text).Single();
                case "guid":
                    return Guid.ParseExact(Required(text), "D");
                case "dt":
                    return DateTime.ParseExact(Required(text), "O", inv, DateTimeStyles.RoundtripKind);
                case "dto":
                    return DateTimeOffset.ParseExact(Required(text), "O", inv, DateTimeStyles.RoundtripKind);
                case "ts":
                    return TimeSpan.ParseExact(Required(text), "c", inv);
                case "date":
                    return DateOnly.ParseExact(Required(text), "O", inv);
                case "time":
                    return TimeOnly.ParseExact(Required(text), "O", inv);
                case "uri":
                    return new Uri(Required(text), UriKind.RelativeOrAbsolute);
                case "bytes":
                    return wire.Bytes ?? throw new FormatException("no bytes");
                case "jobj":
                    return JsonNode.Parse(Required(text), default, JsonInput) as JsonObject ?? throw new FormatException("not a JSON object");
                case "jarr":
                    return JsonNode.Parse(Required(text), default, JsonInput) as JsonArray ?? throw new FormatException("not a JSON array");
                case "wferr":
                    return DecodeError(wire, depth);
                case "tlist":
                case "tarr":
                    return DecodeTyped(wire, depth);
                case "tdict":
                case "tdict-ic":
                    return DecodeTypedDictionary(wire, depth);
                case "json":
                    using (var doc = JsonDocument.Parse(Required(text), JsonInput))
                    {
                        return doc.RootElement.Clone();
                    }

                case "list":
                    return DecodeItems(wire, depth).ToList();
                case "array":
                    return DecodeItems(wire, depth);
                case "dict":
                case "dict-ic":
                    return DecodeDictionary(wire, depth, wire.Tag == "dict-ic" ? StringComparer.OrdinalIgnoreCase : null);
                case "sdict":
                case "sdict-ic":
                    var sd = new Dictionary<string, string>(wire.Tag == "sdict-ic" ? StringComparer.OrdinalIgnoreCase : null);
                    var (skeys, sitems) = KeysAndItems(wire);
                    for (var i = 0; i < skeys.Length; i++)
                    {
                        sd[skeys[i]] = sitems[i].Tag == "null" ? null! : Required(sitems[i].Text);
                    }

                    return sd;
                default:
                    var shown = wire.Tag.Length > 32 ? wire.Tag[..32] + "..." : wire.Tag;
                    throw new InvalidDataException($"Malformed workflow value: unknown tag '{shown}'.");
            }
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException or JsonException or InvalidOperationException or InvalidCastException)
        {
            throw new InvalidDataException($"Malformed workflow value of kind '{wire.Tag}': {ex.Message}", ex);
        }
    }

    private static JsonSerializerOptions CreateDefinitionJson()
    {
        var options = JsonSerializerOptionsExtensions.CreateWorkflowJsonOptions();
        options.MaxDepth = MaxJsonDepth;
        return options;
    }

    private static byte[] EncodeDefinitionPart(WorkflowDefinition definition)
    {
        foreach (var node in definition.Nodes)
        {
            CheckNode(node, $"definition node '{node.Id}'");
        }

        foreach (var (name, variable) in definition.Variables)
        {
            CheckVariable(variable, $"definition variable '{name}'");
        }

        return Json(definition, typeof(WorkflowDefinition), $"definition '{definition.Name}'");
    }

    private static void CheckNode(NodeDefinition node, string where)
    {
        foreach (var (name, value) in node.Properties)
        {
            if (value.ValueKind == JsonValueKind.Undefined)
            {
                throw new WireSerializationException(
                    $"Workflow {where} property '{name}' is an undefined System.Text.Json.JsonElement and can't be sent to another node.");
            }
        }
    }

    private static void CheckVariable(VariableDefinition variable, string where)
    {
        if (variable.InitialValue is { ValueKind: JsonValueKind.Undefined })
        {
            throw new WireSerializationException(
                $"Workflow {where} initial value is an undefined System.Text.Json.JsonElement and can't be sent to another node.");
        }
    }

    private static byte[] Json(object model, Type type, string what)
    {
        try
        {
            return JsonSerializer.SerializeToUtf8Bytes(model, type, DefinitionJson);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            throw new WireSerializationException($"Workflow {what} can't be sent to another node: {ex.Message}", ex);
        }
    }

    private static WireValue Scalar<T>(string tag, T value)
        where T : IFormattable =>
        new(tag, value.ToString(null, CultureInfo.InvariantCulture));

    private static WireValue[] EncodeItems(IList items, string path, int depth)
    {
        var result = new WireValue[items.Count];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = Encode(items[i], $"{path}[{i}]", depth + 1);
        }

        return result;
    }

    private static string NodeText(JsonNode node, string path)
    {
        try
        {
            var raw = node.ToJsonString();
            // The receiver parses it with the same limit: refuse here rather than fail there.
            using var check = JsonDocument.Parse(raw, JsonInput);
            return raw;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            throw new WireSerializationException($"Workflow {path} is JSON that can't be sent to another node: {ex.Message}", ex);
        }
    }

    private static WorkflowError DecodeError(WireValue wire, int depth)
    {
        var items = wire.Items;
        if (items is not { Length: 6 })
        {
            throw new FormatException("a workflow error has six parts");
        }

        return new WorkflowError(
            (string?)Decode(items[0], depth + 1) ?? throw new FormatException("a workflow error needs an error type"),
            (string?)Decode(items[1], depth + 1) ?? throw new FormatException("a workflow error needs a message"),
            (string?)Decode(items[2], depth + 1),
            Decode(items[3], depth + 1),
            (DateTimeOffset)Decode(items[4], depth + 1)!,
            (string?)Decode(items[5], depth + 1));
    }

    private static object DecodeTyped(WireValue wire, int depth)
    {
        var array = wire.Tag == "tarr";
        return Required(wire.Text) switch
        {
            "str" => Typed<string>(wire, depth, array),
            "bool" => Typed<bool>(wire, depth, array),
            "i8" => Typed<sbyte>(wire, depth, array),
            "u8" => Typed<byte>(wire, depth, array),
            "i16" => Typed<short>(wire, depth, array),
            "u16" => Typed<ushort>(wire, depth, array),
            "i32" => Typed<int>(wire, depth, array),
            "u32" => Typed<uint>(wire, depth, array),
            "i64" => Typed<long>(wire, depth, array),
            "u64" => Typed<ulong>(wire, depth, array),
            "f32" => Typed<float>(wire, depth, array),
            "f64" => Typed<double>(wire, depth, array),
            "dec" => Typed<decimal>(wire, depth, array),
            "char" => Typed<char>(wire, depth, array),
            "guid" => Typed<Guid>(wire, depth, array),
            "dt" => Typed<DateTime>(wire, depth, array),
            "dto" => Typed<DateTimeOffset>(wire, depth, array),
            "ts" => Typed<TimeSpan>(wire, depth, array),
            "date" => Typed<DateOnly>(wire, depth, array),
            "time" => Typed<TimeOnly>(wire, depth, array),
            "dict" => Typed<Dictionary<string, object?>>(wire, depth, array),
            "rodict" => Typed<IReadOnlyDictionary<string, object?>>(wire, depth, array),
            _ => throw new FormatException("unknown element kind"),
        };
    }

    private static object Typed<T>(WireValue wire, int depth, bool array)
    {
        var items = wire.Items ?? throw new FormatException("missing items");
        var result = new T[items.Length];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = Element<T>(Decode(items[i], depth + 1));
        }

        return array ? result : new List<T>(result);
    }

    private static T Element<T>(object? value) => value switch
    {
        null when !typeof(T).IsValueType => default!,
        T typed => typed,
        _ => throw new FormatException("an element doesn't match the collection's element kind"),
    };

    private static object DecodeTypedDictionary(WireValue wire, int depth)
    {
        var comparer = wire.Tag == "tdict-ic" ? StringComparer.OrdinalIgnoreCase : null;
        return Required(wire.Text) switch
        {
            "bool" => TypedDictionary<bool>(wire, depth, comparer),
            "i8" => TypedDictionary<sbyte>(wire, depth, comparer),
            "u8" => TypedDictionary<byte>(wire, depth, comparer),
            "i16" => TypedDictionary<short>(wire, depth, comparer),
            "u16" => TypedDictionary<ushort>(wire, depth, comparer),
            "i32" => TypedDictionary<int>(wire, depth, comparer),
            "u32" => TypedDictionary<uint>(wire, depth, comparer),
            "i64" => TypedDictionary<long>(wire, depth, comparer),
            "u64" => TypedDictionary<ulong>(wire, depth, comparer),
            "f32" => TypedDictionary<float>(wire, depth, comparer),
            "f64" => TypedDictionary<double>(wire, depth, comparer),
            "dec" => TypedDictionary<decimal>(wire, depth, comparer),
            "char" => TypedDictionary<char>(wire, depth, comparer),
            "guid" => TypedDictionary<Guid>(wire, depth, comparer),
            "dt" => TypedDictionary<DateTime>(wire, depth, comparer),
            "dto" => TypedDictionary<DateTimeOffset>(wire, depth, comparer),
            "ts" => TypedDictionary<TimeSpan>(wire, depth, comparer),
            "date" => TypedDictionary<DateOnly>(wire, depth, comparer),
            "time" => TypedDictionary<TimeOnly>(wire, depth, comparer),
            "dict" => TypedDictionary<Dictionary<string, object?>>(wire, depth, comparer),
            "rodict" => TypedDictionary<IReadOnlyDictionary<string, object?>>(wire, depth, comparer),
            _ => throw new FormatException("unknown value kind"),
        };
    }

    private static Dictionary<string, T> TypedDictionary<T>(WireValue wire, int depth, StringComparer? comparer)
    {
        var (keys, items) = KeysAndItems(wire);
        var result = new Dictionary<string, T>(keys.Length, comparer);
        for (var i = 0; i < keys.Length; i++)
        {
            result[keys[i]] = Element<T>(Decode(items[i], depth + 1));
        }

        return result;
    }

    private static bool IgnoreCase(object comparer, string path, Type type)
    {
        if (Equals(comparer, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Equals(comparer, StringComparer.Ordinal) || Equals(comparer, EqualityComparer<string>.Default))
        {
            return false;
        }

        throw new WireSerializationException(
            $"Workflow {path} is a {type.Name} with comparer {comparer.GetType().FullName}; only ordinal and ordinal-ignore-case " +
            "comparers can be sent to another node.");
    }

    private static string Required(string? text) => text ?? throw new FormatException("missing text");

    private static object?[] DecodeItems(WireValue wire, int depth)
    {
        var items = wire.Items ?? throw new FormatException("missing items");
        var result = new object?[items.Length];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = Decode(items[i], depth + 1);
        }

        return result;
    }

    private static Dictionary<string, object?> DecodeDictionary(WireValue wire, int depth, StringComparer? comparer)
    {
        var (keys, items) = KeysAndItems(wire);
        var result = new Dictionary<string, object?>(keys.Length, comparer);
        for (var i = 0; i < keys.Length; i++)
        {
            result[keys[i]] = Decode(items[i], depth + 1);
        }

        return result;
    }

    private static (string[] Keys, WireValue[] Items) KeysAndItems(WireValue wire)
    {
        var keys = wire.Keys ?? throw new FormatException("missing keys");
        var items = wire.Items ?? throw new FormatException("missing items");
        return keys.Length == items.Length ? (keys, items) : throw new FormatException("keys and items differ in count");
    }
}
