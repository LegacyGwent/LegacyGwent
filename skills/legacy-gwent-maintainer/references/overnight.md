# Offline v2 coevolution and detached observation

Last verified: 2026-12-22

## Launch boundaries

For historical v1 CPU comparisons, set `GWENT_OFFLINE_V1_PACKAGE` to an
isolated copy of the original v1 `model.onnx` and `ai-deck-pool.json` from
the published revision. Check the pinned digest. The live package now
serves v2, and its history holds only display metadata. Keep fixed bid 1
and unguarded play confined to the historical comparator.

Run only in the dedicated trainer checkout. Reuse a CUDA PyTorch environment.
The examples assume Windows, Python 3.13, .NET 10 and an existing local
artifact tree with Stage1-v2, Stage1.5 and Stage2. Use new empty work,
checkpoint and pool directories for a new run. Keep the built collector
unchanged for the entire chain. Run the observer and the two finalizers
as separate processes after schedule.json appears. Redirect each process
to separate stdout and stderr logs. In PowerShell use hidden Start-Process
for background workers and a distinct script invocation for each command.

~~~powershell
$tr = 'src\Cynthia.Card\training'
$collector = 'src\Cynthia.Card\test\Cynthia.Card.Collector'
$env:DOTNET_TieredPGO = '0'
$env:GWENT_V2_ADAPTER = '1'
$env:PYTHONDONTWRITEBYTECODE = '1'
$env:OMP_NUM_THREADS = '2'
dotnet build $collector -c Release --artifacts-path "$work\build"
$dll = "$work\build\bin\Cynthia.Card.Collector\release\Cynthia.Card.Collector.dll"
$env:GWENT_COLLECTOR_DLL = $dll
python "$tr\overnight.py" $work $save $pool $assets --blocks 7 --block 340 --hours 9 --reserve 3200
python "$tr\watch_overnight.py" $work $save $assets "$work\watch-scratch" $dashboard $dll
python "$tr\overnight_finish.py" $work $save $pool $assets --wait
python "$tr\overnight_cpu.py" $work $save $pool $dll --pairs 3150 --wait
python "$tr\overnight_audit.py" $work $save $pool $assets
~~~

The CPU verifier needs ONNX tooling. To measure bidding on an identical
schedule, run it again with the same pair count and `--bid-control`.
This locks only the candidate to one and verifies schedule and package
digests against the native full-kit result. If an incomplete process
has no final result, repeat the entire paired schedule. Do not aggregate
progress lines from separate attempts.

The audit runs after assessed.json
and before any checkpoint pruning. A smoke test needs its own paths.
Never publish a temporary package over an installed model.

## Invariants

- One wave is 1,000 complete BO3s. Six hundred current self-play games,
  300 historical games and 100 pressure games yield 1,600 learning seats.
  Keep 1,400 decks from current elites, 300 historical and 300 generated.
  Require 645 legal identities with nonzero embedding gradients each block.
  Exclude all pressure and historical rival decisions from PPO.
- Apply the shared public bid mask to the menu values, including during
  inference. A stratified 350 excluded seats bid uniformly from 3 through 9.
  The bid temperature used to collect a sample must also be used to
  recompute its likelihood. Keep inference greedy. Never apply the
  match-point guard to the learner during PPO.
- Keep tiered PGO disabled for child processes. On failure preserve the
  failed log, seed, decks and stack. The coordinator restarts at the most
  recent complete receipt and reconstructs a continuous optimizer clock.
  Reuse the identical command only after checking the incident and live
  process tree. Do not erase retry evidence or duplicate a running worker.
- Preserve exposure to interactions in generated games and QD exploration.
  Admission still requires paired strength and multiset distance checks.
  No external roster, player history, PVE policy or observer result may be
  used in training, evolution, stopping criteria or model selection.

## Refinement after a sealed block

- To change the recipe at an audited boundary, preserve the original
  collector, chain, AdamW state and all completed milestones. Verify that
  a partial block has been stopped, retain the incident receipt and clear
  only its uncommitted weights and training segment. Retain the measured
  QD field. A clean boundary needs no partial-block cleanup.
- Build an updated collector separately. Add
  `--refine-after 680 --refined-dll <second-collector-path>` to the
  coordinator invocation for a transition after two 340-wave blocks.
  Keep those flags on resume. The transition binds the previous weight,
  schedule and new binary. Existing screen and refine scores are reused.
