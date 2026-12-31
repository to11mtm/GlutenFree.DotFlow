// <copyright file="WaitRequest.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Core.Models;

using System;

/// <summary>
/// A module's result that says: this node isn't done, it waits for an answer from outside or for a deadline. The
/// engine completes the node when one of them comes, through the port <see cref="ReceivedPort"/> or
/// <see cref="TimedOutPort"/> (docs/architecture/plans/14-durable-wait.md).
/// </summary>
/// <param name="Deadline">When to stop waiting; <c>null</c> waits for as long as it takes.</param>
public sealed record WaitRequest(DateTimeOffset? Deadline)
{
    /// <summary>The port that fires when the answer came. It carries the answer.</summary>
    public const string ReceivedPort = "received";

    /// <summary>The output with the time the answer came. It fires with <see cref="ReceivedPort"/>.</summary>
    public const string ReceivedAtPort = "receivedAt";

    /// <summary>The output that says who answered. It fires with <see cref="ReceivedPort"/>.</summary>
    public const string AnsweredByPort = "answeredBy";

    /// <summary>The port of an approval that fires for a yes. It carries the answer.</summary>
    public const string ApprovedPort = "approved";

    /// <summary>The port of an approval that fires for a no. It carries the answer.</summary>
    public const string RejectedPort = "rejected";

    /// <summary>The port of an approval that fires when another run asked about the same and took its place.</summary>
    public const string ReplacedPort = "replaced";

    /// <summary>The output with the time an approval was answered.</summary>
    public const string AnsweredAtPort = "answeredAt";

    /// <summary>The port that fires when the deadline passed. It carries the time.</summary>
    public const string TimedOutPort = "timedOut";
}
