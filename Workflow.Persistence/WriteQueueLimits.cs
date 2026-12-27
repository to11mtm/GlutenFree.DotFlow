// <copyright file="WriteQueueLimits.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence;

/// <summary>The limits of a <see cref="WriteQueue{T}"/>.</summary>
/// <param name="Writers">How many batches are saved at the same time. Each uses a connection.</param>
/// <param name="BatchCount">The most items in a batch.</param>
/// <param name="BatchSize">The most that the items of a batch add up to. One that is bigger is saved alone.</param>
/// <param name="Capacity">The most items that are waiting or being saved. Further calls wait.</param>
public sealed record WriteQueueLimits(int Writers, int BatchCount = 100, long BatchSize = 4_000_000, int Capacity = 5_000);
