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
python "$training/test_sync.py"
python "$training/test_standard_evaluation.py"
python "$training/test_wire.py"
python "$training/runner.py" probe --out work/probe --games 4096 --tables 768 --batch 256
# $v100 is the original Stage 1 candidate.pt pinned by fair.json.
python "$training/runner.py" train --out work/sync --waves 240 --games 1000 --tables 768 --batch 256 --seed 59100001 --checkpoint $v100 --checkpoint-dir work/checkpoints
python "$training/audit_training.py" work/sync --checkpoint-dir work/checkpoints
python "$training/validate_v2.py" --train work/sync --checkpoints work/checkpoints --reference $v100 --out work/suite --replay
python "$training/test_rules.py" work/suite/boss/blind-build/bin/Cynthia.Card.Collector/release/Cynthia.Card.Collector.dll
```

Use a fresh, private checkpoint directory per run. The runner atomically
replaces rolling.pt every ten waves and saves the first completed wave that
crosses 50k, 100k, 200k or the endpoint. Read latest.txt for the newest file.
For a planned pause use the original total schedule with --stop-at WAVE.
Resume with a new output directory and the checkpoint, for example
```
python "$training/runner.py" train --out work/continued --resume work/checkpoints/rolling.pt
```
The file supplies seed, wave size, schedule, FP32 master weights and AdamW
moments, BF16 actor, RNG states, archive and PFSP rates. Keep the original
schedule when resuming mid-run. A completed checkpoint accepts a larger total
--waves as an explicit extension. Use --checkpoint for a weight-only start.
Verify resumed segments with --prior-updates set to the saved Adam clock.
Concurrent table scheduling can change stochastic training trajectories.

## Stage 1.5 mixed standard training

Use a fresh directory under D:\LegacyGwent\artifacts\nn-checkpoints for
each run, and pin $v240 to the Stage1-v2 games-240000.pt. For builds with
--artifacts-path, set GWENT_COLLECTOR_DLL to that build's collector DLL.
Use the same $save across segments. These examples assume $work exists.

~~~powershell
dotnet $env:GWENT_COLLECTOR_DLL check15 "$training/ai-deck-pool.json" 20
python "$training/runner.py" train --generalize --seed 76110001 --waves 240 --checkpoint $v240 --checkpoint-dir $save --out "$work/main" --host-rollout
python "$training/audit_training.py" "$work/main" --checkpoint-dir $save
$prior = (Get-Content "$work/main/audit.json" -Raw | ConvertFrom-Json).counts.minibatches
python "$training/runner.py" train --generalize --resume "$save/games-240000.pt" --waves 250 --checkpoint-dir $save --out "$work/tail" --host-rollout
python "$training/audit_training.py" "$work/tail" --checkpoint-dir $save --prior-updates $prior
$final = "$save/games-250000.pt"
foreach ($mode in 'random','greedy') {
    python "$training/runner.py" $mode --checkpoint $final --out "$work/$mode"
}
python "$training/runner.py" versus --checkpoint $final --rival $v240 --reference240 --out "$work/versus"
python "$training/standard_evaluation.py" "$work/random" "$work/greedy" "$work/versus"
python "$training/arena_exam.py" --candidate $final --out "$work/exam" --replay
~~~

Each wave has 500 normal self-play, 250 PFSP and 250 pressure games.
Exactly half the learner seats use generated standard decks. Policy tag 2
masks Pass only on the excluded current-weight seat. Tag 1 alone uses PFSP.
Check tags against seat assignments before GAE. Record card inclusion,
nonzero embedding updates and BO3s with a play event separately. Only count
play events where observed_games includes the wave. The simulation duel-row
precheck excludes immune units for both 52012 and 33020. A skipped row may
still leave another viable row, so shortfalls are not failed BO3s.
For an isolated AMP comparison use --compare-amp with --waves 1. Use a
separate output and omit --checkpoint-dir. Retain the faster finite path.
Stage 1.5 keeps a 120k milestone and segment endpoints. Retire superseded
rolling files after verifying the final state and saving evidence.

If the sealed mirror result falls below 240 wins, keep the exam build
temporarily and run this read-only diagnostic before removing scratch data.

~~~powershell
python "$training/arena_counterfactual.py" "$work/exam" $final
~~~

Compare one delayed Pass, pressure in either or both rounds and a reset of
only the embeddings absent from the original 30. These paired replays
cannot qualify an actor or be used for checkpoint selection.

## External arena gate

Use the permanent D:\LegacyGwent\worktrees\nn-trainer checkout. With the same
PyTorch environment, run the following command with a fresh artifact path.

```powershell
python src/Cynthia.Card/training/arena_exam.py --out D:\LegacyGwent\artifacts\nn-checkpoints\work-exam --replay
```

The CLI pins the Stage 1-v2 checkpoint, read-only snapshot and two native
policies, then builds a separate evaluation executable under the output path.
The binary accepts only sealed mirror, cross, field and construction fixtures. Ordinary
builds have no arena source dependency. Keep this input out of training,
imitation, policy selection, construction and mutation seeds. Never build
inside the live arena tree. Archive the manifest, results, audit logs and
compressed primary traces. Remove generated policy copies, isolated build
products and redundant replay data after verifying both trace digests.

**Symptom** The stock ArenaPlayer is sealed. BoardPlayer depends on hooks
absent from the stock class. **Cause** The arena worker composes its policy
with engine-board/worker.patch. Headless collection also skips transport
notifications that maintain the native hand. **Fix** Apply only the Policy.cs
hunks to a temporary copy and load the submitted pilot with BoardPlayer.Create.
Initialize the native hand once per mulligan and relay exchanged cards on the
next choice. Keep native menu order separate from the model pointer order.
**Prevention** Reject invalid native decisions, prohibit random substitution,
and compare both sides on the same trainer engine. The live arena worker can
have separate engine compatibility patches. Do not claim historical league
replay parity. **Verification** Audit paired seeds, original rank and pilot,
bid 1, complete BO3 scores, zero fallback and per-game equality excluding
table assignment across two schedules. Use 240 or more outright mirror wins
out of 300 for the gate. The cross matrix is descriptive only.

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
- **Symptom** A high first-minibatch KL could skip an entire wave.
  **Cause** The next wave used a stale actor while Adam updated the previous
  one. A sample cap also discarded part of the available learner data.
  **Fix** Only collect after the barrier publishes the updated actor. Use all
  learner rows, with 70% current self-play and 30% against one historical PFSP
  snapshot per wave. Exclude frozen seats from GAE. Compute per game and seat
  with terminal BO3 reward only, gamma 1 and lambda 0.98. Use 2,048-row
  minibatches with size-weighted gradient accumulation, retaining the tail.
  Check KL after the full epoch. A row-weighted mean above 0.02 in epoch one
  skips epoch two. This measures KL while updating, with no hard final bound.
  **Prevention** Validate versions, seat coverage, finite values, epoch counts
  and the actual optimizer clock. The actor graph has stable weight addresses.
  Load new weights in place. Copy outputs before reusing a graph's shared pool.
  Larger observations fall back to dynamic execution without truncation.
  **Verification** Run test_sync.py and audit_training.py. Report wall time
  including collection, updating and checkpointing. Device utilization includes
  other applications. Separate learner rows from total model decisions.
- Standard evaluations use the ordered 30 by 30 deck matrix with both opening
  orders. Lock random, public greedy and v100 comparison seeds independently.
  Use fair.json to pin the reference hash and reserve all fixture ranges.
  Count both the fraction of BO3s with extra R2 plays after an opponent pass
  while ahead and the conditional fraction among eligible decisions. Report
  hand gap at the first recorded turn, excluding leaders. When measuring R3
  retention, separate matches that ended in two rounds.
- Optional PvE evaluation builds the same six native strategies into isolated artifacts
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
- Record shortfalls separately from native AI fallbacks. The six PvE
  opponents use their existing special PvE decks. Never put those decks into
  the standard training pool or interpret the result as a ranked PvP rate.
- Keep candidate weights offline. A completed run alone does not qualify for
  promotion to the next stage. PvE win rate has no acceptance threshold.
  Neither the runner nor the collector deploys any checkpoint or starts
  a game service.
