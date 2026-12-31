// <copyright file="Rows.cs" company="GlutenFree">
// Copyright (c) GlutenFree. All rights reserved.
// </copyright>

namespace Processes.Store;

using LinqToDB.Mapping;

// A column that can't be null has to say so. Otherwise linq2db adds "or both are null" when it compares two of them.

/// <summary>An event.</summary>
[Table("task_events")]
internal sealed class EventRow
{
    [PrimaryKey(0), Column("task", CanBeNull = false)]
    public string Task { get; set; } = string.Empty;

    [PrimaryKey(1), Column("version", CanBeNull = false)]
    public int Version { get; set; }

    [Column("name", CanBeNull = false)]
    public string Name { get; set; } = string.Empty;

    [Column("at", CanBeNull = false)]
    public long At { get; set; }

    [Column("json", CanBeNull = false)]
    public string Json { get; set; } = string.Empty;

    [Column("hash"), Nullable]
    public string? Hash { get; set; }
}

/// <summary>What lists and workers need of a task.</summary>
[Table("tasks")]
internal sealed class TaskRow
{
    [PrimaryKey, Column("id", CanBeNull = false)]
    public string Id { get; set; } = string.Empty;

    [Column("tenant", CanBeNull = false)]
    public string Tenant { get; set; } = string.Empty;

    [Column("client", CanBeNull = false)]
    public string Client { get; set; } = string.Empty;

    [Column("type", CanBeNull = false)]
    public string Type { get; set; } = string.Empty;

    [Column("type_version", CanBeNull = false)]
    public int TypeVersion { get; set; }

    [Column("subject"), Nullable]
    public string? Subject { get; set; }

    [Column("sort_order"), Nullable]
    public long? SortOrder { get; set; }

    [Column("status", CanBeNull = false)]
    public int Status { get; set; }

    [Column("version", CanBeNull = false)]
    public int Version { get; set; }

    [Column("agreed", CanBeNull = false)]
    public bool Agreed { get; set; }

    [Column("work_finished", CanBeNull = false)]
    public bool WorkFinished { get; set; }

    [Column("stuck", CanBeNull = false)]
    public bool Stuck { get; set; }

    [Column("asker_provider"), Nullable]
    public string? AskerProvider { get; set; }

    [Column("asker_id"), Nullable]
    public string? AskerId { get; set; }

    [Column("not_the_asker", CanBeNull = false)]
    public bool NotTheAsker { get; set; }

    [Column("title", CanBeNull = false)]
    public string Title { get; set; } = string.Empty;

    [Column("summary", CanBeNull = false)]
    public string Summary { get; set; } = string.Empty;

    [Column("created_at", CanBeNull = false)]
    public long CreatedAt { get; set; }

    [Column("due_at"), Nullable]
    public long? DueAt { get; set; }

    [Column("next_at"), Nullable]
    public long? NextAt { get; set; }
}

/// <summary>A version of a task type.</summary>
[Table("task_types")]
internal sealed class TypeRow
{
    [PrimaryKey(0), Column("tenant", CanBeNull = false)]
    public string Tenant { get; set; } = string.Empty;

    [PrimaryKey(1), Column("name", CanBeNull = false)]
    public string Name { get; set; } = string.Empty;

    [PrimaryKey(2), Column("version", CanBeNull = false)]
    public int Version { get; set; }

    [Column("definition", CanBeNull = false)]
    public string Definition { get; set; } = string.Empty;

    [Column("page", CanBeNull = false)]
    public string Page { get; set; } = string.Empty;

    [Column("parts", CanBeNull = false)]
    public string Parts { get; set; } = string.Empty;

    [Column("fingerprint", CanBeNull = false)]
    public string Fingerprint { get; set; } = string.Empty;

    [Column("published_at", CanBeNull = false)]
    public long PublishedAt { get; set; }

    [Column("published_by", CanBeNull = false)]
    public string PublishedBy { get; set; } = string.Empty;
}

/// <summary>A system that may ask.</summary>
[Table("systems")]
internal sealed class SystemRow
{
    [PrimaryKey, Column("key_hash", CanBeNull = false)]
    public string KeyHash { get; set; } = string.Empty;

    [Column("tenant", CanBeNull = false)]
    public string Tenant { get; set; } = string.Empty;

    [Column("name", CanBeNull = false)]
    public string Name { get; set; } = string.Empty;

    [Column("types"), Nullable]
    public string? Types { get; set; }

    [Column("may_publish", CanBeNull = false)]
    public bool MayPublish { get; set; }

    [Column("created_at", CanBeNull = false)]
    public long CreatedAt { get; set; }

    [Column("disabled_at"), Nullable]
    public long? DisabledAt { get; set; }
}

/// <summary>A person.</summary>
[Table("people")]
internal sealed class PersonRow
{
    [PrimaryKey(0), Column("tenant", CanBeNull = false)]
    public string Tenant { get; set; } = string.Empty;

