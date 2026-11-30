using System.Text.Json;

namespace MigrationEngine;

/// <summary>
/// A store of migration items. The engine depends only on this interface —
/// it never knows whether it is talking to JSON files, an in-memory fake in
/// tests, or (in a production descendant) a real API.
/// </summary>
public interface IItemStore
{
    Task<IReadOnlyList<MigrationItem>> LoadAllAsync(CancellationToken ct = default);

    /// <summary>
    /// Idempotent upsert keyed by <see cref="MigrationItem.Id"/>: writing the
    /// same item twice leaves exactly one copy, unchanged. This is the write
    /// primitive that makes the whole engine safe to re-run.
    /// </summary>
    Task UpsertAsync(MigrationItem item, CancellationToken ct = default);
}

/// <summary>JSON-file helpers shared by the file-backed stores.</summary>
internal static class JsonFile
{
    public static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>
    /// Write via a temp file then move over the destination, so a crash
    /// mid-save can never leave a torn JSON document behind.
    /// </summary>
    public static async Task WriteAtomicAsync<T>(string path, T value, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        await using (var stream = File.Create(tmp))
        {
            await JsonSerializer.SerializeAsync(stream, value, Options, ct);
        }
        File.Move(tmp, path, overwrite: true);
    }

    public static async Task<T?> ReadAsync<T>(string path, CancellationToken ct) where T : class
    {
        if (!File.Exists(path)) return null;
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(stream, Options, ct);
    }
}

/// <summary>A store persisted as a single JSON array file (source.json / target.json).</summary>
public sealed class FileItemStore : IItemStore
{
    private readonly string _path;
    private Dictionary<string, MigrationItem>? _cache;

    public FileItemStore(string path) => _path = path;

    public async Task<IReadOnlyList<MigrationItem>> LoadAllAsync(CancellationToken ct = default)
    {
        var cache = await EnsureLoadedAsync(ct);
        return cache.Values.OrderBy(i => i.Id, StringComparer.Ordinal).ToList();
    }

    public async Task UpsertAsync(MigrationItem item, CancellationToken ct = default)
    {
        var cache = await EnsureLoadedAsync(ct);
        cache[item.Id] = item;
        await JsonFile.WriteAtomicAsync(_path, cache.Values.OrderBy(i => i.Id, StringComparer.Ordinal).ToList(), ct);
    }

    private async Task<Dictionary<string, MigrationItem>> EnsureLoadedAsync(CancellationToken ct)
    {
        if (_cache is not null) return _cache;
        var items = await JsonFile.ReadAsync<List<MigrationItem>>(_path, ct) ?? new List<MigrationItem>();
        _cache = items.ToDictionary(i => i.Id, StringComparer.Ordinal);
        return _cache;
    }
}

/// <summary>Loads and saves <see cref="MigrationState"/> (checkpoint + watermark).</summary>
public sealed class CheckpointStore
{
    private readonly string _path;

    public CheckpointStore(string dataDirectory) => _path = Path.Combine(dataDirectory, "state.json");

    public async Task<MigrationState> LoadAsync(CancellationToken ct = default) =>
        await JsonFile.ReadAsync<MigrationState>(_path, ct) ?? new MigrationState();

    public Task SaveAsync(MigrationState state, CancellationToken ct = default) =>
        JsonFile.WriteAtomicAsync(_path, state, ct);
}

/// <summary>
/// Raised by a target store when it is throttling the caller — the local
/// analogue of an HTTP 429. Carries the service's Retry-After hint, which the
/// backoff policy treats as a floor for the next delay.
/// </summary>
public sealed class ThrottledException : Exception
{
    public ThrottledException(TimeSpan retryAfter)
        : base($"Throttled by target store; retry after {retryAfter.TotalMilliseconds:0} ms.") =>
        RetryAfter = retryAfter;

    public TimeSpan RetryAfter { get; }
}

/// <summary>
/// Decorator over a real target store that intermittently rejects writes with
/// <see cref="ThrottledException"/>, simulating a rate-limited API (the way
/// Microsoft Graph throttles mailbox migrations). Deterministic: driven by a
/// seeded PRNG, so demos and smoke tests are reproducible. In production this
/// class would not exist — the real API does the throttling for you.
/// </summary>
public sealed class ThrottlingItemStore : IItemStore
{
    private readonly IItemStore _inner;
    private readonly Random _random;
    private readonly double _throttleProbability;

    public ThrottlingItemStore(IItemStore inner, int seed, double throttleProbability = 0.25)
    {
        _inner = inner;
        _random = new Random(seed);
        _throttleProbability = throttleProbability;
    }

    /// <summary>Total number of throttled write attempts observed.</summary>
    public int ThrottleEvents { get; private set; }

    public Task<IReadOnlyList<MigrationItem>> LoadAllAsync(CancellationToken ct = default) =>
        _inner.LoadAllAsync(ct);

    public Task UpsertAsync(MigrationItem item, CancellationToken ct = default)
    {
        if (_random.NextDouble() < _throttleProbability)
        {
            ThrottleEvents++;
            // Retry-After hints from real services vary; simulate 100–400 ms
            // (scaled down from real-world seconds so demos stay fast).
            throw new ThrottledException(TimeSpan.FromMilliseconds(100 + _random.Next(0, 300)));
        }
        return _inner.UpsertAsync(item, ct);
    }
}
