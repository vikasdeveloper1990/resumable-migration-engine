# CLAUDE.md — project rules for AI-assisted work on this repo

These are the working rules for any AI agent (and any human) changing this
codebase. They exist so the project's guarantees survive edits.

## The invariants are the product

`SPEC.md` defines five invariants: idempotent upserts, checkpoint semantics,
the throttling/backoff policy, the delta watermark, and hash verification.
**Never merge a change that weakens an invariant without updating SPEC.md in
the same change and calling the change out explicitly.** If a requested change
conflicts with an invariant, stop and say so instead of quietly complying.

## Build and test gates

- After every change: `dotnet build` must finish with **0 errors and
  0 warnings**. Fix warnings; do not suppress them.
- After every change to engine logic: `dotnet test` must pass.
- Before calling anything "done", run the end-to-end smoke test:

  ```bash
  dotnet run --project src/MigrationEngine -- --data /tmp/mig-smoke seed
  dotnet run --project src/MigrationEngine -- --data /tmp/mig-smoke migrate   # 500 migrated
  dotnet run --project src/MigrationEngine -- --data /tmp/mig-smoke migrate   # 0 migrated (idempotent)
  dotnet run --project src/MigrationEngine -- --data /tmp/mig-smoke seed --mutate
  dotnet run --project src/MigrationEngine -- --data /tmp/mig-smoke sync      # exactly 5 migrated
  dotnet run --project src/MigrationEngine -- --data /tmp/mig-smoke verify    # all matched, exit 0
  ```

  If a count differs from the comment, the change is not done.

## Hard constraints

- **No external services, no cloud SDKs.** The engine project references
  **zero** NuGet packages — BCL only (`System.Text.Json`, `System.Security.Cryptography`).
  Do not add a package to `src/MigrationEngine` without a written reason in
  the PR/change description. (The test project may use xUnit.)
- **No employer or real-world data.** All seed content is fictional, generated
  from word lists in `Seeder.cs`. Never paste in real messages, names, or
  addresses.
- **Determinism is a feature.** Seed data and the throttling simulator are
  seeded PRNGs. Do not introduce `DateTime.UtcNow` or unseeded `Random` into
  seed/throttle paths — it breaks reproducible smoke tests. (Wall-clock time
  is fine in run *summaries*.)
- State files are written via temp-file-then-move. Keep that pattern for any
  new persisted state.

## Style

- Small, single-purpose diffs. Prefer changing one file for one reason.
- Naming: stores are `IItemStore` implementations; the engine never knows it
  is talking to files — keep file I/O inside the store classes.
- Async all the way in the engine; the retry delay must go through the
  injectable delayer delegate so tests never actually sleep.
- Comments explain *why* (especially around the checkpoint/hash redundancy
  and the watermark), not *what*.

## When in doubt

Re-read `SPEC.md`. If the spec and the code disagree, treat it as a bug in
one of them and surface it — do not silently pick one.
