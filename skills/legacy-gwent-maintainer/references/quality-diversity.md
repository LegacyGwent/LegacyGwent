# Standard deck evolution and joint training

Last verified: 2026-12-21

## Reproduction

Run from the dedicated trainer checkout. Use an existing PyTorch CUDA environment
with NumPy, a BF16 GPU, .NET 10 and Windows named pipes. Choose **new** artifact
paths for scratch, checkpoints and the final pool. The previous two actors are
read-only inputs pinned by content. Do not copy the game or create another venv.

~~~powershell
$base = 'D:\LegacyGwent\artifacts'
$tr = 'src/Cynthia.Card/training'
$col = 'src/Cynthia.Card/test/Cynthia.Card.Collector'
$v240 = "$base/nn-checkpoints/Stage1-v2/games-240000.pt"
$v250 = "$base/nn-checkpoints/Stage1.5/games-250000.pt"
$env:OMP_NUM_THREADS = '2'
$env:PYTHONDONTWRITEBYTECODE = '1'
$env:DOTNET_TieredPGO = '0'
dotnet build $col -c Release --artifacts-path "$work/build"
$env:GWENT_COLLECTOR_DLL = "$work/build/bin/Cynthia.Card.Collector/release/Cynthia.Card.Collector.dll"
python -m unittest discover -s $tr -p "test_*.py"
python "$tr/joint_cycle.py" $work $save $v240 $v250
python "$tr/qd_final.py" $work $save $pool
python "$tr/qd_benchmark.py" $work $save $pool $v240 $v250
python "$tr/qd_external.py" $work $save $pool
~~~

Keep the final external command separate from evolution. A new experiment must
have a fresh work directory. A restart of the same experiment may use --start
with the first unfinished block. Earlier blocks are checked before continuing.
For a completed experiment --start 4 audits the three existing blocks.

## Boundaries and measurement

- Internal seeds consist only of the 30 checked-in prototypes and 390 outputs
  of CoverageDecks. The ordinary collector has no external policy source.
  The two earlier actor snapshots are frozen PFSP opponents. They never
  supply deck candidates or labels for construction.
- Only complete paired BO3 results fit the round-local Set Transformer.
  Rank proposals from a single deck's leader, card multiset and copy counts
  using two outputs for the two opening orders. Incoming opponents have
  reversed result signs and opposite opening order. Draws give half a point
  for planning and Bradley-Terry fitting. Qualification requires outright wins.
- Triple-check every list before ranking. The 25 to 40 main cards must include
  exactly four gold and six silver, legal copies, one faction plus neutrals.
  Audit main-card multiset Jaccard across **all** same-faction combinations.
  Switching a leader never bypasses the 0.45 limit.
- Every 120 waves the current checkpoint ranks the next cohort. The collector
  takes 1,600 elite seats and 400 refreshed standard seats per 1,000 BO3s,
  including exactly 330 random learner seats. The three cohorts contain 650
  normal, 250 historical and 100 pressure games. Only policy 0 enters GAE.
  Check the anchor tensors at -1 and 0 against both source files. The previous
  block's optimizer, snapshots and cumulative wave clock continue together.
- The three internal milestones play a paired tournament on the original and
  last elite fields. Average the two fields' points with equal weight. Resolve
  exact ties in favor of the later milestone. Freeze this choice for the gate.
- Final qualifiers play 80 games with the chosen model driving both seats.
  Each other faction contributes six originals and four representatives from
  the last elite archive. Require 37 or more outright wins and at most six
  seats per leader. Rank eligible lists by regularized Bradley-Terry Elo.
  The scale is local to this opponent panel. The selected sample's observed
  rate is a selection statistic. Report the held-out construction results
  independently. No lowering the gate to fill an empty niche.
- Keep the deployed pool schema separate from the audit certificate. Pair
  the selected checkpoint with the exact frozen pool hash. Preserve the
  training chain, selection summary, paired records and deck order.
  Never train against exam decks or pilots, or feed exam traces to a planner.
  Only the external executable can load those inputs. B uses native pilots.
  C creates two neural seats, both referencing the very same network.
  B and C have different seeds. Compare aggregate rates, not matched deltas.

## Recovery

**Symptom** A partially published rolling file can refer to a wave missing
from the audit logs. **Cause** Weight publication precedes the final metrics
write. **Fix** Resume a segment only if its pool digest, wave number and
continuous metric and exposure prefix agree. Otherwise replay from the
previous verified block. **Prevention** Use independent directories for suffixes
and never append failed decisions. **Verification** Check the resulting absolute
wave sequence, Adam step count, pool digests and both PFSP anchors.

**Symptom** A collector process once aborted while enumerating an effect set
during a mulligan. **Cause** Unconfirmed. A failure in the managed runtime
stack does not identify a faulty card. **Fix** Discard incomplete pairings and
replay the same schedule in a fresh process. Disabling tiered PGO was a local
workaround in the successful replay. **Prevention** Keep the switch local to
the offline process and retain the seed, two decks and stack if it recurs.
**Verification** Confirm that the same list order, seed and two opening orders
settle normally. Never count a retry as another sample.
