# SPEC — Resumable Migration Engine

## Goal

A .NET 8 console application that migrates items (fictional mailbox-style
messages) from a source store to a target store with the discipline a real
production migration needs: it can be interrupted and resumed, it is safe to
re-run, it survives a throttling target, it can sync only what changed, and it
can prove afterwards that source and target match.

Everything runs locally. Stores are JSON files under a data folder. There are
no cloud accounts, no external services, and no third-party packages in the
engine itself (System.Text.Json only), so the project restores and builds
offline.

## Domain model

`MigrationItem` — one fictional message:

| Field         | Meaning                                             |
|---------------|-----------------------------------------------------|
| `Id`          | Stable source identity, e.g. `msg-0001`             |
| `Subject`     | Message subject                                     |
| `Sender`      | Fictional sender address                            |
| `Body`        | Message body text                                   |
| `CreatedUtc`  | When the item was created in the source             |
| `ModifiedUtc` | When the item last changed in the source            |

An item's **content hash** is SHA-256 over a canonical string of
`Id | Subject | Sender | Body | CreatedUtc | ModifiedUtc`. The hash is the
single source of truth for "has this item changed?".

## Commands

| Command   | Behaviour                                                                 |
|-----------|---------------------------------------------------------------------------|
| `seed`    | (Re)create the source store with 500 deterministic fictional items. `--mutate` instead modifies 3 existing items and adds 2 new ones, all stamped later than any seeded item — a deterministic way to produce delta changes. |
| `migrate` | Full pass: move every source item that is not already up to date in the target. Resumable via checkpoint. `--max-items N` stops after N writes (simulates an interruption). |
| `sync`    | Delta pass: move only items whose `ModifiedUtc` is after the stored watermark. |
| `verify`  | Compare source vs target: counts plus per-item content hash. Exit code 0 when everything matches, 1 otherwise. |
| `status`  | Print source/target counts, checkpoint progress, watermark, last run.   |

Global option: `--data <path>` selects the data folder (default `./data`).

## Invariants

### 1. Idempotency

Running any pass any number of times converges to the same target state and
never duplicates or corrupts an item.

- Target writes are **upserts keyed by source `Id`**.
- Before writing, the engine compares the target's stored content hash with
  the source hash. Equal hash ⇒ skip (counted as *skipped*, not *migrated*).
- Therefore a re-run of a completed `migrate` reports **0 migrated**.

### 2. Checkpoint semantics

- After every batch of 10 successful writes (and at the end of a pass) the
  engine persists a checkpoint file containing the set of source IDs known to
  be fully written to the target.
- On startup a pass loads the checkpoint and skips those IDs without touching
  the target.
- A crash between a target write and the next checkpoint save is safe: the
  write was an idempotent upsert, and on resume the hash comparison recognises
  the item as already up to date. Checkpoint + hash check are deliberately
  redundant — either one alone is sufficient for correctness; together they
  make resume both correct *and* cheap.

### 3. Throttling policy

The simulated target store intermittently rejects writes with a
`ThrottledException` carrying a `RetryAfter` hint (this models HTTP 429 from
a real API such as Microsoft Graph).

- The engine retries the write; it never fails a pass because of throttling.
- Delay for attempt *n*: `max(RetryAfter, base × 2^n)` with base 100 ms,
  capped at 2 s, plus uniform jitter of ±25 %. Honouring `RetryAfter` as a
  floor matters: retrying earlier than the service asked is how clients get
  banned, not helped.
- After 10 failed attempts for a single item the engine gives up on that item,
  records it as failed, and continues with the rest; the run summary reports
  the failure and `verify` will catch the gap.
- Throttle events are counted and reported in the run summary — a migration
  you cannot observe is a migration you cannot operate.

### 4. Delta watermark

- The state file stores a **watermark**: the greatest `ModifiedUtc` examined
  by the last *completed* pass.
- `sync` examines only items with `ModifiedUtc > watermark`.
- The watermark advances **only when a pass completes**. An interrupted pass
  leaves the watermark untouched, so the next `sync` re-examines the same
  window — safe because of invariants 1 and 2.
- Known limitation (documented, not hidden): like every watermark scheme,
  this misses changes whose `ModifiedUtc` is older than the watermark
  (e.g. a clock-skewed writer stamping an old time). Production systems pair
  the watermark with a periodic full `verify` for exactly this reason.

### 5. Verification

`verify` loads both stores and compares:

- item counts,
- the set of IDs (missing in target / unexpected in target),
- the content hash of every item present in both.

It prints `matched / missing / mismatched / unexpected` counts and exits
non-zero if any count other than `matched` is non-zero.

## State files (under the data folder)

| File           | Contents                                                        |
|----------------|-----------------------------------------------------------------|
| `source.json`  | Array of source `MigrationItem`s                                |
| `target.json`  | Array of migrated items (the simulated target store)            |
| `state.json`   | Checkpoint (completed IDs), watermark, last-run summary         |

All state writes go to a temp file that is then moved over the real file, so
a crash mid-save cannot leave a torn JSON document behind.

## Determinism

Seed data is generated from fixed word lists and a fixed-seed PRNG, with
timestamps derived from a fixed base date — two `seed` runs produce identical
source stores. The throttling simulator is likewise seedable (`--seed`),
so smoke tests and demos are reproducible.
