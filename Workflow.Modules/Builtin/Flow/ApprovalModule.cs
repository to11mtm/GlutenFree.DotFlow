// <copyright file="ApprovalModule.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Modules.Builtin.Flow;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LanguageExt;
using Microsoft.Extensions.Logging;
using Workflow.Core.Models;
using Workflow.Modules.Abstractions;
using Workflow.Modules.Builtin.Http;

/// <summary>
/// <c>builtin.approval</c>: asks for a decision and waits for it, for minutes or for weeks. The run goes on through <c>approved</c>,
/// <c>rejected</c> or <c>timedOut</c> (docs/architecture/plans/15a-approvals-and-triggers.md).
/// </summary>
/// <remarks>
/// The approval is stored before anybody is asked. If the server dies after asking and before the run waits, a server that goes on with
/// the run asks again with the same id.
/// </remarks>
public sealed class ApprovalModule : IWorkflowModule
{
    /// <summary>The module's id.</summary>
    public const string Id = "builtin.approval";

    /// <summary>The setting that says how to ask.</summary>
    public const string AskByProperty = "askBy";

    /// <summary>Nobody is told: it is only listed, in the monitor and in the API.</summary>
    public const string AskNobody = "none";

    /// <summary>Asks with an HTTP request.</summary>
    public const string AskByHttp = "http";

    /// <summary>Asks the task service (the process solution).</summary>
    public const string AskByTask = "task";

    /// <summary>Publishes the question to a JetStream stream.</summary>
    public const string AskByNats = "nats";

    /// <summary>The setting that names the connection to ask through.</summary>
    public const string ConnectionProperty = "connection";

    /// <summary>The longest reference.</summary>
    public const int MaxReference = 200;

    /// <summary>The longest question.</summary>
    public const int MaxQuestion = 2000;

    private const string QuestionProperty = "question";
    private const string ValuesProperty = "values";
    private const string UrlProperty = "url";
    private const string TokenProperty = "bearerToken";
    private const string HeadersProperty = "headers";
    private const string TaskTypeProperty = "taskType";
    private const string AskedByProperty = "askedBy";
    private const string ReferenceProperty = "reference";
    private const string RemindAfterProperty = "remindAfter";
    private const string BodyProperty = "body";
    private const string SendToProperty = "sendTo";
    private const string IdProperty = "id";

    // Each goes through a connection that an administrator has defined. Whoever adds one needs an IMessageSender for it in the host.
    private static readonly string[] ThroughConnection = { AskByNats };

    private static readonly string[] Ways = new[] { AskNobody, AskByHttp, AskByTask }.Concat(ThroughConnection).ToArray();

    private readonly HttpRequestModule http = new();

    /// <inheritdoc/>
    public string ModuleId => Id;

    /// <inheritdoc/>
    public string DisplayName => "Approval";

    /// <inheritdoc/>
    public string Category => "Flow Control";

    /// <inheritdoc/>
    public string Description => "Asks for a decision and waits for it, for minutes or for weeks. Goes on as approved, rejected or timed out";

    /// <inheritdoc/>
    public string Icon => "✅";

    /// <inheritdoc/>
    public Version Version => new(1, 0, 0);

