// <copyright file="Problems.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Api;

using System.Collections.Generic;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Processes.Core;
using Processes.Types;

/// <summary>Says what went wrong, always in the same form (RFC 9457), with a <c>code</c> that programs can read.</summary>
internal static partial class Problems
{
    public static IResult NotFound(string what = "There is no such task.") => Problem(StatusCodes.Status404NotFound, "notFound", what);

    public static IResult Of(Refused refused) => Problem(refused.Status, refused.Code, refused.Text);

    public static IResult SignInFailed(string text) => Problem(StatusCodes.Status401Unauthorized, "signInFailed", text);

    public static IResult Forbidden(string code, string text) => Problem(StatusCodes.Status403Forbidden, code, text);

    public static IResult Unusable(string code, string text) => Problem(StatusCodes.Status422UnprocessableEntity, code, text);

    public static IResult Conflict(string code, string text, Guid? task = null) => Problem(StatusCodes.Status409Conflict, code, text, task is null ? null : new() { ["task"] = task });

    public static IResult Of(IReadOnlyList<TypeProblem> problems) => Problem(StatusCodes.Status422UnprocessableEntity, "typeNotUsable", "This type can't be published yet.", new() { ["problems"] = problems });

    public static IResult Of(Refusal refusal) => Problem(
        refusal.Kind switch
        {
            RefusalKind.NotAsked or RefusalKind.IsTheAsker => StatusCodes.Status403Forbidden,
            RefusalKind.Ended or RefusalKind.Queued or RefusalKind.AlreadyAnswered => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status422UnprocessableEntity,
        },
        JsonNamingPolicy.CamelCase.ConvertName(refusal.Kind.ToString()),
        refusal.Text);

    /// <summary>Says what is wrong with a request that can't be read.</summary>
    /// <param name="context">The answer so far.</param>
    public static void Explain(ProblemDetailsContext context)
    {
        if (context.Exception is not BadHttpRequestException wrong)
        {
            return;
        }

        // Names of the program's own types help nobody, and tell strangers more than they need.
        var unknown = UnknownPattern().Match(wrong.InnerException?.Message ?? string.Empty);
        var missing = MissingPattern().Match(wrong.InnerException?.Message ?? string.Empty);
        context.ProblemDetails.Extensions["code"] = "invalid";
        context.ProblemDetails.Detail = unknown.Success ? $"There is no \"{unknown.Groups[1].Value}\" here. Is it spelled right?"
            : missing.Success ? $"These are missing: {missing.Groups[1].Value}."
            : wrong.InnerException is JsonException { Path: { Length: > 0 } path } ? $"The JSON can't be read at {path}."
            : "The request can't be read.";
    }

    [GeneratedRegex(@"The JSON property '([^']{1,100})' could not be mapped", RegexOptions.CultureInvariant)]
    private static partial Regex UnknownPattern();

    [GeneratedRegex(@"missing required properties(?:,)? including: ([^.]{1,300})\.", RegexOptions.CultureInvariant)]
    private static partial Regex MissingPattern();

    private static IResult Problem(int status, string code, string text, Dictionary<string, object?>? more = null)
        => Results.Problem(text, statusCode: status, extensions: new Dictionary<string, object?>(more ?? []) { ["code"] = code });
}
