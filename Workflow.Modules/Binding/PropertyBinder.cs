// ────────────────────────────────────────────────────────────────────────────────
// Copyright © GlutenFree 2025. Made with love by Ami-Chan! UwU 💖
// Licensed under the MIT License.
// ────────────────────────────────────────────────────────────────────────────────

namespace Workflow.Modules.Binding;

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LanguageExt;
using Workflow.Core.Models;

/// <summary>
/// ⚙️ Default implementation of <see cref="IPropertyBinder"/>.
/// Resolves variable/node-output references, converts types, applies defaults,
/// validates against schema, and accumulates all errors. The full binding pipeline~ 💖.
/// </summary>
/// <remarks>
/// <para>
/// CopilotNote: The binding pipeline for each port runs in this order:
/// 1. Look up raw value by port name.
/// 2. If missing → apply default or flag required error.
/// 3. If string → check for <c>{{...}}</c> reference patterns and resolve.
/// 4. Convert to expected <see cref="PortDefinition.DataType"/>.
/// 5. Validate the final value type matches schema.
/// 6. Accumulate errors, never short-circuit! UwU ✨.
/// </para>
/// <para>
/// Binding is asynchronous all the way down (the "Async binding" follow-up to Stage 7.9): an inline
/// expression awaits the <see cref="Workflow.Core.Abstractions.IExpressionEvaluator"/> and never
/// blocks on it. A caller on an actor thread must still start binding off that thread
/// (<c>Task.Run</c>): an evaluator may finish synchronously (DynamicExpresso does; Jint offloads,
/// but the contract doesn't promise it), and token resolution always runs on the caller's thread.
/// </para>
/// </remarks>
public class PropertyBinder : IPropertyBinder
{
    /// <summary>
    /// Prefix used to identify variable references (case-insensitive). 💾.
    /// </summary>
    private const string VariablePrefix = "Variable.";

    /// <summary>
    /// Regex pattern for detecting template references like <c>{{Variable.Name}}</c>
    /// or <c>{{NodeId.OutputName}}</c>. Captures the inner expression. 🔍.
    /// </summary>
    /// <remarks>
    /// CopilotNote: The inner group captures everything between {{ and }},
    /// trimmed of whitespace during processing. Supports dots for nested access!
    /// E.g., <c>{{Variable.User.Name}}</c> → inner = "Variable.User.Name". 💫.
    /// <para>
    /// Phase 3.5 (V4): the negative lookbehind lets an author write a **literal** <c>{{</c> by
    /// escaping it as <c>\{\{</c> — needed now that an unresolvable reference fails the node
    /// rather than passing through untouched.
    /// </para>
    /// </remarks>
    private static readonly Regex ReferencePattern = new(
        @"(?<!\\)\{\{\s*(.+?)\s*\}\}",
        RegexOptions.Compiled);

    /// <summary>The escape sequence for a literal <c>{{</c>~ 🚪.</summary>
    private const string EscapedOpenBrace = @"\{\{";

    /// <summary>
    /// 🔌 Reserved template root addressing the executing node's own <c>input</c> port:
    /// <c>{{input}}</c> is the whole value, <c>{{input.Thing.Id}}</c> traverses into it.
    /// </summary>
    private const string SelfInputRoot = "input";

    /// <summary>The dotted prefix form of <see cref="SelfInputRoot"/>~ 🔌.</summary>
    private const string SelfInputPrefix = "input.";

    /// <summary>The label used in error messages for node properties (vs. "Input" for ports).</summary>
    private const string PropertyKind = "Property";

    /// <summary>What a property's error says about braces that were never meant as a reference.</summary>
    private const string LiteralHint = @" If the braces are meant literally, write \{\{.";

    /// <summary>The same inside a JSON object or list, where the backslash itself is escaped.</summary>
    private const string NestedLiteralHint = @" If the braces are meant literally, write \\{\\{ in the JSON.";

    /// <summary>
    /// 🧮 Phase 3.1.7 — Matches a *pure* reference (dotted identifier path, no operators/literals),
    /// distinguishing <c>{{Variable.Count}}</c> from an expression like <c>{{Variable.Count &gt; 5}}</c>.
    /// </summary>
    private static readonly Regex PureReferencePattern = new(
        @"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$",
        RegexOptions.Compiled);

    /// <summary>A pure reference whose node id has a hyphen in it.</summary>
    private static readonly Regex HyphenatedReferencePattern = new(
        @"^[A-Za-z_][A-Za-z0-9_]*(-[A-Za-z0-9_]+)+(\.[A-Za-z0-9_]+)+$",
        RegexOptions.Compiled);

    private static readonly Regex ReferenceTokenPattern = new(
        @"[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)+",
        RegexOptions.Compiled);

    private readonly Workflow.Core.Abstractions.IExpressionEvaluator? _evaluator;
    private readonly bool _enableExpressions;

    /// <summary>
    /// 🧮 Phase 3.1.7 — Memoized token spans per raw expression string. The regex scan is the
    /// hot-path cost; the spans are context-independent so caching them is always safe. Values
    /// are still resolved fresh on every evaluation~ 💨.
    /// </summary>
    private readonly ConcurrentDictionary<string, IReadOnlyList<TokenSpan>> _tokenCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="PropertyBinder"/> class~ 🌸.
    /// </summary>
    /// <param name="evaluator">
    /// 🧮 Phase 3.1.7 — Optional expression evaluator. When provided (and <paramref name="enableExpressions"/>
    /// is true), non-reference templates like <c>{{Variable.Count &gt; 5}}</c> are evaluated as expressions.
    /// When null, only pure <c>{{Variable.X}}</c>/<c>{{NodeId.Output}}</c> references resolve (pre-3.1 behavior).
    /// </param>
    /// <param name="enableExpressions">Whether inline expression evaluation is enabled (default true).</param>
    public PropertyBinder(
        Workflow.Core.Abstractions.IExpressionEvaluator? evaluator = null,
        bool enableExpressions = true)
    {
        _evaluator = evaluator;
        _enableExpressions = enableExpressions;
    }