- During refinement each policy cohort uses 55% current, 25% archived
  and 20% random decks. Limit each actual paired-bronze Nova build and
  each repeated lock payoff to five decks per faction. Lock support by
  itself does not identify an engine.
- Warm from 2.56e-5 to 3.2e-5 over eight waves, then decay to 1.2e-5.
  Hold bid entropy at 0.15 for 80 waves, then decay to 0.025. Ordinary
  entropy decays from 0.005 to 0.003. The global bid bit is column 39.
  Audit bid and ordinary KL separately. Early logs used middle for 3–9.
  Refined logs use middle for 3–12 and human_band for 3–9. Recalculate
  comparisons from the original integer histograms.

## Extending a refined run

Use a second coordinator only for an explicitly approved extension. Keep
the initial block count, clock, reserve, collector and refinement flags
identical. Add `--extend-to 9 --deadline <ISO-time-with-offset> --final-reserve 5100`.
It waits for the first coordinator to complete, checks the SHA-256 chain
and seals the initial prefix in base-completed.json. Before that handoff, a request
is pending. A budget stop on the original chain or expiration of the
extension window releases the original finalization. Start the waiting
finalizers after extension.json is present. Never run an earlier finalizer
against the same work directory during handoff. Reuse the observer journal.
The last optimizer, RNG state, 3 permanent anchors and all block snapshots
are retained. Nine blocks fit the 12-slot PFSP archive. Extra waves hold
the terminal annealing coefficients and never warm up again. Reserve time
for selection, qualification, A/B/C, CPU tests, reporting and cleanup.

## Read-only observer and freeze

- A half-block snapshot is an atomically replaced actor-only file.
  The standalone observer also tracks immutable milestones. It uses CPU,
  idle priority, up to six logical processors and a separate temporary
  directory and named pipe. Preserve the append-only progress.jsonl to
  restart it. Check watch-status.json for missing stages and failures.
- Full-kit observations use native bidding, with physical seats exchanged.
  A 210-game paired mirror controls the first mover on the v1 lists.
  R1 early-pass rates condition on the observed policy moving first.
  The frozen internal exams additionally replay all three panels with
  both guards disabled for an identical-action-space comparison.
  Guard coverage measures legal Pass masks, not changed argmax decisions.
  The read-only 300-game arena series requires explicit authorization for
  observation during training and cannot feed back into any decision.
- Select by internal round robin across three panels. Requalify decks
  against the cross-faction panel and bind the selection, qualification,
  pool, training chain and model digests in frozen.json. Only then run the
  full internal and A/B/C exams. Keep the full CPU package test separate
  from controlled mirrors. Its interval groups the two seat assignments
  by seed. Archive the selected checkpoint, endpoint, audited coverage,
  metrics, incident evidence and results. Remove temporary packages,
  builds, obsolete snapshots and match-level scratch after verification.

## Independent replay on recovery

Before pruning, recheck the chain and frozen evidence. The command below
keeps the winner sealed and replays the internal round robin under a
separate root. It can resume from validated complete pair caches. The
fixtures pin both models, the deck pool, seed, collector and both guard
settings. The replay must match each original outcome and the winner.

~~~powershell
python "$tr\overnight_gate.py" $work $save $pool "$assets\deck-pools\Stage2\ai-deck-pool.json" --replay-selection
~~~

## Recursive generated plays in a deterministic mirror

- **Symptom** The same paired seed repeatedly reaches the headless 300-choice
  limit in a menu or row selection with deeply nested generated plays.
- **Cause** A generated unit can generate the same unit from an unchanged
  opposing deck. Replaying the same greedy choices may repeat the chain.
- **Fix** Preserve the seed and stack. In internal selection, void that
  panel for every actor pairing. In internal mirrors repeat the guarded
  and unguarded treatments together. Use the next fixed seed block.
- **Prevention** Only a 300-step fault with at least 50 nested generated
  plays and a matching game and seed can activate this bounded reserve.
  Qualification and external exams do not substitute individual seeds.
  A repeated unresolved fault there stops certification. A native crash
  or a broken pipe alone is insufficient.
- **Verification** Check matching seed blocks for all actors in winner.json
  and matching seeds for each mirror and raw control. Verify the void
  evidence separately. This preserves the comparison protocol and does
  not fix the underlying engine behavior.
