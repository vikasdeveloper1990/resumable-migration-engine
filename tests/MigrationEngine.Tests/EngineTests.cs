namespace MigrationEngine.Tests;

/// <summary>
/// Engine invariant tests (SPEC.md): idempotency, checkpoint resume, delta
/// watermark, throttling survival, and verify. Stores are in-memory fakes;
/// the retry delayer never actually sleeps, so the suite stays fast.
/// </summary>
public class EngineTests : IDisposable
{
    private readonly string _stateDir = Path.Combine(Path.GetTempPath(), "mig-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_stateDir)) Directory.Delete(_stateDir, recursive: true);
    }

    private sealed class InMemoryStore : IItemStore
    {
        private readonly Dictionary<string, MigrationItem> _items = new(StringComparer.Ordinal);

        public InMemoryStore(IEnumerable<MigrationItem>? seed = null)
        {
            if (seed is not null)
                foreach (var item in seed) _items[item.Id] = item;
        }

        public Task<IReadOnlyList<MigrationItem>> LoadAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MigrationItem>>(_items.Values.OrderBy(i => i.Id, StringComparer.Ordinal).ToList());

        public Task UpsertAsync(MigrationItem item, CancellationToken ct = default)
        {
            _items[item.Id] = item;
            return Task.CompletedTask;
        }
    }

    /// <summary>Target that throttles the first N write attempts, then behaves.</summary>
    private sealed class FlakyStore : IItemStore
    {
        private readonly InMemoryStore _inner = new();
        private int _throttlesRemaining;

        public FlakyStore(int throttles) => _throttlesRemaining = throttles;

        public Task<IReadOnlyList<MigrationItem>> LoadAllAsync(CancellationToken ct = default) => _inner.LoadAllAsync(ct);

        public Task UpsertAsync(MigrationItem item, CancellationToken ct = default)
        {
            if (_throttlesRemaining > 0)
            {
                _throttlesRemaining--;
                throw new ThrottledException(TimeSpan.FromMilliseconds(50));
            }
            return _inner.UpsertAsync(item, ct);
        }
    }

    private MigrationEngine BuildEngine(IItemStore source, IItemStore target, BackoffPolicy? policy = null)
    {
        var retry = new ThrottleRetryExecutor(
            policy ?? new BackoffPolicy(),
            delayer: (_, _) => Task.CompletedTask,
            log: null);
        return new MigrationEngine(source, target, new CheckpointStore(_stateDir), retry, log: null);
    }

    [Fact]
    public async Task FullPass_MigratesEverything_AndVerifyMatches()
    {
        var items = Seeder.Generate(50);
        var target = new InMemoryStore();
        var engine = BuildEngine(new InMemoryStore(items), target);

        var summary = await engine.RunPassAsync(deltaOnly: false);

        Assert.True(summary.Completed);
        Assert.Equal(50, summary.Migrated);
        Assert.Equal(0, summary.Failed);
        var verify = await engine.VerifyAsync();
        Assert.True(verify.AllMatched);
        Assert.Equal(50, verify.Matched);
    }

    [Fact]
    public async Task SecondPass_IsACompleteNoOp()
    {
        var items = Seeder.Generate(50);
        var engine = BuildEngine(new InMemoryStore(items), new InMemoryStore());

        await engine.RunPassAsync(deltaOnly: false);
        var second = await engine.RunPassAsync(deltaOnly: false);

        Assert.Equal(0, second.Migrated);
        Assert.Equal(50, second.Skipped);
    }

    [Fact]
    public async Task InterruptedPass_ResumesWithoutRedoingWork()
    {
        var items = Seeder.Generate(50);
        var target = new InMemoryStore();
        var engine = BuildEngine(new InMemoryStore(items), target);

        var first = await engine.RunPassAsync(deltaOnly: false, maxItems: 20);
        Assert.False(first.Completed);
        Assert.Equal(20, first.Migrated);
        Assert.Equal(20, (await target.LoadAllAsync()).Count);

        var resumed = await engine.RunPassAsync(deltaOnly: false);
        Assert.True(resumed.Completed);
        Assert.Equal(30, resumed.Migrated); // only the remaining items were written
        Assert.Equal(20, resumed.Skipped);
        Assert.True((await engine.VerifyAsync()).AllMatched);
    }

    [Fact]
    public async Task InterruptedPass_DoesNotAdvanceWatermark_CompletedPassDoes()
    {
        var items = Seeder.Generate(50);
        var engine = BuildEngine(new InMemoryStore(items), new InMemoryStore());
        var checkpoints = new CheckpointStore(_stateDir);

        await engine.RunPassAsync(deltaOnly: false, maxItems: 10);
        Assert.Equal(DateTimeOffset.MinValue, (await checkpoints.LoadAsync()).WatermarkUtc);

        await engine.RunPassAsync(deltaOnly: false);
        Assert.Equal(items.Max(i => i.ModifiedUtc), (await checkpoints.LoadAsync()).WatermarkUtc);
    }

    [Fact]
    public async Task DeltaSync_MovesOnlyChangedItems()
    {
        var items = Seeder.Generate(50);
        var source = new InMemoryStore(items);
        var engine = BuildEngine(source, new InMemoryStore());
        await engine.RunPassAsync(deltaOnly: false);

        // Two edits + one addition, all stamped after the watermark.
        var later = items.Max(i => i.ModifiedUtc).AddDays(1);
        await source.UpsertAsync(items[0] with { Body = "edited", ModifiedUtc = later });
        await source.UpsertAsync(items[1] with { Body = "edited too", ModifiedUtc = later.AddHours(1) });
        await source.UpsertAsync(new MigrationItem("msg-0051", "New", "a@b.example", "new item", later, later));

        var delta = await engine.RunPassAsync(deltaOnly: true);
        Assert.Equal(3, delta.Examined);
        Assert.Equal(3, delta.Migrated);
        Assert.True((await engine.VerifyAsync()).AllMatched);
    }

    [Fact]
    public async Task ThrottledTarget_EngineRetriesAndCompletes()
    {
        var items = Seeder.Generate(20);
        // 8 consecutive throttles stay inside the per-item retry budget (10),
        // so the first item survives on retries and the pass completes.
        var engine = BuildEngine(new InMemoryStore(items), new FlakyStore(throttles: 8));

        var summary = await engine.RunPassAsync(deltaOnly: false);

        Assert.True(summary.Completed);
        Assert.Equal(20, summary.Migrated);
        Assert.True(summary.ThrottleEvents > 0);
        Assert.True((await engine.VerifyAsync()).AllMatched);
    }

    [Fact]
    public async Task PermanentlyThrottledItem_IsRecordedFailed_AndVerifyCatchesIt()
    {
        var items = Seeder.Generate(5);
        var engine = BuildEngine(
            new InMemoryStore(items),
            new FlakyStore(throttles: int.MaxValue),
            new BackoffPolicy { MaxAttempts = 3 });

        var summary = await engine.RunPassAsync(deltaOnly: false);

        Assert.Equal(5, summary.Failed);
        Assert.Equal(0, summary.Migrated);
        var verify = await engine.VerifyAsync();
        Assert.False(verify.AllMatched);
        Assert.Equal(5, verify.MissingIds.Count);
    }
}
