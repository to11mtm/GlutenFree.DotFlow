// <copyright file="MergeHint.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data;

/// <summary>The hint for every <c>MERGE</c>.</summary>
internal static class MergeHint
{
    /// <summary>
    /// Whoever writes a key waits for the others that write it, also when there is no row yet: <c>HOLDLOCK</c> locks the place where the row would
    /// be. Without it, as in linq2db's <c>InsertOrUpdateAsync</c>, two insert and one fails.
    /// </summary>
    /// <remarks>
    /// The key has to be the clustered one. With another, SQL Server scans a small table instead of looking the key up, and then this hint
    /// locks the whole table: calls about other keys wait too, and deadlock.
    /// </remarks>
    public const string OneAtATime = "HOLDLOCK";
}
