# Offline entity policy and blind BO3 evaluation

Last verified: 2026-12-21

## Reproduction

Run from the DIY-AI repository root on Windows with .NET 10, a CUDA-enabled
PyTorch environment, NumPy, NVML and a BF16-capable NVIDIA GPU. The verified
environment used Torch 2.12.0+cu130 and NumPy 2.4.6. Set each output to a fresh
directory outside the repository. No service, account or database is needed.

```powershell
dotnet build src/Cynthia.Card/Cynthia.Card.sln -c Release
dotnet test src/Cynthia.Card/test/Cynthia.Card.Gameplay.Tests -c Release --no-build
$training = 'src/Cynthia.Card/training'
$collector = 'src/Cynthia.Card/test/Cynthia.Card.Collector'
dotnet run --project $collector -c Release --no-build -- validate "$training/ai-deck-pool.json"
python "$training/test_policy.py"
python "$training/test_wire.py"
python "$training/runner.py" probe --out work/probe --games 4096 --tables 768 --batch 256
python "$training/runner.py" train --out work/v1 --games 220 --tables 220 --waves 100 --batch 128 --seed 20261221
python "$training/runner.py" eval --out work/blind --checkpoint work/v1/candidate.pt
python "$training/evaluate.py" work/blind
python "$training/test_rules.py" work/blind/blind-build/bin/Cynthia.Card.Collector/release/Cynthia.Card.Collector.dll
```

## Ownership and invariants

- `CreateCollector` is opt-in, with one outstanding decision per table.
  Forced actions never enter the sampler. The public encoder under
  `Cynthia.Card.AI/Neural` is shared by game and client snapshot callers.
  `PublicObservation.ToOption` maps a sampled pointer back into native order.
  The original menu permutation must stay local. Inspecting an unordered deck
  menu in engine order could disclose future draw order (70151 and 70023).
  Preserve same-ID choice text, selection order and hidden card redaction.
- The normal full snapshot assumes both leader lists still have an element.
  Nested leader effects can temporarily empty a slot. The encoder reads lists
  directly. Test parity with full and incremental snapshots, including the
  separate unordered own deck and row effects, on both sides.
- The Windows bridge owns two 16 MiB mapped slots. Pipe headers carry schema,
  sequence, slot, size and actor version. Every response echoes table, game,
  step, seat, policy and version. Invalid or non-finite replies end the run.
  `test_wire.py` injects individual faults. Padding is zero with explicit masks.
- Only the 30 curated standard prototypes enter training. Check the active map,
  leader, faction, multiplicity, ruleset, names and distinct deck lists at load.
  Changes to card vocabulary, field meaning or action semantics require a schema
  review and compatible checkpoint. Preserve training and holdout separation.
- One frozen actor per wave. Historical seats use one PFSP snapshot sampled per
  wave and contribute no learner rows. Compute terminal-only GAE per game and
  seat before subsampling. The learner overlaps the next collection wave.
  Never accept a rollout older than three versions. Inspect skipped updates,
  pre-clip norms, actual optimizer minibatches and KL stops in metrics.jsonl.
  A wave number counts collection cycles, including fully skipped updates.
  Per-wave GPU load includes any overlapping previous optimizer work.
- Evaluation builds the same six native strategies into isolated artifacts
  using `SeededRules.targets`. Only this build binds the no-argument shuffle to
  a dedicated synchronous rule-seat RNG. The normal AI assembly stays unchanged.
  The rule fixture checks two schedules outside the holdout. Record fallback
  counts, including illegal native selections. Investigate nonzero counts.
- The blind fixture pairs the same deck, opponent and engine seed, fixes both
  bids at 1 and reverses the opening move. The model always occupies seat 0.
  Reconstruct round scores by physical seat. A draw contributes zero wins.
  Inspect full turn traces, distinguish a forced pass from a policy decision,
  and distinguish starting second from playing the final card.
- BF16 greedy placement ties changed with unrelated tables' padding. The
  evaluation path buckets by each observation's own lengths and fills fixed
  GPU tiles. Verify equality of every per-game record except table assignment
  across two schedules, including scores and every non-forced action.
- Seed 170210008 exposed a null random placement when Arachas Behemoth
  triggered at board capacity. Simulations record an unfulfilled placement
  before creation, summon, resurrection or the Bloody Flail row lookup.
  Check that no card moved, no lock cleared and a consumed countdown stayed
  spent. Seed 170210254 exposed an empty mandatory Thaler menu after milling.
  The offline path consumes its use without drawing as for other draw spies.
  The live edge cases remain separate. See HeadlessFastModeTests.
- Record shortfalls separately from native AI fallbacks. The six baseline
  opponents use their existing special PvE decks. Never put those decks into
  the standard training pool or interpret the result as a ranked PvP rate.
- Keep candidate weights offline. A completed run alone does not qualify for
  promotion to the next stage. Neither the runner nor the collector deploys
  any checkpoint or starts a game service.