    /// <inheritdoc/>
    public ModuleSchema Schema => new(
        Inputs: Arr.create(
            new PortDefinition(
                Name: "input",
                DisplayName: "Input",
                DataType: typeof(object),
                Description: "Optional. Connect a previous step to ask after it",
                IsRequired: false)),
        Outputs: Arr.create(
            new PortDefinition(
                Name: WaitRequest.ApprovedPort,
                DisplayName: "Approved",
                DataType: typeof(object),
                Description: "Fires for a yes. Carries the answer, with its comment and further fields",
                IsRequired: false),
            new PortDefinition(
                Name: WaitRequest.RejectedPort,
                DisplayName: "Rejected",
                DataType: typeof(object),
                Description: "Fires for a no. Carries the answer. If nothing is connected, this way just ends",
                IsRequired: false),
            new PortDefinition(
                Name: WaitRequest.TimedOutPort,
                DisplayName: "Timed Out",
                DataType: typeof(DateTimeOffset),
                Description: "Fires when the deadline passed without an answer. Carries the time. It never counts as approved",
                IsRequired: false),
            new PortDefinition(
                Name: WaitRequest.ReplacedPort,
                DisplayName: "Replaced",
                DataType: typeof(object),
                Description: "Fires when another run asked about the same reference and its type says that the newer one counts. Carries that run's executionId",
                IsRequired: false),
            new PortDefinition(
                Name: WaitRequest.AnsweredByPort,
                DisplayName: "Answered By",
                DataType: typeof(object),
                Description: "Who answered: 'way' (address or api), and if known 'caller', 'verified' (whether it signed in) and 'onBehalfOf'",
                IsRequired: false),
            new PortDefinition(
                Name: WaitRequest.AnsweredAtPort,
                DisplayName: "Answered At",
                DataType: typeof(DateTimeOffset),
                Description: "When the answer came",
                IsRequired: false)),
        Properties: Arr.create(
            new ModulePropertyDefinition(
                Name: WaitModule.TypeProperty,
                DisplayName: "Type",
                DataType: typeof(string),
                Description: "What kind of approval it is, such as refund-approval. An administrator says for each type who may answer",
                IsRequired: true),
            new ModulePropertyDefinition(
                Name: QuestionProperty,
                DisplayName: "Question",
                DataType: typeof(string),
                Description: "What people are asked, such as: Refund {{check.amount}} € to {{check.customer}}?",
                IsRequired: true,
                EditorType: PropertyEditorType.MultilineText,
                SupportsTemplates: true),
            new ModulePropertyDefinition(
                Name: ValuesProperty,
                DisplayName: "Values",
                DataType: typeof(object),
                Description: "Optional. What they need to decide, by name, such as { \"amount\": \"{{check.amount}}\" }. Everybody who may answer sees it",
                IsRequired: false,
                EditorType: PropertyEditorType.Json,
                SupportsTemplates: true),
            new ModulePropertyDefinition(
                Name: AskByProperty,
                DisplayName: "Ask by",
                DataType: typeof(string),
                Description: "none: nobody is told, it is only listed in the monitor and the API. http: send it to an address. task: ask the task service. nats: publish it to NATS",
                IsRequired: false,
                DefaultValue: AskNobody,
                EditorType: PropertyEditorType.Dropdown,
                AllowedValues: Arr.create<object>(Ways)),
            new ModulePropertyDefinition(
                Name: ConnectionProperty,
                DisplayName: "Connection",
                DataType: typeof(string),
                Description: "For nats: the message connection to ask through. An administrator adds them in the settings",
                IsRequired: false),
            new ModulePropertyDefinition(
                Name: SendToProperty,
                DisplayName: "Send to",
                DataType: typeof(string),
                Description: "For nats: the subject, such as refunds.requests. A JetStream stream has to take it",
                IsRequired: false,
                SupportsTemplates: true),
            new ModulePropertyDefinition(
                Name: UrlProperty,
                DisplayName: "Address to ask",
                DataType: typeof(string),
                Description: "For http: where the question is sent, with POST. For task: the address of the task service, without a path",
                IsRequired: false,
                SupportsTemplates: true),
            new ModulePropertyDefinition(
                Name: TokenProperty,
                DisplayName: "Bearer token",
                DataType: typeof(string),
                Description: "For http and task: the key to sign in with there. Use a secret variable: {{Variable.ApprovalsKey}}",
                IsRequired: false,
                SupportsTemplates: true),
            new ModulePropertyDefinition(
                Name: HeadersProperty,
                DisplayName: "Headers",
                DataType: typeof(Dictionary<string, string>),
                Description: "For http: further headers",
                IsRequired: false,
                EditorType: PropertyEditorType.Json,
                SupportsTemplates: true),
            new ModulePropertyDefinition(
                Name: TaskTypeProperty,
                DisplayName: "Task type",
                DataType: typeof(string),
                Description: "For task: the type there, if it has another name than here",
                IsRequired: false),
            new ModulePropertyDefinition(
                Name: AskedByProperty,
                DisplayName: "Asked by",
                DataType: typeof(string),
                Description: "For task: the person who asks, as the task service names them, such as local:sam",
                IsRequired: false,
                SupportsTemplates: true),
            new ModulePropertyDefinition(
                Name: ReferenceProperty,
                DisplayName: "Own reference",
                DataType: typeof(string),
                Description: "Optional, such as {{Variable.orderNumber}}: only if whoever answers can't return DotFlow's own reference. Two runs can't wait with the same one; the type says what happens then",
                IsRequired: false,
                SupportsTemplates: true),
            new ModulePropertyDefinition(
                Name: RemindAfterProperty,
                DisplayName: "Ask again after",
                DataType: typeof(string),
                Description: "Optional, for http and nats: if there is no answer by then, the question is sent once more, with \"reminder\": true. Such as 1d, or a time with its time zone",
                IsRequired: false,
                SupportsTemplates: true),
            new ModulePropertyDefinition(
                Name: WaitModule.DeadlineProperty,
                DisplayName: "Deadline",
                DataType: typeof(string),
                Description: "How long to wait, such as 30m, 12h or 2d 6h, or a time with its time zone, such as 2027-01-31T17:00:00+01:00",
                IsRequired: false,
                SupportsTemplates: true),
            new ModulePropertyDefinition(
                Name: WaitModule.NoDeadlineProperty,
                DisplayName: "No deadline",
                DataType: typeof(bool),
                Description: "Wait for as long as it takes. A run whose answer never comes stays until somebody cancels it",
                IsRequired: false,
                DefaultValue: false,
                EditorType: PropertyEditorType.Boolean)));

