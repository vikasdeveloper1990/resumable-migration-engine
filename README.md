# Resumable Migration Engine

A .NET 8 console application that migrates fictional mailbox-style messages
from a source store to a target store — built to demonstrate the discipline a
real production migration needs:

- **Checkpointing** — interrupt a run at any point; the next run resumes
  where it stopped instead of starting over.
- **Idempotency** — re-running a completed migration is a no-op. Safe to run
  any number of times, in any order, after any failure.
- **Throttling with backoff** — the target intermittently rejects writes
  (simulated HTTP 429); the engine backs off exponentially with jitter,
  honouring the service's Retry-After hint, instead of failing or hammering.
- **Delta sync** — after the full pass, a watermark-based sync moves only
  what changed.
- **Verification** — a `verify` command compares source and target by count
  and per-item SHA-256 content hash, and proves the migration is complete.

Everything runs locally against JSON file stores. The engine references
**zero NuGet packages** (BCL only), so it restores and builds offline.

The full design — invariants, checkpoint semantics, watermark rules,
throttling policy — is written down in [`SPEC.md`](SPEC.md), and the rules
used while building it with an AI agent are in [`CLAUDE.md`](CLAUDE.md).

## Architecture

```mermaid
flowchart LR
    Seed[Seeder<br/>500 fictional items] --> Src[(source.json)]
    Src --> Engine[MigrationEngine]
    Engine -->|checkpoint skip +<br/>content-hash compare| Engine
    Engine -->|upsert via retry executor| Throttle[ThrottlingItemStore<br/>simulated 429s]
    Throttle --> Tgt[(target.json)]
    Engine -.->|batch saves| CP[(state.json<br/>checkpoint + watermark)]
    Engine --> Verify[Verify<br/>counts + SHA-256 per item]
```

```
src/MigrationEngine/
  Program.cs       CLI: seed | migrate | sync | verify | status
  Engine.cs        Pass logic: checkpoint skip, hash compare, batched
                   checkpoint saves, watermark advance on completion only
  Stores.cs        IItemStore, JSON file stores, checkpoint store, and the
                   throttling target simulator (seeded, reproducible)
  Backoff.cs       Exponential backoff + jitter; RetryAfter as a floor
  ContentHash.cs   SHA-256 over a canonical rendering of each item
  Seeder.cs        Deterministic fictional data (fixed seed, fixed dates)
  Models.cs        MigrationItem, MigrationState, run/verify results
tests/MigrationEngine.Tests/
  EngineTests.cs         The invariants, as tests (see below)
  HashAndBackoffTests.cs Hash sensitivity; backoff growth, floor, and cap
```

## Quick start

```bash
dotnet build
dotnet run --project src/MigrationEngine -- seed
dotnet run --project src/MigrationEngine -- migrate   # watch it absorb 429s
dotnet run --project src/MigrationEngine -- migrate   # 0 migrated — idempotent
dotnet run --project src/MigrationEngine -- verify    # VERIFY OK
```

Interrupt and resume:

```bash
dotnet run --project src/MigrationEngine -- migrate --max-items 100   # "crash"
dotnet run --project src/MigrationEngine -- status                    # 100 checkpointed
dotnet run --project src/MigrationEngine -- migrate                   # resumes, does the other 400
```

Delta sync:

```bash
dotnet run --project src/MigrationEngine -- seed --mutate   # 3 edits + 2 new items upstream
dotnet run --project src/MigrationEngine -- sync            # moves exactly those 5
dotnet run --project src/MigrationEngine -- verify          # 502 / 502 matched
```

Use `--data <path>` to point at a different data folder (default `./data`,
which is git-ignored — seed data is generated, never committed).

## The five design decisions

**1. Idempotency keys: source ID + content hash.**
Target writes are upserts keyed by the source `Id`. Before writing, the
engine compares SHA-256 content hashes; equal hash ⇒ skip. Identity says
*which* item, the hash says *whether it changed*. Neither alone is enough:
ID-only can't detect edits, hash-only can't detect deletions or address a
specific item.

**2. Checkpoint after the write, never before.**
An item enters the checkpoint only after its target write succeeds. The
reverse order is a silent data-loss bug: crash between the two and the
checkpoint claims work the target never received. Checkpointing is also
batched (every 10 writes) — durability is traded against write overhead
deliberately, and the hash check (decision 1) makes even a stale checkpoint
safe, just slightly less cheap.

