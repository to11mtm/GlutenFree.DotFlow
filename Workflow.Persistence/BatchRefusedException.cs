// <copyright file="BatchRefusedException.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence;

/// <summary>The database refused a batch because of what is in it, and nothing of it is saved. See <see cref="WriteQueue{T}"/>.</summary>
public sealed class BatchRefusedException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="BatchRefusedException"/> class.</summary>
    /// <param name="inner">What the database said.</param>
    public BatchRefusedException(Exception inner)
        : base("The database refused a batch.", inner)
    {
    }
}