    /// <summary>Whether an approval asks the task service, which answers at the secret address.</summary>
    /// <param name="node">The node.</param>
    /// <returns>Whether it does.</returns>
    public static bool NeedsAddress(NodeDefinition node) => node.ModuleId == Id && WaitModule.SettingOf(node, AskByProperty) == AskByTask;

    /// <summary>Gets how an approval asks.</summary>
    /// <param name="node">The node.</param>
    /// <returns>One of the ways.</returns>
    public static string AskByOf(NodeDefinition node) => WaitModule.SettingOf(node, AskByProperty) ?? AskNobody;

    /// <summary>Gets the connection that an approval asks through.</summary>
    /// <param name="node">The node.</param>
    /// <returns>Its name; <c>null</c>: it isn't an approval, or needs none.</returns>
    public static string? ConnectionOf(NodeDefinition node)
        => node.ModuleId == Id && ThroughConnection.Contains(AskByOf(node), StringComparer.Ordinal) ? WaitModule.SettingOf(node, ConnectionProperty) : null;

    /// <inheritdoc/>
    public ValidationResult ValidateConfiguration(IReadOnlyDictionary<string, object?> configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var errors = new List<ValidationError>();
        void Add(string code, string message, string property) => errors.Add(new ValidationError(code, message, PropertyName: property));

        if (Text(configuration, WaitModule.TypeProperty) is not { } type)
        {
            Add("APPROVAL_TYPE", "Choose the type of the approval. It says who may answer.", WaitModule.TypeProperty);
        }
        else if (!WaitTypeId.IsValid(type))
        {
            Add("APPROVAL_TYPE", $"'{type}' can't be a type. It needs {WaitTypeId.Rule}.", WaitModule.TypeProperty);
        }

        if (Text(configuration, QuestionProperty) is null)
        {
            Add("APPROVAL_QUESTION", "Write what people are asked.", QuestionProperty);
        }

        var askBy = Text(configuration, AskByProperty) ?? AskNobody;
        if (!Ways.Contains(askBy, StringComparer.Ordinal))
        {
            Add("APPROVAL_ASK_BY", $"'{askBy}' isn't a way to ask. Use one of {string.Join(", ", Ways)}.", AskByProperty);
        }
        else if (ThroughConnection.Contains(askBy, StringComparer.Ordinal))
        {
            if (Text(configuration, ConnectionProperty) is null)
            {
                Add("APPROVAL_CONNECTION", "Choose the connection to ask through.", ConnectionProperty);
            }

            if (Text(configuration, SendToProperty) is null)
            {
                Add("APPROVAL_SEND_TO", "Say where the question is sent.", SendToProperty);
            }
        }
        else if (askBy != AskNobody && Text(configuration, UrlProperty) is null)
        {
            Add("APPROVAL_URL", "Set the address to ask.", UrlProperty);
        }

        var now = DateTimeOffset.UtcNow;
        if (WaitModule.ReadDeadline(configuration, now, out var deadline) is { } problem)
        {
            Add("APPROVAL_DEADLINE", problem, WaitModule.DeadlineProperty);
        }

        // A template that comes out empty must not become an approval without the reference.
        if (configuration.GetValueOrDefault(ReferenceProperty) is string && Text(configuration, ReferenceProperty) is null)
        {
            Add("APPROVAL_REFERENCE", "The reference is empty.", ReferenceProperty);
        }
        else if (Text(configuration, ReferenceProperty) is { } reference && (reference.Length > MaxReference || reference.Contains('\0')))
        {
            Add("APPROVAL_REFERENCE", $"The reference can have {MaxReference} characters.", ReferenceProperty);
        }

        if (Text(configuration, RemindAfterProperty) is { } after)
        {
            if (askBy is AskNobody or AskByTask)
            {
                Add("APPROVAL_REMIND", askBy == AskByTask ? "The task service reminds people itself. Set it in the task type." : "Nobody is asked, so nobody can be reminded.", RemindAfterProperty);
            }
            else if (ReadTime(after, now, out var remindAt) is { } wrong)
            {
                Add("APPROVAL_REMIND", wrong, RemindAfterProperty);
            }
            else if (remindAt >= deadline)
            {
                Add("APPROVAL_REMIND", "Asking again has to come before the deadline.", RemindAfterProperty);
            }
        }

        return errors.Count == 0 ? ValidationResult.Success() : ValidationResult.Failure(errors.ToArray());
    }

