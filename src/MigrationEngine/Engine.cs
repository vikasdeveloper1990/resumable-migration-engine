namespace MigrationEngine;

/// <summary>
/// The migration engine. One pass (full or delta) works like this:
///
///   1. Load the checkpoint. IDs in it are skipped without touching the
///      target — that is what makes an interrupted run cheap to resume.
///   2. For each candidate item, compare its content hash with the target's.
///      Equal ⇒ skip. This is the idempotency net underneath the checkpoint:
///      even with the checkpoint file deleted, a re-run writes nothing.
///   3. Write through the throttling store via the retry executor. A write
///      that exhausts its retries is recorded as failed; the pass continues.
///   4. Persist the checkpoint after every batch of successful writes.
///   5. Only when the pass completes: advance the delta watermark to the
///      greatest ModifiedUtc examined, and record the run summary.
///
/// Invariant: an item is added to the checkpoint only AFTER its target write
/// has succeeded. The reverse order would be a data-loss bug — a crash would
/// leave the checkpoint claiming work the target never received.
/// </summary>
public sealed class MigrationEngine
{
    private const int CheckpointBatchSize = 10;

    private readonly IItemStore _source;
    private readonly IItemStore _target;
    private readonly CheckpointStore _checkpoints;
    private readonly ThrottleRetryExecutor _retry;
    private readonly Action<string> _log;

    public MigrationEngine(
        IItemStore source,
        IItemStore target,
        CheckpointStore checkpoints,
        ThrottleRetryExecutor retry,
        Action<string>? log = null)
    {
        _source = source;
        _target = target;
        _checkpoints = checkpoints;
        _retry = retry;
        _log = log ?? Console.WriteLine;
    }

    /// <param name="deltaOnly">
    /// true = sync pass (only items modified after the watermark);
    /// false = full migrate pass (every source item is a candidate).
    /// </param>
    /// <param name="maxItems">
    /// Stop after this many successful writes — used to simulate an
    /// interruption and demonstrate resume. Null = run to completion.
    /// </param>
    public async Task<RunSummary> RunPassAsync(bool deltaOnly, int? maxItems = null, CancellationToken ct = default)
    {
        var state = await _checkpoints.LoadAsync(ct);
        var sourceItems = await _source.LoadAllAsync(ct);
        var targetById = (await _target.LoadAllAsync(ct)).ToDictionary(i => i.Id, StringComparer.Ordinal);

        var candidates = deltaOnly
            ? sourceItems.Where(i => i.ModifiedUtc > state.WatermarkUtc).ToList()
            : sourceItems;

        var summary = new RunSummary { Mode = deltaOnly ? "sync" : "migrate" };
        var maxModifiedSeen = state.WatermarkUtc;
        var writesSinceCheckpoint = 0;

        foreach (var item in candidates)
        {
            ct.ThrowIfCancellationRequested();
            summary.Examined++;
            if (item.ModifiedUtc > maxModifiedSeen) maxModifiedSeen = item.ModifiedUtc;

            // Resume fast-path: a previous pass already confirmed this item.
            if (state.CompletedIds.Contains(item.Id) &&
                targetById.TryGetValue(item.Id, out var checkpointed) &&
                ContentHash.Compute(checkpointed) == ContentHash.Compute(item))
            {
                summary.Skipped++;
                continue;
            }

            // Idempotency net: target already holds exactly this content.
            if (targetById.TryGetValue(item.Id, out var existing) &&
                ContentHash.Compute(existing) == ContentHash.Compute(item))
            {
                state.CompletedIds.Add(item.Id);
                summary.Skipped++;
                continue;
            }

            var written = await _retry.TryExecuteAsync(() => _target.UpsertAsync(item, ct), item.Id, ct);
            if (!written)
            {
                summary.Failed++;
                summary.FailedIds.Add(item.Id);
                continue;
            }

            targetById[item.Id] = item;
            state.CompletedIds.Add(item.Id);
            summary.Migrated++;

            if (++writesSinceCheckpoint >= CheckpointBatchSize)
            {
                await _checkpoints.SaveAsync(state, ct);
                writesSinceCheckpoint = 0;
            }

            if (maxItems is not null && summary.Migrated >= maxItems.Value)
            {
                await _checkpoints.SaveAsync(state, ct);
                _log($"Interrupted after {summary.Migrated} writes (checkpoint saved; watermark NOT advanced).");
                summary.ThrottleEvents = _retry.ThrottleEvents;
                return summary;
            }
        }

        // Pass completed: only now may the watermark advance and the run be
        // recorded. An interrupted pass leaves both untouched, so the next
        // pass re-examines the same window — safe, per the invariants.
        summary.Completed = true;
        summary.ThrottleEvents = _retry.ThrottleEvents;
        state.WatermarkUtc = maxModifiedSeen;
        state.LastRunMode = summary.Mode;
        state.LastRunUtc = DateTimeOffset.UtcNow;
        state.LastRunMigrated = summary.Migrated;
        state.LastRunSkipped = summary.Skipped;
        await _checkpoints.SaveAsync(state, ct);
        return summary;
    }

    /// <summary>Compares source and target by count, ID set, and content hash.</summary>
    public async Task<VerifyResult> VerifyAsync(CancellationToken ct = default)
    {
        var source = await _source.LoadAllAsync(ct);
        var target = await _target.LoadAllAsync(ct);
        var targetById = target.ToDictionary(i => i.Id, StringComparer.Ordinal);
        var result = new VerifyResult { SourceCount = source.Count, TargetCount = target.Count };

        foreach (var item in source)
        {
            if (!targetById.TryGetValue(item.Id, out var migrated))
                result.MissingIds.Add(item.Id);
            else if (ContentHash.Compute(migrated) != ContentHash.Compute(item))
                result.MismatchedIds.Add(item.Id);
            else
                result.Matched++;
        }

        var sourceIds = source.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        result.UnexpectedIds.AddRange(target.Where(t => !sourceIds.Contains(t.Id)).Select(t => t.Id));
        return result;
    }
}