    /// <inheritdoc />
    public async ValueTask<PropertyBindingResult> BindPropertiesAsync(
        IReadOnlyDictionary<string, object?> rawValues,
        Arr<PortDefinition> schema,
        PropertyBindingContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rawValues);
        ArgumentNullException.ThrowIfNull(context);

        var boundValues = new Dictionary<string, object?>();
        var errors = new List<string>();

        foreach (var port in schema)
        {
            var portName = port.Name;

            // Step 1: Look up raw value by port name. 🔍
            var hasRawValue = TryGetRawValue(rawValues, portName, out var rawValue);

            // Step 2: Handle missing values — apply default or flag error. 💫
            if (!hasRawValue || rawValue == null)
            {
                if (port.DefaultValue != null)
                {
                    // Apply default value. ✨
                    boundValues[portName] = port.DefaultValue;
                    continue;
                }

                if (port.IsRequired)
                {
                    errors.Add($"Required input '{portName}' is missing and has no default value.");
                    continue;
                }

                // Optional with no default — set to null and move on. 🌙
                boundValues[portName] = null;
                continue;
            }

            // Step 3: Resolve references — only when the port opts in (V4). An input's value is
            // produced by an upstream node or supplied as a run input; it is never text an author
            // typed, so expanding it by default would let untrusted data reference workflow
            // variables (and would mangle any payload that legitimately contains "{{"). 🔗
            var resolvedValue = rawValue;
            if (port.SupportsTemplates && rawValue is string stringValue)
            {
                if (ReferencePattern.IsMatch(stringValue))
                {
                    var resolution = await ResolveReferencesAsync(stringValue, context, portName, cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (resolution.HasErrors)
                    {
                        errors.AddRange(resolution.Errors);
                        continue;
                    }

                    resolvedValue = resolution.ResolvedValue;
                }
                else
                {
                    resolvedValue = UnescapeBraces(stringValue);
                }
            }

            // Step 4: Convert to expected data type. 🔄
            var conversion = ConvertToExpectedType(resolvedValue, port.DataType, portName);
            if (conversion.HasErrors)
            {
                errors.AddRange(conversion.Errors);
                continue;
            }

            // Step 5: Validate the final value type (safety check). ✅
            var finalValue = conversion.ConvertedValue;
            if (finalValue != null && port.DataType != typeof(object) && !port.DataType.IsInstanceOfType(finalValue))
            {
                errors.Add(
                    $"Input '{portName}': converted value type '{finalValue.GetType().Name}' " +
                    $"does not match expected type '{port.DataType.Name}'.");
                continue;
            }

            boundValues[portName] = finalValue;
        }

        // Also pass through any extra values not in the schema (for flexibility). 🎁
        foreach (var (key, value) in rawValues)
        {
            if (!boundValues.ContainsKey(key) && !schema.Any(p => p.Name == key))
            {
                boundValues[key] = value;
            }
        }

        return errors.Count > 0
            ? new PropertyBindingResult(false, boundValues, errors.ToArr())
            : PropertyBindingResult.Ok(boundValues);
    }

    /// <inheritdoc />
    public async ValueTask<PropertyBindingResult> BindModulePropertiesAsync(
        IReadOnlyDictionary<string, object?> rawValues,
        Arr<ModulePropertyDefinition> schema,
        PropertyBindingContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rawValues);
        ArgumentNullException.ThrowIfNull(context);

        var bound = new Dictionary<string, object?>(rawValues.Count);
        var errors = new List<string>();

