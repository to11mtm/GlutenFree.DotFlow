// <copyright file="AwsSignInException.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Aws;

using Amazon.Runtime;

/// <summary>
/// The sign-in to AWS is configured wrongly, or AWS gave no credentials. The message says what to do and has no secrets.
/// </summary>
public sealed class AwsSignInException : AmazonClientException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AwsSignInException"/> class.
    /// </summary>
    /// <param name="message">What is wrong, and what to do about it.</param>
    public AwsSignInException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AwsSignInException"/> class.
    /// </summary>
    /// <param name="message">What is wrong, and what to do about it.</param>
    /// <param name="innerException">What the SDK reported.</param>
    public AwsSignInException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>
    /// Finds what AWS said. The SDK wraps it in an exception that only names the call.
    /// </summary>
    /// <param name="ex">What the SDK reported.</param>
    /// <returns>The reason, on one line.</returns>
    internal static string ReasonOf(Exception ex)
    {
        for (var cause = ex; cause is not null; cause = cause.InnerException)
        {
            if (cause is AmazonServiceException { ErrorCode.Length: > 0 } refused)
            {
                return $"{refused.ErrorCode}: {refused.Message}";
            }
        }

        return ex.InnerException is null ? ex.Message : $"{ex.Message} {ex.InnerException.Message}";
    }
}
