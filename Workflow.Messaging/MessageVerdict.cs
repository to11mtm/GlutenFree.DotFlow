// <copyright file="MessageVerdict.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Messaging;

/// <summary>What to tell the sender of a message.</summary>
public enum MessageVerdict
{
    /// <summary>It is dealt with, for good.</summary>
    Done,

    /// <summary>It is kept, and somebody has to look at it.</summary>
    SetAside,

    /// <summary>Nothing could be done now. Send it again.</summary>
    Later,
}
