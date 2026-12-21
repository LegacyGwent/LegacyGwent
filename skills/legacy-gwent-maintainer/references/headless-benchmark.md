# Offline BO3 benchmark

Last verified: 2026-12-21

## Running the benchmark

Use a clean DIY-AI checkout. A sparse solution build needs
`src/Cynthia.Card.Unity/src/Cynthia.Unity.Card/Assets/Script/GlobalUI` because
Server.Tests links ClientMessagesReaderService.cs. No Unity build is required.

```powershell
dotnet build src/Cynthia.Card/Cynthia.Card.sln -c Release
dotnet test src/Cynthia.Card/test/Cynthia.Card.Gameplay.Tests -c Release --no-build
dotnet run --project src/Cynthia.Card/test/Cynthia.Card.Headless -c Release --no-build -- --games 1000 --tables 256 --seed 20261221
```

The last command prints JSON and creates a fresh `work/headless-*` directory.
Use `--out <new-directory>` for a named run. The CLI uses synthetic standard
decks, one shared read-only card data service and the in-process
`GwentServerGame`. It starts no web host or database. Existing constructors
leave HeadlessFastMode off. The two explicit offline factories enable it. Preserve the
state changes in ShowCardMove, draw, round cleanup, mulligan, and CreateCard
when skipping UI calls.

- `summary.json` requires at least 1,000 requested games, all naturally settled,
  peak in-flight games at least 256, and 3,000 decisions/s to set gate true.
  In-flight includes games queued on the thread pool. Actual compute follows
  CPU capacity.
- Timed work includes sampling, validation, construction, play and settlement.
  The stopwatch excludes process start, shared cache initialization, and final
  report serialization. A single legal choice skips the sampler. Each actual
  pick including placement or sequential multi-selection counts once. Only
  successful matches contribute to throughput. Hourly rates are extrapolated.
- `matches.jsonl` contains completed games sorted by seed, with choice counts
  in Mulligan/Turn/Row/Place/Menu order, scores, sampled indices and play attempts.
  `Plays` freezes IDs at BeforeUnitPlay and BeforeSpecialPlay. This includes
  countered and concealed plays and excludes summon-only and game-start effects.
  For example, Magic Lamp discards itself during OnGameStart. HistoryList stores
  mutable objects and cannot measure this coverage.
- `failures.jsonl` records the seed, decks, error and available actions. Replay
  one match with `--games 1 --tables 1 --seed <seed>` on the same build/runtime.
  Defaults are `--max-steps 300` including forced selections and
  `--timeout-ms 30000` per game. An event/task budget also bounds chained
  effects. A timeout stops admission and cancels cooperatively. Exit 1 indicates
  failures, exit 2 a failed full-size gate. Smaller diagnostic runs set gate
  false and can exit 0. Never backfill failed games.

## Parallel and nested effects

- Symptom — Identical seeds can diverge under concurrency, or a nested play
  consumes an outer pending card and eventually indexes an empty Stay list.
- Cause — Two shuffle sites used ambient randomness, Imperial Golem shared a
  last-target reference across games, and the search count can outlive its
  targets. Renew can select the auction's non-resurrectable Goddess of Justice.
  Feign Death can kill a five-power Soldier with its queued five damage.
  Albastra can also dereference a missing wing when a row fills.
- Fix — Simulations isolate randomness and reveal state. Each play snapshots
  pre-existing pending objects and spends only its own surviving additions.
  Armor applies only to wings created successfully. `shortfalls` counts
  unavailable creations or pending plays by source card. Review these counts
  even when a match settles. These safeguards are confined to simulations.
- Prevention — Check physical zone membership after queued effects settle.
  Preserve legal five-power targets and the server's actual menu choices.
  Existing production edge behavior needs a separate authorized change.
- Verification — Run HeadlessFastModeTests and compare serial and parallel
  records excluding Milliseconds. The first 1,000 seeds above exercise full-row
  Albastra (20261293), Feign Death (20261380) and Renew (20261491, 20261520).
  Preserve the generator and runtime when reproducing those cases.