    [PrimaryKey(1), Column("provider", CanBeNull = false)]
    public string Provider { get; set; } = string.Empty;

    [PrimaryKey(2), Column("id", CanBeNull = false)]
    public string Id { get; set; } = string.Empty;

    [Column("name", CanBeNull = false)]
    public string Name { get; set; } = string.Empty;

    [Column("email"), Nullable]
    public string? Email { get; set; }

    [Column("changed_at", CanBeNull = false)]
    public long ChangedAt { get; set; }

    [Column("switched_off_at"), Nullable]
    public long? SwitchedOffAt { get; set; }

    [Column("erased_at"), Nullable]
    public long? ErasedAt { get; set; }
}

/// <summary>That a person is in a group.</summary>
[Table("person_groups")]
internal sealed class PersonGroupRow
{
    [PrimaryKey(0), Column("tenant", CanBeNull = false)]
    public string Tenant { get; set; } = string.Empty;

    [PrimaryKey(1), Column("provider", CanBeNull = false)]
    public string Provider { get; set; } = string.Empty;

    [PrimaryKey(2), Column("id", CanBeNull = false)]
    public string Id { get; set; } = string.Empty;

    [PrimaryKey(3), Column("group_provider", CanBeNull = false)]
    public string GroupProvider { get; set; } = string.Empty;

    [PrimaryKey(4), Column("group_id", CanBeNull = false)]
    public string GroupId { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether an administrator said so, and not the sign-in.</summary>
    [PrimaryKey(5), Column("given", CanBeNull = false)]
    public bool Given { get; set; }
}

/// <summary>A name and a password.</summary>
[Table("accounts")]
internal sealed class AccountRow
{
    [PrimaryKey(0), Column("tenant", CanBeNull = false)]
    public string Tenant { get; set; } = string.Empty;

    [PrimaryKey(1), Column("id", CanBeNull = false)]
    public string Id { get; set; } = string.Empty;

    [Column("password", CanBeNull = false)]
    public string Password { get; set; } = string.Empty;

    [Column("failed", CanBeNull = false)]
    public int Failed { get; set; }

    [Column("locked_until"), Nullable]
    public long? LockedUntil { get; set; }

    [Column("changed_at", CanBeNull = false)]
    public long ChangedAt { get; set; }
}

/// <summary>That somebody is signed in.</summary>
[Table("sessions")]
internal sealed class SessionRow
{
    [PrimaryKey(0), Column("hash", CanBeNull = false)]
    public string Hash { get; set; } = string.Empty;

    [Column("tenant", CanBeNull = false)]
    public string Tenant { get; set; } = string.Empty;

    [Column("provider", CanBeNull = false)]
    public string Provider { get; set; } = string.Empty;

    [Column("id", CanBeNull = false)]
    public string Id { get; set; } = string.Empty;

    [Column("way", CanBeNull = false)]
    public string Way { get; set; } = string.Empty;

    [Column("verified", CanBeNull = false)]
    public bool Verified { get; set; }

    [Column("created_at", CanBeNull = false)]
    public long CreatedAt { get; set; }

    [Column("ends_at", CanBeNull = false)]
    public long EndsAt { get; set; }
}

/// <summary>That somebody may choose a password.</summary>
[Table("invitations")]
internal sealed class InvitationRow
{
    [PrimaryKey(0), Column("hash", CanBeNull = false)]
    public string Hash { get; set; } = string.Empty;

    [Column("tenant", CanBeNull = false)]
    public string Tenant { get; set; } = string.Empty;

    [Column("id"), Nullable]
    public string? Id { get; set; }

    [Column("ends_at", CanBeNull = false)]
    public long EndsAt { get; set; }
}

/// <summary>That somebody is away.</summary>
[Table("absences")]
internal sealed class AbsenceRow
{
    [PrimaryKey(0), Column("tenant", CanBeNull = false)]
    public string Tenant { get; set; } = string.Empty;

    [PrimaryKey(1), Column("provider", CanBeNull = false)]
    public string Provider { get; set; } = string.Empty;

    [PrimaryKey(2), Column("id", CanBeNull = false)]
    public string Id { get; set; } = string.Empty;

    [Column("deputy_provider", CanBeNull = false)]
    public string DeputyProvider { get; set; } = string.Empty;

    [Column("deputy_id", CanBeNull = false)]
    public string DeputyId { get; set; } = string.Empty;

    [Column("from_at", CanBeNull = false)]
    public long FromAt { get; set; }

    [Column("until_at", CanBeNull = false)]
    public long UntilAt { get; set; }
}

/// <summary>What was changed about somebody.</summary>
[Table("people_log")]
internal sealed class PeopleLogRow
{
    [PrimaryKey(0), Column("id", CanBeNull = false)]
    public string Id { get; set; } = string.Empty;

