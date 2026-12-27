// <copyright file="WebhookRegistrationEntity.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Workflow.Persistence.SqlServer.Data.Entities;

using LinqToDB;
using LinqToDB.Mapping;

/// <summary>Linq2Db entity mapping for the <c>webhook_registrations</c> table. Its unique index is on the lower case of the id.</summary>
[Table("webhook_registrations")]
public class WebhookRegistrationEntity
{
    /// <summary>Gets or sets the id in lower case, which is how it is found.</summary>
    [PrimaryKey]
    [Column("webhook_key", DataType = DataType.NVarChar, Length = 450)]
    [NotNull]
    public string WebhookKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the id, case-insensitive.</summary>
    [Column("webhook_id", DataType = DataType.NVarChar, Length = 450)]
    [NotNull]
    public string WebhookId { get; set; } = string.Empty;

    /// <summary>Gets or sets the workflow it starts.</summary>
    [Column("workflow_def_id")]
    [NotNull]
    public Guid WorkflowDefId { get; set; }

    /// <summary>Gets or sets the allowed HTTP methods, as a JSON array.</summary>
    [Column("allowed_methods", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [NotNull]
    public string AllowedMethods { get; set; } = "[]";

    /// <summary>Gets or sets the secret that requests are signed with.</summary>
    [Column("secret_key", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [Nullable]
    public string? SecretKey { get; set; }

    /// <summary>Gets or sets how they are signed.</summary>
    [Column("signature_scheme", DataType = DataType.NVarChar, Length = int.MaxValue)]
    [Nullable]
    public string? SignatureScheme { get; set; }

    /// <summary>Gets or sets when it was registered.</summary>
    [Column("created_at")]
    [NotNull]
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Gets or sets whether it can be called.</summary>
    [Column("enabled")]
    [NotNull]
    public bool Enabled { get; set; }
}
