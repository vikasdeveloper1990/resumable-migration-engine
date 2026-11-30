using MigrationEngine;

// Resumable Migration Engine — CLI entry point.
// Commands: seed | migrate | sync | verify | status   (see SPEC.md / README.md)

var options = CliOptions.Parse(args);
if (options.Command is null)
{
    PrintUsage();
    return 1;
}

var sourcePath = Path.Combine(options.DataDirectory, "source.json");
var targetPath = Path.Combine(options.DataDirectory, "target.json");
var checkpoints = new CheckpointStore(options.DataDirectory);

switch (options.Command)
{
    case "seed":
    {
        var store = new FileItemStore(sourcePath);
        if (options.Mutate)
        {
            var current = await store.LoadAllAsync();
            if (current.Count == 0)
            {
                Console.WriteLine("Nothing to mutate — run `seed` first.");
                return 1;
            }
            foreach (var item in Seeder.Mutate(current))
                await store.UpsertAsync(item);
            Console.WriteLine($"Mutated source: 3 items edited, 2 items added ({current.Count + 2} total).");
        }
        else
        {
            if (File.Exists(sourcePath)) File.Delete(sourcePath);
            var fresh = new FileItemStore(sourcePath);
            foreach (var item in Seeder.Generate())
                await fresh.UpsertAsync(item);
            // A fresh seed is a new migration: reset checkpoint and watermark.
            await checkpoints.SaveAsync(new MigrationState());
            Console.WriteLine($"Seeded {Seeder.DefaultItemCount} fictional items into {sourcePath}.");
        }
        return 0;
    }

    case "migrate":
    case "sync":
    {
        var engine = BuildEngine();
        var summary = await engine.RunPassAsync(
            deltaOnly: options.Command == "sync",
            maxItems: options.MaxItems);
        Console.WriteLine(
            $"{summary.Mode} {(summary.Completed ? "complete" : "INTERRUPTED")}: " +
            $"examined {summary.Examined}, migrated {summary.Migrated}, skipped {summary.Skipped}, " +
            $"throttled {summary.ThrottleEvents} times, failed {summary.Failed}.");
        return summary.Failed == 0 ? 0 : 1;
    }

    case "verify":
    {
        var engine = BuildEngine();
        var result = await engine.VerifyAsync();
        Console.WriteLine($"Source items: {result.SourceCount}");
        Console.WriteLine($"Target items: {result.TargetCount}");
        Console.WriteLine($"Matched:      {result.Matched}");
        Console.WriteLine($"Missing:      {result.MissingIds.Count}");
        Console.WriteLine($"Mismatched:   {result.MismatchedIds.Count}");
        Console.WriteLine($"Unexpected:   {result.UnexpectedIds.Count}");
        Console.WriteLine(result.AllMatched
            ? "VERIFY OK — source and target match exactly."
            : "VERIFY FAILED — see counts above.");
        return result.AllMatched ? 0 : 1;
    }

    case "status":
    {
        var source = await new FileItemStore(sourcePath).LoadAllAsync();
        var target = await new FileItemStore(targetPath).LoadAllAsync();
        var state = await checkpoints.LoadAsync();
        Console.WriteLine($"Source items:     {source.Count}");
        Console.WriteLine($"Target items:     {target.Count}");
        Console.WriteLine($"Checkpointed IDs: {state.CompletedIds.Count}");
        Console.WriteLine($"Watermark:        {(state.WatermarkUtc == DateTimeOffset.MinValue ? "(none)" : state.WatermarkUtc.ToString("O"))}");
        Console.WriteLine($"Last run:         {(state.LastRunMode is null ? "(none)" : $"{state.LastRunMode} at {state.LastRunUtc:O} — migrated {state.LastRunMigrated}, skipped {state.LastRunSkipped}")}");
        return 0;
    }

    default:
        PrintUsage();
        return 1;
}

MigrationEngine.MigrationEngine BuildEngine()
{
    var source = new FileItemStore(sourcePath);
    var throttledTarget = new ThrottlingItemStore(new FileItemStore(targetPath), seed: options.Seed);
    var retry = new ThrottleRetryExecutor(new BackoffPolicy(), log: Console.WriteLine);
    return new MigrationEngine.MigrationEngine(source, throttledTarget, checkpoints, retry);
}

static void PrintUsage()
{
    Console.WriteLine("""
        Resumable Migration Engine

        Usage: MigrationEngine <command> [options]

        Commands:
          seed [--mutate]     Create the fictional source data (500 items).
                              --mutate edits 3 items and adds 2 instead.
          migrate             Full migration pass (resumable, idempotent).
          sync                Delta pass: only items changed since the watermark.
          verify              Compare source vs target (counts + content hashes).
          status              Show counts, checkpoint progress, and watermark.

        Options:
          --data <path>       Data folder (default: ./data)
          --max-items <n>     migrate only: stop after n writes (simulates a crash)
          --seed <n>          Seed for the throttling simulator (default: 42)
        """);
}

/// <summary>Minimal hand-rolled argument parsing — no packages, by design.</summary>
internal sealed class CliOptions
{
    public string? Command { get; private init; }
    public string DataDirectory { get; private init; } = "data";
    public bool Mutate { get; private init; }
    public int? MaxItems { get; private init; }
    public int Seed { get; private init; } = 42;

    public static CliOptions Parse(string[] args)
    {
        string? command = null;
        var data = "data";
        var mutate = false;
        int? maxItems = null;
        var seed = 42;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--data" when i + 1 < args.Length: data = args[++i]; break;
                case "--max-items" when i + 1 < args.Length: maxItems = int.Parse(args[++i]); break;
                case "--seed" when i + 1 < args.Length: seed = int.Parse(args[++i]); break;
                case "--mutate": mutate = true; break;
                default:
                    if (!args[i].StartsWith("--", StringComparison.Ordinal) && command is null)
                        command = args[i].ToLowerInvariant();
                    break;
            }
        }

        return new CliOptions { Command = command, DataDirectory = data, Mutate = mutate, MaxItems = maxItems, Seed = seed };
    }
}