    [Column("tenant", CanBeNull = false)]
    public string Tenant { get; set; } = string.Empty;

    [Column("at", CanBeNull = false)]
    public long At { get; set; }

    [Column("by_whom", CanBeNull = false)]
    public string By { get; set; } = string.Empty;

    [Column("what", CanBeNull = false)]
    public string What { get; set; } = string.Empty;

    [Column("person", CanBeNull = false)]
    public string Person { get; set; } = string.Empty;

    [Column("detail", CanBeNull = false)]
    public string Detail { get; set; } = string.Empty;
}

/// <summary>A key of the server.</summary>
[Table("server_keys")]
internal sealed class ServerKeyRow
{
    [PrimaryKey, Column("name", CanBeNull = false)]
    public string Name { get; set; } = string.Empty;

    [Column("xml", CanBeNull = false)]
    public string Xml { get; set; } = string.Empty;
}

/// <summary>What the caller sent.</summary>
[Table("task_content")]
internal sealed class ContentRow
{
    [PrimaryKey, Column("task", CanBeNull = false)]
    public string Task { get; set; } = string.Empty;

    [Column("content", CanBeNull = false)]
    public string Content { get; set; } = string.Empty;

    [Column("answer_to"), Nullable]
    public string? AnswerTo { get; set; }

    [Column("correlation_id"), Nullable]
    public string? CorrelationId { get; set; }
}

/// <summary>Somebody's part in a task.</summary>
[Table("task_people")]
internal sealed class TaskPersonRow
{
    /// <summary>A person who is asked by name and can still answer.</summary>
    public const int Asked = 0;

    /// <summary>A group that is asked.</summary>
    public const int AskedGroup = 1;

    /// <summary>A person whose place is taken: they answered, somebody did for them, or they gave it away. As a deputy they can still answer.</summary>
    public const int Out = 2;

    /// <summary>A person who answered, whether it still counts or not.</summary>
    public const int Answered = 3;

    /// <summary>A person whose answer counts. They can't answer again, for nobody.</summary>
    public const int Counts = 4;

    [PrimaryKey(0), Column("task", CanBeNull = false)]
    public string Task { get; set; } = string.Empty;

    [PrimaryKey(1), Column("role", CanBeNull = false)]
    public int Role { get; set; }

    [PrimaryKey(2), Column("provider", CanBeNull = false)]
    public string Provider { get; set; } = string.Empty;

    [PrimaryKey(3), Column("id", CanBeNull = false)]
    public string Id { get; set; } = string.Empty;
}

/// <summary>The caller's own name for a task.</summary>
[Table("task_keys")]
internal sealed class KeyRow
{
    [PrimaryKey(0), Column("tenant", CanBeNull = false)]
    public string Tenant { get; set; } = string.Empty;

    [PrimaryKey(1), Column("client", CanBeNull = false)]
    public string Client { get; set; } = string.Empty;

    [PrimaryKey(2), Column("key", CanBeNull = false)]
    public string Key { get; set; } = string.Empty;

    [Column("task", CanBeNull = false)]
    public string Task { get; set; } = string.Empty;

    [Column("fingerprint", CanBeNull = false)]
    public string Fingerprint { get; set; } = string.Empty;
}

/// <summary>A subject, to lock it.</summary>
[Table("subjects")]
internal sealed class SubjectRow
{
    [PrimaryKey(0), Column("tenant", CanBeNull = false)]
    public string Tenant { get; set; } = string.Empty;

    [PrimaryKey(1), Column("type", CanBeNull = false)]
    public string Type { get; set; } = string.Empty;

    [PrimaryKey(2), Column("subject", CanBeNull = false)]
    public string Subject { get; set; } = string.Empty;

    [Column("touched_at", CanBeNull = false)]
    public long TouchedAt { get; set; }
}

/// <summary>Something that has to be sent.</summary>
[Table("outbox")]
internal sealed class OutboxRow
{
    [PrimaryKey, Column("id", CanBeNull = false)]
    public string Id { get; set; } = string.Empty;

    [Column("tenant", CanBeNull = false)]
    public string Tenant { get; set; } = string.Empty;

    [Column("task", CanBeNull = false)]
    public string Task { get; set; } = string.Empty;

    [Column("kind", CanBeNull = false)]
    public string Kind { get; set; } = string.Empty;

    [Column("json", CanBeNull = false)]
    public string Json { get; set; } = string.Empty;

    [Column("created_at", CanBeNull = false)]
    public long CreatedAt { get; set; }

    [Column("next_at"), Nullable]
    public long? NextAt { get; set; }

    [Column("attempts", CanBeNull = false)]
    public int Attempts { get; set; }

    [Column("last_error"), Nullable]
    public string? LastError { get; set; }
}
