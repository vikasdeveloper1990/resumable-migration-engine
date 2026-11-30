namespace MigrationEngine;

/// <summary>
/// One fictional mailbox-style message. The unit of migration.
/// Identity is <see cref="Id"/>; "has it changed?" is answered by content hash
/// (see <see cref="ContentHash"/>), never by timestamps alone.
/// </summary>
public sealed record MigrationItem(
    string Id,
    string Subject,
    string Sender,
    string Body,
    DateTimeOffset CreatedUtc,
    DateTimeOffset ModifiedUtc);

/// <summary>
/// Persisted engine state: the checkpoint (IDs known to be fully written to
/// the target), the delta watermark, and a summary of the last run.
/// Stored as JSON in state.json; written via temp-file-then-move.
/// </summary>
public sealed class MigrationState
{
    /// <summary>Source IDs confirmed present and current in the target.</summary>
    public HashSet<string> CompletedIds { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Greatest ModifiedUtc examined by the last COMPLETED pass.
    /// Delta sync only looks at items modified after this instant.
    /// Never advances on an interrupted pass (see SPEC.md, invariant 4).
    /// </summary>
    public DateTimeOffset WatermarkUtc { get; set; } = DateTimeOffset.MinValue;

    public string? LastRunMode { get; set; }
    public DateTimeOffset? LastRunUtc { get; set; }
    public int LastRunMigrated { get; set; }
    public int LastRunSkipped { get; set; }
}

/// <summary>Counters produced by one migrate/sync pass.</summary>
public sealed class RunSummary
{
    public required string Mode { get; init; }
    public int Examined { get; set; }
    public int Migrated { get; set; }
    public int Skipped { get; set; }
    public int ThrottleEvents { get; set; }
    public int Failed { get; set; }
    public List<string> FailedIds { get; } = new();
    public bool Completed { get; set; }
}

/// <summary>Result of comparing source and target in the verify command.</summary>
public sealed class VerifyResult
{
    public int SourceCount { get; set; }
    public int TargetCount { get; set; }
    public int Matched { get; set; }
    public List<string> MissingIds { get; } = new();
    public List<string> MismatchedIds { get; } = new();
    public List<string> UnexpectedIds { get; } = new();

    public bool AllMatched =>
        MissingIds.Count == 0 && MismatchedIds.Count == 0 && UnexpectedIds.Count == 0;
}
