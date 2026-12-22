# Versioned AIS challenges

Last verified: 2026-12-23

## Serving contract

- The CPU service uses the frozen evaluated actor from checkpoint `state`,
  widened to FP32. The ONNX inputs are `entities` and `actions`. Outputs are
  normalized `log_probs` and a scalar value. Compare on legal actions.
- Publish the active model, pool and historical rosters under the server's
  `Neural` folder outside `wwwroot`. Startup validates the CPU session before
  reporting ready.
  Validate the model digest, checkpoint identity, vocabulary, observation
  schema and deck legality. The model uses a shared session with per-call
  result disposal. A malformed tensor or failed inference falls back to a
  legal option. Failed model initialization rejects a new challenge.
- Rank each faction by frozen BT rating. Never reassign an existing
  `poolVersion` or `aiId`. A new release needs new prefixed IDs and suffixed
  display names. Verify the CI roster checks for the new version.
- The human has seat 0, the AI has seat 1. The first mover determines the
  red score column. Check settlement against the actual red seat.
- Build choices with the collector's legal options and public encoder.
  Concurrent mulligans use the opponent's pre-exchange snapshot. Never
  expose transient deck counts, spectator IDs or hidden hand state.

- Production hands all live decisions to `NeuralActionPolicy`. The neural
  bid is restricted to 0 through 12. When the opponent has one crown and
  the AI is tied or behind, mask Pass while a card or leader is playable.
  Fallback respects the same mask. Bid 1 with no guard is historical
  behavior for the [offline comparison](overnight.md) only.

## Versioned boards and matching

- The v2 package contains 117 standard decks. The counts in faction order
  MO, NG, NR, ST, SK are 24, 24, 23, 21, 25. The v1 archive has 105 entries.
  Package from the previous manifest so the script can project only public
  fields into immutable `Neural/history/v1.json`. Add later archives the same
  way. Never publish historical models or hands through the website.
- `/ais` opens the active pool. `/ais/{version}` selects a separate board,
  including player search, progress and individual summary links.
  `AisRosterCatalog` discovers history files. Never reuse a current roster
  while querying a historical version. Publish and Docker checks must
  include all history files. Update roster checks on promotion.
- Only `ais`, `ais#` and `ais#f` draw randomly. An ID receives one
  ticket after its first counted PlayerWin in that version and five until
  then. Synchronize the sampler after acknowledged writes and initialize
  it from distinct IDs in a background worker. Keep MongoDB off the draw
  path. While loading, on failure or after 15 seconds without a successful
  heartbeat, sample uniformly. The worker checks every five seconds and
  rebuilds the snapshot on recovery, merging wins during the read.
- To choose a current opponent, append a faction code (g/mo, d/ng, b/nr,
  s/st, q/sk) and its decimal rank to `ais`. Ignore case, leading zeros and
  one optional `#` or `#f`. Resolve the full faction and rank against the
  active pool. Keep malformed or absent ranks under these prefixes out of
  legacy matchmaking. Only opponent selection changes. Use the same session
  lock, game reservation, recorder and win tracking for both routes.
- Verify a release with aggregate counts and server-side digests of the
  same pre-deploy match IDs and corresponding legacy summaries. Use an
  identical UTC cutoff on both sides. Never run a probe game in production.

## Storage and access

- Reserve an archive slot before admission. At most 16 live or unsettled
  challenges hold slots. A background worker compresses sealed event data
  and writes `ais_matches` on the server's MongoDB connection.
- The stable primary key is `poolVersion:matchId`. The pending legacy
  settlement and replay are inserted together. Upsert the matching
  `aigameresults` summary before clearing the pending flag. Startup retries
  pending settlements. A hard process kill before the first MongoDB write
  can lose queued data. Monitor capacity warnings and truncated flags.
- The private gzip includes both decks, seed, both operation streams, consumed
  choices, event order, snapshots and settlement. Its nested `public` section
  describes board-visible events for internal analysis. Neither section is
  web content. The website exposes only a projected leaderboard and summaries.
  Keep `/api/ais/*` unavailable including requests with exact IDs.
- For operator-only reads, use PyMongo 4 and a loopback connection or tunnel
  with read access to `gwentdiy.ais_matches`. Supply `AIS_ARCHIVE_MONGO_URI`
  in the process environment. Run `python scripts/read-ais-replay.py VERSION
  MATCH_ID ABSOLUTE_FILE` into a private directory outside the website.
  Do not paste credentials, recordings or account identifiers into reports.
- **Symptom** Immediate surrender counted only when the AI went first.
  **Cause** Treating either seat's first move as player engagement.
  **Fix** Count only a human play or voluntary pass. Preserve uncounted
  matches in history. **Prevention** Test both opening orders.
  **Verification** Check zero counted games after early surrender, then
  verify totals, account deduplication and first victory time for real turns.

## Local gates

From the repository root with .NET 10 and the training Python environment
plus ONNX and CPU ONNX Runtime, supply certified input paths and a fresh
scratch directory. Use a new pool version when replacing published assets.

```powershell
$p = 'src/Cynthia.Card'
$assets = "$p/src/Cynthia.Card.Server/Neural"
python "$p/training/export_ais.py" export $checkpoint "$assets/model.onnx"
python "$p/training/package_ais.py" $certifiedPool $version $assets
dotnet build -c Release "$p/Cynthia.Card.sln"
dotnet run -c Release --no-build --project "$p/test/Cynthia.Card.Collector" -- ais-stress $scratch 1000 12
python "$p/training/export_ais.py" compare $checkpoint "$scratch/samples.jsonl"
```

- Only use a disposable local MongoDB and an isolated loopback server for
  `AisLoopbackAcceptance`. Run the CLI with `--help` for the scenario options.
  Before startup, run with `--seed` on an empty disposable database.
  Supply `--mongo`, `--pool` and `--history-pool` for both calls. Then
  replace the seed flag with `--url` pointing to the local hub and use
  `--sampling-trials` for additional draw observations. Check both boards,
  private archive integrity, legal bids and guard opportunities. Use
  deterministic sampler tests for exact ticket boundaries.
  Delete test records, accounts, logs, traces and the disposable database.
- Keep temporary test artifacts under the checkout when using
  `--artifacts-path`. Some fixtures discover source files via ancestor
  directories. Remove only the isolated test tree on completion.
- Run build, tests and publish serially against the same checkout.
  **Symptom** A Windows .NET 10.0.11 test host exited in Newtonsoft.Json
  during deck synchronization. **Cause** Unconfirmed. No neural inference
  was invoked in the affected gameplay fixture. **Fix** Keep the original
  failure evidence and rerun the suite in a new process. **Prevention**
  Track recurrences separately from ONNX tests. Avoid globally changing JIT
  settings without a reproducer. **Verification** Record the failing test,
  runtime and stack and compare fresh default and process-local PGO-off runs.