        var templated = schema
            .Where(p => TemplateText.IsExpanded(p, name => TryGetRawValue(rawValues, name, out var value) ? value : null))
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => TemplateText.ExpandsInside(g.First()), StringComparer.OrdinalIgnoreCase);

        foreach (var (name, rawValue) in rawValues)
        {
            // Anything the schema doesn't mark as template-enabled passes through verbatim —
            // SQL text, script bodies and connection strings must stay exactly as authored.
            if (!templated.TryGetValue(name, out var expandsInside)
                || (rawValue is not string && !expandsInside))
            {
                bound[name] = rawValue;
                continue;
            }

            var errorsBefore = errors.Count;
            var value = await ExpandAuthoredAsync(rawValue, name, isNested: false, context, errors, cancellationToken).ConfigureAwait(false);
            if (errors.Count == errorsBefore)
            {
                bound[name] = value;
            }
        }

        return errors.Count > 0
            ? new PropertyBindingResult(false, bound, errors.ToArr())
            : PropertyBindingResult.Ok(bound);
    }

    /// <summary>
    /// Fills in the references in a value that the author wrote, also inside objects and lists.
    /// </summary>
    /// <remarks>
    /// It walks only the authored value. What a reference resolves to is put in as it is and never looked at
    /// again, so a <c>{{Variable.apiKey}}</c> inside upstream data stays text. Names in an object aren't filled in.
    /// </remarks>
    private async ValueTask<object?> ExpandAuthoredAsync(
        object? value,
        string path,
        bool isNested,
        PropertyBindingContext context,
        List<string> errors,
        CancellationToken cancellationToken)
    {
        // Whatever has nothing to fill in stays the same object, with its type.
        if (!HasBraces(value))
        {
            return value;
        }

        switch (value)
        {
            case string text when ReferencePattern.IsMatch(text):
                var resolution = await ResolveReferencesAsync(text, context, path, PropertyKind, cancellationToken).ConfigureAwait(false);
                var hint = isNested ? NestedLiteralHint : LiteralHint;
                errors.AddRange(resolution.Errors.Select(e => e + hint));
                return resolution.ResolvedValue;

            case string text:
                return UnescapeBraces(text);

            case JsonElement json:
                return await ExpandAuthoredAsync(FromJson(json), path, isNested, context, errors, cancellationToken).ConfigureAwait(false);

            case IDictionary map:
                var filledMap = new Dictionary<string, object?>(map.Count);
                foreach (DictionaryEntry entry in map)
                {
                    var key = entry.Key.ToString() ?? string.Empty;
                    filledMap[key] = await ExpandAuthoredAsync(entry.Value, $"{path}.{key}", true, context, errors, cancellationToken).ConfigureAwait(false);
                }

                return filledMap;

            case IList list:
                var filledList = new List<object?>(list.Count);
                for (var i = 0; i < list.Count; i++)
                {
                    filledList.Add(await ExpandAuthoredAsync(list[i], $"{path}[{i}]", true, context, errors, cancellationToken).ConfigureAwait(false));
                }

                return filledList;

            default:
                return value;
        }
    }

    /// <summary>Whether an authored value has a reference or an escaped <c>{{</c> anywhere in its texts.</summary>
    private static bool HasBraces(object? value) => value switch
    {
        string text => text.Contains("{{", StringComparison.Ordinal) || text.Contains(EscapedOpenBrace, StringComparison.Ordinal),
        JsonElement { ValueKind: JsonValueKind.String or JsonValueKind.Object or JsonValueKind.Array } json => HasBraces(FromJson(json)),
        byte[] => false,
        IDictionary map => map.Values.Cast<object?>().Any(HasBraces),
        IList list => list.Cast<object?>().Any(HasBraces),
        _ => false,
    };

    /// <summary>
    /// Turns the <c>\{\{</c> escape back into a literal <c>{{</c>. Only for authored text: a resolved
    /// value that happens to contain the escape stays as it is~ 🚪.
    /// </summary>
    private static string UnescapeBraces(string text)
        => text.Replace(EscapedOpenBrace, "{{", StringComparison.Ordinal);

    /// <summary>
    /// Attempts to find a raw value by port name (exact match, then case-insensitive fallback).
    /// </summary>
    private static bool TryGetRawValue(
        IReadOnlyDictionary<string, object?> rawValues,
        string portName,
        out object? value)
    {
        // Exact match first. ✨
        if (rawValues.TryGetValue(portName, out value))
        {
            return true;
        }

        // Case-insensitive fallback. 🔍
        var match = rawValues.Keys.FirstOrDefault(k =>
            k.Equals(portName, StringComparison.OrdinalIgnoreCase));
        if (match != null)
        {
            value = rawValues[match];
            return true;
        }

        value = null;
        return false;
    }

    /// <summary>
    /// Resolves <c>{{...}}</c> reference patterns within a string value.
    /// Supports <c>{{Variable.Name}}</c> and <c>{{NodeId.OutputName}}</c> patterns. 💫.
    /// </summary>
    /// <remarks>
    /// CopilotNote: If the ENTIRE string is a single reference (e.g., <c>"{{Variable.Count}}"</c>),
    /// the resolved value keeps its original type (int stays int). If the string CONTAINS
    /// references mixed with text (e.g., <c>"Hello {{Variable.Name}}!"</c>), the result
    /// is always a string with interpolated values. Smart and kawaii. 💖.
    /// </remarks>
    private async ValueTask<ReferenceResolution> ResolveReferencesAsync(
        string stringValue,
        PropertyBindingContext context,
        string portName,
        string kind = "Input",
        CancellationToken cancellationToken = default)
    {
        var matches = ReferencePattern.Matches(stringValue);
        if (matches.Count == 0)
        {
            return ReferenceResolution.Resolved(stringValue);
        }

        // If the entire string is a single reference, preserve the resolved type. 🎯
        if (matches.Count == 1 && matches[0].Value == stringValue.Trim())
        {
            var innerExpr = matches[0].Groups[1].Value.Trim();
            var resolution = await ResolveSingleReferenceAsync(innerExpr, context, portName, cancellationToken).ConfigureAwait(false);
            return Relabel(resolution, kind);
        }

        // Multiple references or mixed text — interpolate as string, one match at a time (a match
        // may await an expression, so Regex.Replace's callback won't do). 📝
        var errors = new List<string>();
        var result = new StringBuilder(stringValue.Length);
        var cursor = 0;
        foreach (Match match in matches)
        {
            result.Append(UnescapeBraces(stringValue[cursor..match.Index]));
            var innerExpr = match.Groups[1].Value.Trim();
            var resolution = await ResolveSingleReferenceAsync(innerExpr, context, portName, cancellationToken).ConfigureAwait(false);
            if (resolution.HasErrors)
            {
                errors.AddRange(resolution.Errors);
                result.Append(match.Value); // Leave unresolved in output
            }
            else
            {
                result.Append(resolution.ResolvedValue?.ToString() ?? string.Empty);
            }

            cursor = match.Index + match.Length;
        }

        result.Append(UnescapeBraces(stringValue[cursor..]));

        return errors.Count > 0
            ? Relabel(ReferenceResolution.Failed(errors), kind)
            : ReferenceResolution.Resolved(result.ToString());
    }

    /// <summary>
    /// Rewrites the "Input" prefix the resolution chain produces so a node-property failure reads
    /// as one. Done here rather than threaded through five private methods — the chain is shared
    /// verbatim between ports and properties, and only the label differs~ 🏷️.
    /// </summary>
    private static ReferenceResolution Relabel(ReferenceResolution resolution, string kind)
    {
        if (!resolution.HasErrors || kind == "Input")
        {
            return resolution;
        }

        const string original = "Input '";
        return ReferenceResolution.Failed(resolution.Errors
            .Select(e => e.StartsWith(original, StringComparison.Ordinal)
                ? kind + " '" + e[original.Length..]
                : e)
            .ToList());
    }

    /// <summary>
    /// Resolves a single reference expression (the part inside <c>{{ }}</c>).
    /// Routes to variable resolution or node output resolution. 🔀.
    /// </summary>
    private ValueTask<ReferenceResolution> ResolveSingleReferenceAsync(
        string expression,
        PropertyBindingContext context,
        string portName,
        CancellationToken cancellationToken)
    {
        // 🧮 Phase 3.1.7 — Non-pure-reference templates are evaluated as expressions when enabled
        // (the only part that awaits; everything else resolves synchronously)~
        if (_enableExpressions
            && _evaluator is not null
            && !PureReferencePattern.IsMatch(expression)
            && !IsHyphenatedNodeReference(expression, context)
            && !IsBareSelfInput(expression, context))
        {
            return EvaluateExpressionAsync(expression, context, portName, cancellationToken);
        }

        return new ValueTask<ReferenceResolution>(ResolveReference(expression, context, portName));
    }

    /// <summary>
    /// Whether this is <c>request-1.body</c>, a node with a name like the designer gives. As an expression it would be
    /// a subtraction from a bare name, which never resolves, so the engine's explanation is the better error.
    /// </summary>
    private static bool IsHyphenatedNodeReference(string expression, PropertyBindingContext context)
    {
        if (!HyphenatedReferencePattern.IsMatch(expression))
        {
            return false;
        }

        var nodeId = expression[..expression.IndexOf('.', StringComparison.Ordinal)];
        return context.NodeOutputs.Keys.Any(k => k.Equals(nodeId, StringComparison.OrdinalIgnoreCase))
               || context.ExplainMissingNode?.Invoke(nodeId) is not null;
    }

    /// <summary>Whether the expression is the bare <c>{{input}}</c> root (resolved, never evaluated)~ 🔌.</summary>
    private static bool IsBareSelfInput(string expression, PropertyBindingContext context)
        => context.SelfInputs is not null
           && string.Equals(expression, SelfInputRoot, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves a reference that isn't evaluated as an expression: <c>{{input…}}</c>,
    /// <c>{{Variable.X}}</c> or <c>{{NodeId.Output}}</c>. 🔀.
    /// </summary>
    private static ReferenceResolution ResolveReference(
        string expression,
        PropertyBindingContext context,
        string portName)
    {
        // 🔌 Bare {{input}} — the node's own 'input' port value. Checked before the pure-reference
        // gate because a single undotted identifier isn't a "pure reference" and would otherwise
        // fall into expression evaluation (where 'input' is an unknown identifier)~
        if (IsBareSelfInput(expression, context))
        {
            return ResolveSelfInputReference(string.Empty, context, portName);
        }

        // Check for Variable.X pattern. 💾
        if (expression.StartsWith(VariablePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var variablePath = expression.Substring(VariablePrefix.Length);
            return ResolveVariableReference(variablePath, context, portName);
        }

        // 🔌 {{input.path}} — the node's own input, dot-path below the port value. 'input' is a
        // reserved root (D5 of the HTTP-input plan): it wins over a node that happens to be named
        // 'input', which generated ids ('module-N') can never produce.
        if (context.SelfInputs is not null
            && expression.StartsWith(SelfInputPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return ResolveSelfInputReference(expression.Substring(SelfInputPrefix.Length), context, portName);
        }

        // Otherwise, treat as NodeId.OutputName pattern. 📤
        var dotIndex = expression.IndexOf('.', StringComparison.Ordinal);
        if (dotIndex > 0 && dotIndex < expression.Length - 1)
        {
            var nodeId = expression.Substring(0, dotIndex);
            var outputPath = expression.Substring(dotIndex + 1);
            return ResolveNodeOutputReference(nodeId, outputPath, context, portName);
        }

        // No dot at all — might be a plain variable name (shorthand). 🤷
        return ReferenceResolution.Failed(new List<string>
        {
            $"Input '{portName}': unrecognized reference pattern '{{{{{expression}}}}}'. " +
            $"Expected '{{{{Variable.Name}}}}' or '{{{{NodeId.OutputName}}}}'.",
        });
    }

    /// <summary>
    /// 🧮 Phase 3.1.7 — Evaluates an inline expression (e.g. <c>Variable.Count &gt; 5</c>) via the
    /// injected <see cref="Workflow.Core.Abstractions.IExpressionEvaluator"/>. Dotted reference tokens
    /// (<c>Variable.X</c> / <c>NodeId.Output</c>) that resolve are rewritten to flat evaluator-scope
    /// variables; tokens that don't resolve (e.g. <c>Math.max</c>, <c>JSON.parse</c>) are left intact
    /// for the evaluator to interpret~ ✨.
    /// </summary>
    private async ValueTask<ReferenceResolution> EvaluateExpressionAsync(
        string expression,
        PropertyBindingContext context,
        string portName,
        CancellationToken cancellationToken)
    {
        var tokens = _tokenCache.GetOrAdd(expression, PrepareTokenSpans);
        var scope = new Dictionary<string, object?>(StringComparer.Ordinal);

        string rewritten;
        if (tokens.Count == 0)
        {
            rewritten = expression;
        }
        else
        {
            var builder = new StringBuilder(expression.Length + 16);
            var cursor = 0;
            foreach (var token in tokens)
            {
                builder.Append(expression, cursor, token.Start - cursor);

                var resolution = await ResolveSingleReferenceAsync(token.Text, context, portName, cancellationToken).ConfigureAwait(false);
                if (resolution.HasErrors)
                {
                    // Not a workflow reference (e.g. Math.max, JSON.parse) — leave for the evaluator. 🔧
                    builder.Append(token.Text);
                }
                else
                {
                    var safeName = "__ref_" + token.Text.Replace('.', '_');
                    scope[safeName] = resolution.ResolvedValue;
                    builder.Append(safeName);
                }

                cursor = token.Start + token.Length;
            }

            builder.Append(expression, cursor, expression.Length - cursor);
            rewritten = builder.ToString();
        }

        try
        {
            var value = await _evaluator!.EvaluateAsync(rewritten, scope, cancellationToken).ConfigureAwait(false);
            return ReferenceResolution.Resolved(value);
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested(); // a cancel isn't a bad expression~
            return ReferenceResolution.Failed(new List<string>
            {
                $"Input '{portName}': expression '{{{{{expression}}}}}' failed to evaluate: {ex.Message}",
            });
        }
    }

    /// <inheritdoc/>
    public async ValueTask<ConditionResult> EvaluateConditionAsync(
        string expression,
        PropertyBindingContext context,
        object? value,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_evaluator is null)
        {
            return ConditionResult.Error("no expression evaluator is registered");
        }

        var text = (expression ?? string.Empty).Trim();
        if (text.StartsWith("{{", StringComparison.Ordinal) && text.EndsWith("}}", StringComparison.Ordinal))
        {
            text = text[2..^2].Trim(); // braces are optional~
        }

        if (text.Length == 0)
        {
            return ConditionResult.Error("the condition is empty");
        }

        // Same rewrite as template expressions, except `value…` stays for the evaluator: it's in scope.
        var scope = new Dictionary<string, object?>(StringComparer.Ordinal) { ["value"] = ToScriptValue(value) };
        var builder = new StringBuilder(text.Length + 16);
        var cursor = 0;
        foreach (var token in _tokenCache.GetOrAdd(text, PrepareTokenSpans))
        {
            builder.Append(text, cursor, token.Start - cursor);
            var root = token.Text[..token.Text.IndexOf('.', StringComparison.Ordinal)];
            ReferenceResolution? resolution = root == "value" ? null : await ResolveSingleReferenceAsync(token.Text, context, "condition", cancellationToken).ConfigureAwait(false);
            if (resolution is { HasErrors: false } resolved)
            {
                var safeName = "__ref_" + token.Text.Replace('.', '_');
                scope[safeName] = ToScriptValue(resolved.ResolvedValue);
                builder.Append(safeName);
            }
            else
            {
                builder.Append(token.Text); // value…, Math.max, JSON.parse — or a typo the evaluator reports~
            }

            cursor = token.Start + token.Length;
        }

        builder.Append(text, cursor, text.Length - cursor);

        object? result;
        try
        {
            result = await _evaluator.EvaluateAsync(builder.ToString(), scope, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested(); // a cancel isn't a bad condition~
            return ConditionResult.Error($"'{text}' failed to evaluate: {ex.Message}");
        }

        return result is bool b
            ? ConditionResult.Of(b)
            : ConditionResult.Error($"'{text}' must be true or false, but it gave {(result is null ? "null" : $"'{result}'")}");
    }

    /// <summary>
    /// JSON and other shapes become plain dictionaries / lists / primitives, so <c>value.status</c>
    /// works in the evaluator whatever the upstream module returned~ 🔀.
    /// </summary>
    private static object? ToScriptValue(object? value) => value switch
    {
        null => null,
        JsonElement json => FromJson(json),
        string or bool or int or long or double or decimal or float => value,
        IReadOnlyDictionary<string, object?> map => map.ToDictionary(kv => kv.Key, kv => ToScriptValue(kv.Value)),
        IDictionary<string, object?> map => map.ToDictionary(kv => kv.Key, kv => ToScriptValue(kv.Value)),
        System.Collections.IEnumerable list and not byte[] => list.Cast<object?>().Select(ToScriptValue).ToList(),
        _ => value,
    };

    private static object? FromJson(JsonElement json) => json.ValueKind switch
    {
        JsonValueKind.Object => json.EnumerateObject().ToDictionary(p => p.Name, p => FromJson(p.Value)),
        JsonValueKind.Array => json.EnumerateArray().Select(FromJson).ToList(),
        JsonValueKind.String => json.GetString(),
        JsonValueKind.Number => json.TryGetInt64(out var l) ? l : json.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    /// <summary>
    /// 🧮 Phase 3.1.7 — Scans an expression for dotted reference tokens (context-independent),
    /// so the regex work can be memoized in <see cref="_tokenCache"/>~ 💾.
    /// </summary>
    private static IReadOnlyList<TokenSpan> PrepareTokenSpans(string expression)
    {
        var matches = ReferenceTokenPattern.Matches(expression);
        if (matches.Count == 0)
        {
            return Array.Empty<TokenSpan>();
        }

        var spans = new List<TokenSpan>(matches.Count);
        foreach (Match match in matches)
        {
            spans.Add(new TokenSpan(match.Index, match.Length, match.Value));
        }

        return spans;
    }

    /// <summary>🧮 Phase 3.1.7 — A cached dotted-reference token position within an expression~ 📍.</summary>
    private sealed record TokenSpan(int Start, int Length, string Text);

    /// <summary>
    /// Resolves a <c>{{Variable.Name}}</c> or <c>{{Variable.User.Name}}</c> reference
    /// by traversing the variable dictionary with dot-notation. 💾.
    /// </summary>
    private static ReferenceResolution ResolveVariableReference(
        string variablePath,
        PropertyBindingContext context,
        string portName)
    {
        var segments = variablePath.Split('.');
        var rootName = segments[0];

        // Look up root variable. 🔍
        if (!context.Variables.TryGetValue(rootName, out var current))
        {
            // Case-insensitive fallback. ✨
            var match = context.Variables.Keys.FirstOrDefault(k =>
                k.Equals(rootName, StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                // §10.2: port values used to double as variables. Point at the right syntax when
                // the name is one of this node's incoming values~
                var hint = context.SelfInputs is { } self
                    && self.Keys.Any(k => k.Equals(rootName, StringComparison.OrdinalIgnoreCase))
                    ? $" '{rootName}' is a value arriving on this node's input, not a variable — use "
                      + "{{input…}} for the 'input' port or {{nodeId.port}} for an upstream output."
                    : string.Empty;
                return ReferenceResolution.Failed(new List<string>
                {
                    $"Input '{portName}': variable '{rootName}' not found in binding context.{hint}",
                });
            }

            current = context.Variables[match];
        }

        // Traverse nested segments (dot-notation). 🔗
        for (int i = 1; i < segments.Length; i++)
        {
            if (current == null)
            {
                return ReferenceResolution.Failed(new List<string>
                {
                    $"Input '{portName}': cannot traverse into null at '{string.Join(".", segments.Take(i))}' " +
                    $"while resolving '{{{{Variable.{variablePath}}}}}'.",
                });
            }

            current = TraverseProperty(current, segments[i]);
            if (current == null && i < segments.Length - 1)
            {
                return ReferenceResolution.Failed(new List<string>
                {
                    $"Input '{portName}': property '{segments[i]}' not found on object at " +
                    $"'{string.Join(".", segments.Take(i))}' while resolving '{{{{Variable.{variablePath}}}}}'.",
                });
            }
        }

        return ReferenceResolution.Resolved(current);
    }

    /// <summary>
    /// 🔌 Resolves <c>{{input}}</c> / <c>{{input.path}}</c> against the executing node's own
    /// gathered inputs (<see cref="PropertyBindingContext.SelfInputs"/>). The root value is the
    /// node's <c>input</c> port; dot-path segments traverse below it like every other reference~.
    /// </summary>
    private static ReferenceResolution ResolveSelfInputReference(
        string path,
        PropertyBindingContext context,
        string portName)
    {
        var inputs = context.SelfInputs!;
        if (!inputs.TryGetValue(SelfInputRoot, out var current))
        {
            // Case-insensitive fallback. ✨
            var match = inputs.Keys.FirstOrDefault(k =>
                k.Equals(SelfInputRoot, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                return ReferenceResolution.Failed(new List<string>
                {
                    $"Input '{portName}': '{{{{input}}}}' has no value — connect a previous " +
                    "step to this node's 'input' port.",
                });
            }

            current = inputs[match];
        }

        if (path.Length == 0)
        {
            return ReferenceResolution.Resolved(current);
        }

        var segments = path.Split('.');
        for (int i = 0; i < segments.Length; i++)
        {
            if (current == null)
            {
                return ReferenceResolution.Failed(new List<string>
                {
                    $"Input '{portName}': cannot traverse into null at " +
                    $"'input{(i == 0 ? string.Empty : "." + string.Join(".", segments.Take(i)))}' " +
                    $"while resolving '{{{{input.{path}}}}}'.",
                });
            }

            current = TraverseProperty(current, segments[i]);
        }

        return ReferenceResolution.Resolved(current);
    }

    /// <summary>
    /// Resolves a <c>{{NodeId.OutputName}}</c> reference from predecessor node outputs. 📤.
    /// </summary>
    private static ReferenceResolution ResolveNodeOutputReference(
        string nodeId,
        string outputPath,
        PropertyBindingContext context,
        string portName)
    {
        // Look up the node's outputs. 🔍
        if (!context.NodeOutputs.TryGetValue(nodeId, out var nodeOutputs))
        {
            // Case-insensitive fallback. ✨
            var match = context.NodeOutputs.Keys.FirstOrDefault(k =>
                k.Equals(nodeId, StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                // §10.1: say *why* — not upstream of this node, or upstream but it didn't run~
                var why = context.ExplainMissingNode?.Invoke(nodeId);
                return ReferenceResolution.Failed(new List<string>
                {
                    why is null
                        ? $"Input '{portName}': node '{nodeId}' not found in binding context node outputs."
                        : $"Input '{portName}': {why}",
                });
            }

            nodeOutputs = context.NodeOutputs[match];
        }

        // Get the output value. 📦
        var outputSegments = outputPath.Split('.');
        var outputName = outputSegments[0];

        if (!nodeOutputs.TryGetValue(outputName, out var outputValue))
        {
            // Case-insensitive fallback. ✨
            var outputMatch = nodeOutputs.Keys.FirstOrDefault(k =>
                k.Equals(outputName, StringComparison.OrdinalIgnoreCase));
            if (outputMatch == null)
            {
                return ReferenceResolution.Failed(new List<string>
                {
                    $"Input '{portName}': output '{outputName}' not found on node '{nodeId}'.",
                });
            }

            outputValue = nodeOutputs[outputMatch];
        }

        // Traverse nested segments if any. 🔗
        var current = outputValue;
        for (int i = 1; i < outputSegments.Length; i++)
        {
            if (current == null)
            {
                return ReferenceResolution.Failed(new List<string>
                {
                    $"Input '{portName}': cannot traverse into null at " +
                    $"'{nodeId}.{string.Join(".", outputSegments.Take(i))}' while resolving reference.",
                });
            }

            current = TraverseProperty(current, outputSegments[i]);
        }

        return ReferenceResolution.Resolved(current);
    }

    /// <summary>
    /// Traverses a property on an object by name, supporting dictionaries and
    /// <see cref="JsonElement"/> objects for nested access. 🔗.
    /// </summary>
    private static object? TraverseProperty(object obj, string propertyName)
    {
        // Dictionary access (most common for workflow data). 📖
        if (obj is IReadOnlyDictionary<string, object?> readOnlyDict)
        {
            if (readOnlyDict.TryGetValue(propertyName, out var val))
            {
                return val;
            }

            // Case-insensitive fallback.
            var match = readOnlyDict.Keys.FirstOrDefault(k =>
                k.Equals(propertyName, StringComparison.OrdinalIgnoreCase));
            return match != null ? readOnlyDict[match] : null;
        }

        if (obj is IDictionary<string, object?> dict)
        {
            if (dict.TryGetValue(propertyName, out var val))
            {
                return val;
            }

            var match = dict.Keys.FirstOrDefault(k =>
                k.Equals(propertyName, StringComparison.OrdinalIgnoreCase));
            return match != null ? dict[match] : null;
        }

        // JsonElement traversal. 📋
        if (obj is JsonElement jsonEl && jsonEl.ValueKind == JsonValueKind.Object)
        {
            if (jsonEl.TryGetProperty(propertyName, out var prop))
            {
                return ConvertJsonElement(prop);
            }

            return null;
        }

        // Reflection fallback for POCO objects. 🪞
        var bindingFlags =
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.IgnoreCase;
        var propInfo = obj.GetType().GetProperty(propertyName, bindingFlags);
        return propInfo?.GetValue(obj);
    }

    /// <summary>
    /// Converts a resolved value to the expected data type specified by the port schema.
    /// Handles string-to-primitive parsing, numeric widening, JSON deserialization,
    /// and pass-through for compatible types. 🔄✨.
    /// </summary>
    private static ConversionResult ConvertToExpectedType(
        object? value,
        Type expectedType,
        string portName)
    {
        // Null is always valid for nullable/reference types. 🌙
        if (value == null)
        {
            return ConversionResult.Converted(null);
        }

        var actualType = value.GetType();

        // Already the right type (or assignable) — pass through! ✨
        if (expectedType == typeof(object) || expectedType.IsAssignableFrom(actualType))
        {
            return ConversionResult.Converted(value);
        }

        // String → target type conversions. 📝
        if (value is string str)
        {
            return ConvertFromString(str, expectedType, portName);
        }

        // JsonElement → target type. 📋
        if (value is JsonElement jsonElement)
        {
            return ConvertFromJsonElement(jsonElement, expectedType, portName);
        }

        // Numeric widening conversions (int → long, float → double, etc.). 🔢
        if (IsNumericType(actualType) && IsNumericType(expectedType))
        {
            try
            {
                var converted = Convert.ChangeType(value, expectedType, CultureInfo.InvariantCulture);
                return ConversionResult.Converted(converted);
            }
            catch (Exception ex)
            {
                return ConversionResult.Failed(
                    $"Input '{portName}': numeric conversion from '{actualType.Name}' to " +
                    $"'{expectedType.Name}' failed: {ex.Message}");
            }
        }

        // Last resort: try IConvertible. 🎲
        if (value is IConvertible)
        {
            try
            {
                var converted = Convert.ChangeType(value, expectedType, CultureInfo.InvariantCulture);
                return ConversionResult.Converted(converted);
            }
            catch (Exception)
            {
                // Fall through to error
            }
        }

        return ConversionResult.Failed(
            $"Input '{portName}': cannot convert value of type '{actualType.Name}' " +
            $"to expected type '{expectedType.Name}'.");
    }

    /// <summary>
    /// Converts a string to the expected type via parsing. Supports all common
    /// primitives, dates, GUIDs, TimeSpans, and JSON for complex objects. 📝✨.
    /// </summary>
    private static ConversionResult ConvertFromString(
        string str,
        Type expectedType,
        string portName)
    {
        try
        {
            // String → String (identity). 📝
            if (expectedType == typeof(string))
            {
                return ConversionResult.Converted(str);
            }

            // String → Int. 🔢
            if (expectedType == typeof(int))
            {
                return int.TryParse(str, NumberStyles.Any, CultureInfo.InvariantCulture, out var i)
                    ? ConversionResult.Converted(i)
                    : ConversionResult.Failed($"Input '{portName}': cannot parse '{str}' as int.");
            }

            // String → Long. 📊
            if (expectedType == typeof(long))
            {
                return long.TryParse(str, NumberStyles.Any, CultureInfo.InvariantCulture, out var l)
                    ? ConversionResult.Converted(l)
                    : ConversionResult.Failed($"Input '{portName}': cannot parse '{str}' as long.");
            }

            // String → Double. 📐
            if (expectedType == typeof(double))
            {
                return double.TryParse(str, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)
                    ? ConversionResult.Converted(d)
                    : ConversionResult.Failed($"Input '{portName}': cannot parse '{str}' as double.");
            }

            // String → Float. 🎈
            if (expectedType == typeof(float))
            {
                return float.TryParse(str, NumberStyles.Any, CultureInfo.InvariantCulture, out var f)
                    ? ConversionResult.Converted(f)
                    : ConversionResult.Failed($"Input '{portName}': cannot parse '{str}' as float.");
            }

            // String → Decimal. 💰
            if (expectedType == typeof(decimal))
            {
                return decimal.TryParse(str, NumberStyles.Any, CultureInfo.InvariantCulture, out var m)
                    ? ConversionResult.Converted(m)
                    : ConversionResult.Failed($"Input '{portName}': cannot parse '{str}' as decimal.");
            }

            // String → Bool. ✅
            if (expectedType == typeof(bool))
            {
                return bool.TryParse(str, out var b)
                    ? ConversionResult.Converted(b)
                    : ConversionResult.Failed($"Input '{portName}': cannot parse '{str}' as bool.");
            }

            // String → DateTime. 📅
            if (expectedType == typeof(DateTime))
            {
                return DateTime.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
                    ? ConversionResult.Converted(dt)
                    : ConversionResult.Failed($"Input '{portName}': cannot parse '{str}' as DateTime.");
            }

            // String → DateTimeOffset. 📅
            if (expectedType == typeof(DateTimeOffset))
            {
                return DateTimeOffset.TryParse(str, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
                    ? ConversionResult.Converted(dto)
                    : ConversionResult.Failed($"Input '{portName}': cannot parse '{str}' as DateTimeOffset.");
            }

            // String → Guid. 🎲
            if (expectedType == typeof(Guid))
            {
                return Guid.TryParse(str, out var g)
                    ? ConversionResult.Converted(g)
                    : ConversionResult.Failed($"Input '{portName}': cannot parse '{str}' as Guid.");
            }

            // String → TimeSpan. ⏱️
            if (expectedType == typeof(TimeSpan))
            {
                return TimeSpan.TryParse(str, CultureInfo.InvariantCulture, out var ts)
                    ? ConversionResult.Converted(ts)
                    : ConversionResult.Failed($"Input '{portName}': cannot parse '{str}' as TimeSpan.");
            }

            // String → Complex object via JSON deserialization. 📋
            try
            {
                var deserialized = JsonSerializer.Deserialize(str, expectedType);
                if (deserialized != null)
                {
                    return ConversionResult.Converted(deserialized);
                }
            }
            catch (JsonException)
            {
                // Fall through to generic error
            }

            return ConversionResult.Failed(
                $"Input '{portName}': cannot convert string value to '{expectedType.Name}'.");
        }
        catch (Exception ex)
        {
            return ConversionResult.Failed(
                $"Input '{portName}': conversion error: {ex.Message}");
        }
    }

    /// <summary>
    /// Converts a <see cref="JsonElement"/> to the expected type. 📋.
    /// </summary>
    private static ConversionResult ConvertFromJsonElement(
        JsonElement element,
        Type expectedType,
        string portName)
    {
        try
        {
            // Try direct deserialization first. ✨
            var deserialized = JsonSerializer.Deserialize(element.GetRawText(), expectedType);
            return ConversionResult.Converted(deserialized);
        }
        catch (Exception ex)
        {
            return ConversionResult.Failed(
                $"Input '{portName}': cannot deserialize JSON to '{expectedType.Name}': {ex.Message}");
        }
    }

    /// <summary>
    /// Converts a <see cref="JsonElement"/> to a regular .NET object (for untyped scenarios). 📋.
    /// </summary>
    private static object? ConvertJsonElement(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            JsonValueKind.Array => element.EnumerateArray().Select(ConvertJsonElement).ToList(),
            JsonValueKind.Object => element.EnumerateObject()
                .ToDictionary(p => p.Name, p => ConvertJsonElement(p.Value)),
            _ => element.ToString(),
        };
    }

    /// <summary>
    /// Checks if a type is a numeric type. 🔢.
    /// </summary>
    private static bool IsNumericType(Type type)
    {
        return type == typeof(byte) || type == typeof(sbyte) ||
               type == typeof(short) || type == typeof(ushort) ||
               type == typeof(int) || type == typeof(uint) ||
               type == typeof(long) || type == typeof(ulong) ||
               type == typeof(float) || type == typeof(double) ||
               type == typeof(decimal);
    }

    /// <summary>
    /// Internal result for reference resolution operations. 🔗.
    /// </summary>
    private readonly struct ReferenceResolution
    {
        private ReferenceResolution(object? resolvedValue, IReadOnlyList<string> errors)
        {
            ResolvedValue = resolvedValue;
            Errors = errors;
        }

        public object? ResolvedValue { get; }

        public IReadOnlyList<string> Errors { get; }

        public bool HasErrors => Errors.Count > 0;

        public static ReferenceResolution Resolved(object? value) =>
            new(value, Array.Empty<string>());

        public static ReferenceResolution Failed(IReadOnlyList<string> errors) =>
            new(null, errors);
    }

    /// <summary>
    /// Internal result for type conversion operations. 🔄.
    /// </summary>
    private readonly struct ConversionResult
    {
        private ConversionResult(object? convertedValue, IReadOnlyList<string> errors)
        {
            ConvertedValue = convertedValue;
            Errors = errors;
        }

        public object? ConvertedValue { get; }

        public IReadOnlyList<string> Errors { get; }

        public bool HasErrors => Errors.Count > 0;

        public static ConversionResult Converted(object? value) =>
            new(value, Array.Empty<string>());

        public static ConversionResult Failed(string error) =>
            new(null, new[] { error });
    }
}
