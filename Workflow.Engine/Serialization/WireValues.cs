// <copyright file="WireValues.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

using System.Globalization;
using System.Text.Json;
using LanguageExt;
using MessagePack;
using Workflow.Core.Models;
using Workflow.Engine.Messages;
using Workflow.Engine.Serialization.JsonConverters;

namespace Workflow.Engine.Serialization;

/// <summary>
/// A workflow input value in wire form: a tag from a closed set plus its payload. The tag only
/// selects one of the fixed decoders in <see cref="WireValues"/>; it never names a CLR type.
/// </summary>
/// <param name="Tag">The value kind, see <see cref="WireValues"/>.</param>
/// <param name="Text">The invariant-culture text of a scalar.</param>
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
[MessagePackObject(keyAsPropertyName: true)]
public sealed record CreateWorkflowInstanceWire(
    Guid WorkflowId,
    byte[] Definition,
    string[] InputKeys,
    WireValue[] InputValues,
    ExecutionStartOptions? StartOptions);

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
/// A value comes back with the exact CLR type and value it had at the sender. Supported input
/// values: <c>null</c>, <c>string</c>, <c>bool</c>, <c>sbyte</c>, <c>byte</c>, <c>short</c>,
/// <c>ushort</c>, <c>int</c>, <c>uint</c>, <c>long</c>, <c>ulong</c>, <c>float</c>, <c>double</c>,
/// <c>decimal</c>, <c>char</c>, <c>Guid</c>, <c>DateTime</c> (kind kept), <c>DateTimeOffset</c>,
/// <c>TimeSpan</c>, <c>byte[]</c>, <c>JsonElement</c>, <c>object?[]</c>, <c>List&lt;object?&gt;</c>,
/// <c>Dictionary&lt;string, object?&gt;</c> and <c>Dictionary&lt;string, string&gt;</c> (the last two
/// with an ordinal or ordinal-ignore-case comparer), nested to at most <see cref="MaxDepth"/> levels.
/// These cover what the execution endpoints (<c>JsonValueConverter</c> output) and the webhook
/// launcher (body, headers, query, <c>DateTimeOffset</c>) send. Anything else throws a
/// <see cref="WireSerializationException"/> at the sender naming the input and its type.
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
            message.StartOptions);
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
            wire.StartOptions);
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
            case byte[] bytes:
                return new WireValue("bytes", Bytes: bytes);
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

        throw new WireSerializationException(
            $"Workflow {path} has type {type.FullName}, which can't be sent to another node. " +
            "Supported: null, string, bool, the integer and floating-point types, decimal, char, Guid, DateTime, " +
            "DateTimeOffset, TimeSpan, byte[], JsonElement, object[], List<object?>, Dictionary<string, object?> " +
            "and Dictionary<string, string> (ordinal or ordinal-ignore-case comparer).");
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
                case "bytes":
                    return wire.Bytes ?? throw new FormatException("no bytes");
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
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException or JsonException or InvalidOperationException)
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

    private static WireValue[] EncodeItems(IReadOnlyList<object?> items, string path, int depth)
    {
        var result = new WireValue[items.Count];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = Encode(items[i], $"{path}[{i}]", depth + 1);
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