**3. RetryAfter is a floor, and jitter is load-bearing.**
Delay = `max(RetryAfter, 100 ms × 2^attempt)`, capped at 2 s, ±25 % jitter.
Retrying *before* RetryAfter is how clients get throttled harder. Jitter
exists because every worker throttled at the same instant would otherwise
retry at the same instant — a self-inflicted thundering herd.

**4. The watermark advances only on a completed pass.**
`sync` examines items with `ModifiedUtc > watermark`. If a pass is
interrupted, the watermark stays put and the next pass re-examines the same
window. That wastes a little work and loses nothing — the correct direction
for a migration to err. Advancing eagerly would silently skip items.

**5. Verification is a separate command, not a log line.**
"0 errors during the run" is not proof of a correct migration. `verify`
independently reloads both stores and compares counts, ID sets, and every
content hash, exiting non-zero on any gap — so it can gate a cutover in CI
or a runbook.

## Honest limitations

- **Single-threaded.** Real migrations parallelise with partitioning
  (e.g. by mailbox or by ID range), which multiplies throughput *and* the
  throttling pressure. The retry/checkpoint design here is the per-partition
  story; a parallel version would shard the checkpoint by partition.
- **Watermark delta sync can miss back-dated changes** — an item whose
  `ModifiedUtc` is older than the watermark (clock skew, restored backup)
  is invisible to `sync`. This is inherent to watermark schemes; production
  systems pair delta sync with periodic full verification, which is exactly
  why `verify` exists here.
- **The throttling target is simulated.** Delays are scaled down (hundreds
  of ms, not seconds) so demos stay fast, and the 429 pattern comes from a
  seeded PRNG rather than a real service's behaviour. The backoff policy
  itself is written the way it would be against Microsoft Graph or Exchange.
- **Whole-store JSON files** keep the code small and inspectable; a real
  target would page and stream. Nothing in the engine depends on the file
  format — stores sit behind `IItemStore`.
- **Test execution note:** the test project is a standard xUnit project and
  runs with `dotnet test` on a normal machine. In the locked-down sandbox
  this repo was built in, the sandbox's egress proxy intercepts the vstest
  loopback channel, so the suite was executed there with the xUnit console
  runner instead — 14/14 passing. Same tests, same assertions.

## Built with an AI agent (Claude Code)

This project was built with an AI coding agent (Claude Code) driving, and a
human setting the requirements and reviewing the invariants. The workflow
was deliberately the one described in [`CLAUDE.md`](CLAUDE.md), because
"the agent wrote some code" is not an engineering process — this is:

1. **Spec first.** [`SPEC.md`](SPEC.md) — goal, domain model, commands, and
   the five invariants — was written and agreed *before* any code. The
   invariants are the contract; the code is an implementation of them.
2. **Guardrails in the repo.** `CLAUDE.md` pins the non-negotiables for any
   agent session: 0 errors / 0 warnings build gate, tests after every engine
   change, zero NuGet packages in the engine, no real-world data, seeded
   determinism, and "never weaken an invariant without updating SPEC.md in
   the same change."
3. **Small increments, gated.** Models + hashing → stores → backoff +
   engine → CLI → tests, building after each step. No step started until
   the previous one compiled clean.
4. **Tests written against the spec, not the code.** Each invariant in
   SPEC.md has a corresponding test: second run is a no-op, interrupted run
   resumes without redoing work, interrupted run does *not* advance the
   watermark, delta moves only changes, throttled target still completes,
   permanently throttled item is reported and caught by `verify`.
5. **Review where it matters, and corrections happened.** One real example
   from this build: a test initially fed the engine more consecutive
   throttles than the retry budget allows and then asserted success — the
   *test's* expectation was wrong, and it was fixed to model throttling
   within budget (with the over-budget behaviour covered by its own
   failure test). And the checkpoint ordering in decision 2 — record
   progress only *after* the write succeeds — was settled in SPEC.md
   before any engine code existed, precisely because it's the kind of
   detail an agent (or a human) gets subtly wrong when writing code
   first and thinking later.
6. **End-to-end smoke test as the definition of done** — the exact command
   sequence in `CLAUDE.md`, with expected counts (500 → interrupt at 100 →
   resume 400 → re-run 0 → delta exactly 5 → verify 502/502).

## Tests

```bash
dotnet test        # 14 tests: hash, backoff, and every engine invariant
```

## License

MIT — see [`LICENSE`](LICENSE).