    /// <inheritdoc/>
    public async Task<ModuleResult> ExecuteAsync(ModuleExecutionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (this.ValidateConfiguration(context.Properties) is { IsValid: false } wrong)
        {
            return ModuleResult.Fail(string.Join(" ", wrong.Errors.Select(e => e.Message)));
        }

        var text = Text(context.Properties, QuestionProperty)!;
        if (text.Length > MaxQuestion)
        {
            return ModuleResult.Fail($"The question has {text.Length} characters. It can have {MaxQuestion}; put the rest into the values.");
        }

        if (context.Services.GetService(typeof(IApprovals)) is not IApprovals approvals)
        {
            return ModuleResult.Fail("This server can't take answers. That needs SQLite, Postgres or SQL Server for the run history.");
        }

        WaitModule.ReadDeadline(context.Properties, DateTimeOffset.UtcNow, out var deadline);
        var type = Text(context.Properties, WaitModule.TypeProperty)!;
        var question = new ApprovalQuestion(text, context.Properties.GetValueOrDefault(ValuesProperty));
        string? address;
        try
        {
            address = await approvals.OpenAsync(context.ExecutionId, context.NodeId, type, question, Text(context.Properties, ReferenceProperty), cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            return ModuleResult.Fail(ex.Message, ex);
        }

        var askBy = Text(context.Properties, AskByProperty) ?? AskNobody;
        var problem = askBy switch
        {
            AskByHttp => await this.AskByHttpAsync(context, approvals, MessageOf(context, type, question, deadline, address), cancellationToken).ConfigureAwait(false),
            AskByTask when address is null =>
                $"The task service answers at an address, but waits of the type '{type}' take no answers there, or this server doesn't know its own address (Signals:PublicUrl).",
            AskByTask => await this.SendAsync(
                context, RequestOf(context, Text(context.Properties, UrlProperty)!.TrimEnd('/') + "/api/v1/tasks", TaskOf(context, type, question, address)), cancellationToken).ConfigureAwait(false),
            AskNobody => null,
            _ => await AskThroughConnectionAsync(context, approvals, askBy, MessageOf(context, type, question, deadline, address), cancellationToken).ConfigureAwait(false),
        };
        return problem is null ? ModuleResult.WithWait(new WaitRequest(deadline)) : ModuleResult.Fail(problem);
    }

    // The same for every way of asking. The id tells the receiver that a question came twice.
    private static Dictionary<string, object?> MessageOf(ModuleExecutionContext context, string type, ApprovalQuestion question, DateTimeOffset? deadline, string? address)
    {
        var message = new Dictionary<string, object?>
        {
            ["id"] = ReferenceOf(context),
            ["type"] = type,
            ["reference"] = Text(context.Properties, ReferenceProperty) ?? ReferenceOf(context),
            ["executionId"] = context.ExecutionId,
            ["nodeId"] = context.NodeId,
            ["question"] = question.Text,
            ["values"] = question.Values,
            ["deadline"] = deadline,
        };
        if (address is not null)
        {
            message["answerTo"] = address;
        }

        return message;
    }

    private static Dictionary<string, object?> TaskOf(ModuleExecutionContext context, string type, ApprovalQuestion question, string address)
    {
        var task = new Dictionary<string, object?>
        {
            ["type"] = Text(context.Properties, TaskTypeProperty) ?? type,
            ["key"] = ReferenceOf(context),
            ["correlationId"] = Text(context.Properties, ReferenceProperty) ?? context.ExecutionId.ToString(),
            ["answerTo"] = address,
            ["values"] = question.Values ?? new Dictionary<string, object?>(),
        };
        if (Text(context.Properties, AskedByProperty) is { } person)
        {
            task["askedBy"] = person;
        }

        return task;
    }

    /// <summary>Asks once more. For the host, when a reminder is due.</summary>
    /// <param name="services">The host's services.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="executionId">The run.</param>
    /// <param name="nodeId">The approval.</param>
    /// <param name="request">What <see cref="IApprovals.RemindAsync"/> was given, as JSON.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What went wrong; <c>null</c>: it was taken.</returns>
    public Task<string?> AskAgainAsync(
        IServiceProvider services, ILogger logger, Guid executionId, string nodeId, JsonElement request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        string Part(string name) => request.GetProperty(name).GetString()!;
        if (request.TryGetProperty(AskByProperty, out var way))
        {
            return SendAsync(services, new QuestionToSend(way.GetString()!, Part(ConnectionProperty), Part(SendToProperty), Part(IdProperty), request.GetProperty(BodyProperty), executionId), cancellationToken);
        }

        return this.SendAsync(
            new ModuleExecutionContext
            {
                Inputs = new Dictionary<string, object?>(),
                Properties = new Dictionary<string, object?>(),
                Variables = new Dictionary<string, object?>(),
                Logger = logger,
                Services = services,
                ExecutionId = executionId,
                NodeId = nodeId,
            },
            request.EnumerateObject().ToDictionary(
                p => p.Name,
                p => p.Value.ValueKind switch
                {
                    JsonValueKind.String => p.Value.GetString(),
                    JsonValueKind.Object when p.Name == HeadersProperty => p.Value.EnumerateObject().ToDictionary(h => h.Name, h => (object?)h.Value.ToString()),
                    _ => (object?)p.Value,
                }),
            cancellationToken);
    }

    // What went wrong; null: it was taken.
    private static async Task<string?> SendAsync(IServiceProvider services, QuestionToSend question, CancellationToken cancellationToken)
    {
        var problem = services.GetService(typeof(IQuestionSender)) is IQuestionSender sender
            ? await sender.SendAsync(question, cancellationToken).ConfigureAwait(false)
            : "This server has no message connections.";
        return problem is null ? null : $"The approval couldn't be asked for: {problem}";
    }

    private static async Task<string?> AskThroughConnectionAsync(
        ModuleExecutionContext context, IApprovals approvals, string way, Dictionary<string, object?> message, CancellationToken cancellationToken)
    {
        var question = new QuestionToSend(way, Text(context.Properties, ConnectionProperty)!, Text(context.Properties, SendToProperty)!, ReferenceOf(context), message, context.ExecutionId);
        var problem = await SendAsync(context.Services, question, cancellationToken).ConfigureAwait(false);
        if (problem is null && Text(context.Properties, RemindAfterProperty) is { } after)
        {
            ReadTime(after, DateTimeOffset.UtcNow, out var at);

            // The message in it has the same id as the first one. The broker gets another, or it would take it for a copy and drop it.
            var again = new Dictionary<string, object?>
            {
                [AskByProperty] = way,
                [ConnectionProperty] = question.Connection,
                [SendToProperty] = question.To,
                [IdProperty] = question.Id + "/reminder",
                [BodyProperty] = new Dictionary<string, object?>(message) { ["reminder"] = true },
            };
            await approvals.RemindAsync(context.ExecutionId, context.NodeId, at!.Value, again, cancellationToken).ConfigureAwait(false);
        }

        return problem;
    }

    private static string? ReadTime(string text, DateTimeOffset now, out DateTimeOffset? time)
        => WaitModule.ReadDeadline(new Dictionary<string, object?> { [WaitModule.DeadlineProperty] = text }, now, out time) is null
            ? null
            : $"'{text}' is not a time to ask again. Use a duration such as 12h or 1d, or a time with its time zone.";

    private static string ReferenceOf(ModuleExecutionContext context) => $"{context.ExecutionId}/{context.NodeId}";

    private static string? Text(IReadOnlyDictionary<string, object?> settings, string name)
        => Convert.ToString(settings.GetValueOrDefault(name), CultureInfo.InvariantCulture)?.Trim() is { Length: > 0 } text ? text : null;

    // The settings of an HTTP request. Sent by the HTTP step, so the same rules count for where a workflow may send something.
    private static Dictionary<string, object?> RequestOf(ModuleExecutionContext context, string url, Dictionary<string, object?> body)
    {
        var request = new Dictionary<string, object?> { [UrlProperty] = url, ["method"] = "POST", [BodyProperty] = body };
        if (context.Properties.GetValueOrDefault(HeadersProperty) is { } headers)
        {
            request[HeadersProperty] = headers;
        }

        if (Text(context.Properties, TokenProperty) is { } token)
        {
            request["authType"] = "bearer";
            request[TokenProperty] = token;
        }

        return request;
    }

    private async Task<string?> AskByHttpAsync(ModuleExecutionContext context, IApprovals approvals, Dictionary<string, object?> message, CancellationToken cancellationToken)
    {
        var url = Text(context.Properties, UrlProperty)!;
        var problem = await this.SendAsync(context, RequestOf(context, url, message), cancellationToken).ConfigureAwait(false);
        if (problem is null && Text(context.Properties, RemindAfterProperty) is { } after)
        {
            ReadTime(after, DateTimeOffset.UtcNow, out var at);
            var again = RequestOf(context, url, new Dictionary<string, object?>(message) { ["reminder"] = true });
            await approvals.RemindAsync(context.ExecutionId, context.NodeId, at!.Value, again, cancellationToken).ConfigureAwait(false);
        }

        return problem;
    }

    // What went wrong; null: it was taken.
    private async Task<string?> SendAsync(ModuleExecutionContext context, Dictionary<string, object?> request, CancellationToken cancellationToken)
    {
        var sent = await this.http.ExecuteAsync(context with { Properties = request }, cancellationToken).ConfigureAwait(false);
        if (!sent.Success)
        {
            return $"The approval couldn't be asked for: {sent.ErrorMessage}";
        }

        return sent.Outputs.GetValueOrDefault("success") is true
            ? null
            : $"The approval couldn't be asked for: the answer was {sent.Outputs.GetValueOrDefault("statusCode")}. {Shorten(sent.Outputs.GetValueOrDefault("body"))}".TrimEnd();
    }

    private static string Shorten(object? body)
    {
        var text = body as string ?? (body is null ? string.Empty : JsonSerializer.Serialize(body));
        return text.Length <= 500 ? text : text[..500] + "…";
    }
}
