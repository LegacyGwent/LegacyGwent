# Headless gameplay testing

Last verified: 2026-12-21

Load this reference before testing a card whose correctness depends on deploy,
selection, movement, death, landing, weather, duel, or chained events.

## Test layers

- `test/Cynthia.Card.Server.Tests` covers static rules, map/localization
  consistency, persistence boundaries, and service compatibility. Keep fast
  pure assertions here.
- `test/Cynthia.Card.Gameplay.Tests` is the isolated in-process gameplay suite.
  It references the production Common, AI, and Server projects, but does not
  start Unity, SignalR, MongoDB, a web host, or any other external engine.
- `test/AITest` is the original console proof that two AI players can drive a
  complete `GwentServerGame`. Treat it as the design ancestor, not the automated
  assertion suite.
- Workspace `headless-ai-probe` is a separate live integration probe. It uses a
  real server, SignalR, and MongoDB and is therefore not a unit-test substitute.

## Reusable fixture

`Cynthia.Card.Gameplay.Tests/HeadlessGameFixture.cs` creates the real
`GwentServerGame` with deterministic no-UI AI players. Menu, place-card, and row
selection choose the first eligible option, so tests exercise production
selection and event pipelines without UI input. The inherited `PlayCard`
implementation may still choose a legal landing row randomly; avoid asserting a
specific row unless the fixture explicitly overrides that method. When a chain
needs a specific menu card, control the candidate order or add a queued card-ID
selector rather than relying on shuffled order.

Build a scenario by adding physical `GameCard` objects to explicit zones, call
`SynchronizeClientsAsync`, then invoke the production play/effect method. For a
synthetic edge case, replace only the tested card's main `CardEffect` with a
small test-only effect; never add test branches or test card IDs to production
code.

`GameCard` keeps its primary `Card.Effect` and its event-dispatching
`Card.Effects` entries as distinct effect instances. This is invisible to
stateless one-shot effects but matters for a private field that is initialized
on Deploy and consumed by a later event, such as Cloud Giant's remaining
Immunity turns. Exercise those cards through the real `Play` pipeline or raise
`CardPlayEffect` on `Card.Effects`; do not initialize state by calling
`card.Effect.CardPlayEffect(...)` and then expect `card.Effects.RaiseEvent(...)`
to observe the same private field.

Tests that inspect state immediately after a nested queued operation must enter
through `Game.AddTask`. Calling `Effects.RaiseEvent` directly while the game
operation list is idle drains nested tasks immediately and can hide production
timing where `Damage -> ToCemetery` is still queued. Reproduce every relevant
precondition too: a weather interaction test must actually set the target row's
weather before the card effect runs.

## Commands and CI

Run the isolated suite with:

```powershell
dotnet test src/Cynthia.Card/test/Cynthia.Card.Gameplay.Tests/Cynthia.Card.Gameplay.Tests.csproj
```

Run the Server and Gameplay projects sequentially in one worktree. They share
Common/AI build outputs, so concurrent `dotnet test` processes can race on
`obj/Release` and fail with CS2012 even when the code is correct.

## Card-batch preflight

Before the first push of a card batch, consolidate all known changes and pass
these gates locally:

1. For every changed or restored card ID, assert strength, group, derived/deck
   availability, effect type, and exact Chinese `Info` in the static suite.
2. Require the active `GwentMap` description to equal the server Chinese locale,
   then require server, Unity Resources, and Unity StreamingFile locale copies
   to agree for each supported language. Do not wait for live `GetCardMap` to
   discover source/locale drift.
3. Require the runtime user-card set and Mongo reset allowlist to be identical,
   including derived dependencies that must remain non-deckable.
4. Cover each lifecycle rule with a positive and a negative headless scenario.
   For example, a Gold unit entering through `Play` summons Roach, while the
   same unit entering through `Summon` does not.
5. Treat an interpretation not established by source or explicit user wording
   as an assumption. Surface it before release; never encode an unconfirmed
   assumption as a regression test and then treat that test as business truth.

Run both suites, knowledge validation, and `git diff --check` before the first
push. Production commit, `/healthz`, CardMap version, and SignalR map reads are
post-deploy confirmation, not substitutes for this preflight.

The DIY-AI CI solution build includes this project and the server job runs it as
a separate `Run headless gameplay tests` step. Keep it deterministic and fast.
Run seeded multi-table BO3 stress separately with the opt-in
`test/Cynthia.Card.Headless` CLI described in the knowledge index.

## Current lifecycle coverage

The suite verifies that Quen immediately Boosts and Shields same-ID cards in
hand/deck, blocks damage to a revealed hand unit, lets both Duel participants'
Shields block their first incoming hit, and resolves two Shielded units without
looping. Ice Troll coverage verifies its pre-Duel self-damage both with and
without Shield, plus the Biting Frost multiplier after that cost.

The August 3 scenarios cover non-stacking Living Armor including self, Ivo's
self-only Deathwish, Lady of the Lake's non-doubled count, Thaw's repeat count,
both Lonely Champion bonuses, repeated Princess turns, both Old Speartip
transforms, Aguara's non-spy hand filter, and the Magic Lamp/The Last Wish
cross-card dependency. Saesenthessis: Blaze coverage verifies cemetery refill
for non-Leader/non-Spying units only, exclusion of leaders, spies and specials,
resurrection events, continued draws, and empty-pool termination. Add future
lifecycle regressions here instead of approximating them with source text
assertions.

The August 4 scenarios verify Living Armor preserving the original An Craite
Greatsword through lethal-looking damage and allowing its engine to trigger;
Calanthe transferring positive Boost and Armor without going through the damage
pipeline, then repairing and replaying the selected unit; Meve and Anna's restored DIY
behavior; Dana directly playing a Neutral Gold; and Dana chaining Royal Decree
while Roach correctly summons for a played Gold unit but not a summoned one.
The second-batch scenarios cover Gascon, Albastra, Syanna, and Coën's deploy and
Deathwish. Current Coën coverage verifies two owner-turn-end tied-lowest
Witcher Boost passes with recalculation. Static tests separately lock
the retired variant slots, runtime/Mongo allowlist equality, CardMap
`1.0.0.171`, source/locale agreement, leader-only draft validity, and Dana's
Addressables entries.

The August 5 scenarios cover Aard's Siege-row bonus, Professional's Deathwish-
free Banish, Olgierd's round-start return, Imlerith under Frost, unrestricted
Dettlaff cemetery rarities, per-copy Sir Scratch-a-Lot triggers, Cloud Giant's
Fog-duration Immunity, both Keltullis branches, and Tatterwing's all-unit row
movement.

The August 6 scenarios cover Ignis Fatuus's non-recursive Doomed copy and
idempotent Fog-to-Weaken conversion with Shield preservation; Cloud Giant's
owner-only turn-end damage and survivor movement; Gael's deploy plus exactly
one repeat after three owner turn starts; Red Rider's three Frost-death threshold and round-cleanup
exclusion; Water Hag's Boost/Strength split; Ogre Warrior's one-shot third-turn
check; Hybrid's Deathwish-before-Consume ordering; and Apiarian Phantom's
kill-gated Frost. When testing a card with private deploy-to-event state, raise
both `CardPlayEffect` and the later event through `Card.Effects`; calling the
separate legacy `Card.Effect` instance gives a false negative.

The August 6 Nilfgaard scenarios additionally cover two penetrating Assassination
hits, same-row non-adjacent Treason, both Hefty Helge reveal branches, deterministic
lowest-rarity revealing, restored Alba Pikeman turn cadence and Armor, Cupbearer
conceal/Boost cadence, Mage Infiltrator's board/hand/no-target branches,
representative odd-half rounding, and Xarthisius's move-and-lock. Apiarian
Phantom has a real-task-pipeline four-quadrant regression: Ignis present/absent
crossed with lethal/nonlethal exact-6 damage against a target already under Fog.
Lethal cases replace Fog with Frost; nonlethal cases retain Fog. Accept either
off-board state or non-positive power after damage because the cemetery move may
be pending or already repaired.

The August 7 first-batch scenarios cover Cupbearer selecting only revealed
Bronze hand cards, Gael's three-owner-turn delay, Calanthe's direct Boost/Armor
transfer, both-sided Mantlet protection, Immortal Cavalry's lock-silenced
cadence, odd/even Lyrian Cavalry rounding, unlimited Reynard activations, and
War Elephant consuming its own Armor without requiring adjacent allies. Use
`Game.SendEvent` for Immortal Cavalry: direct `Effects.RaiseEvent` bypasses the
production dispatcher rule that locked cards do not receive events.

The August 9 first-batch scenarios cover Wraith Sorcerer's lock-silenced
two-turn cycle, Gael repeating only its Drain, Svalblod's overlapping initial-
strength rules, Crowmother's row filling, Deafening Siren's game-start copies
and owner-turn Rain gate, all-hazard Svalblod Brawler damage with lethal actual-
loss accounting, Tuirseach Warship self-exclusion, and Vildkaarl counting a
lethally damaged adjacent unit's pre-removal power. When an effect Boosts by
actual power lost, snapshot before Damage and treat a target that left play as
having lost the full snapshot; cemetery repair otherwise makes the post-Damage
power appear unchanged.

The August 11 first-batch scenarios cover Rumourmonger's topmost-Bronze copy
and both-player draw, including its no-target branch; Hefty Helge's owner-only
Reveal counter, off-row repeated damage, explicit counter clear, and the rule
that resurrecting the same cleared instance does not restore its initial count;
Congregation Cleric's two-power floor; Arnjolf's allied-then-enemy low-power
destruction; Svalblod excluding Spying hand/deck units; Sigvald's owner-turn
resurrection and every-second-success Strengthen; Crowmother being intrinsically non-Doomed;
Sigrdrifa accepting non-clan Skellige Copper/Silver units; Cupbearer's every-
second-owner-turn cadence; and Dwarf Miner counting same-ID copies on board,
in hand, and in deck from its new eight-power base. War Council's rejected
draft put both Nilfgaardian Gate and Battle Preparation in `PlayersStay`, which
could leave both cards floating after a nested pipeline. Its released contract
puts only Gate through `PlayersStay` and creates Battle Preparation in hand.
Test it through production `RoundPlayCard`, including the deterministic
Gate -> Ceallach -> Emissary -> Recruit -> Magne Division -> Ointment -> Recruit
chain, then require both players' `PlayersStay` collections to be empty and the
operation pipeline to be stopped. If a future design still leaves cards floating, the owner's current
release policy permits publishing only when the exact residual path is
prominently reported; never hide it by weakening the assertion.


Identical faction copies share effect and behavior assertions while retaining their
own names and factions. Since September 16, Monsters Draug `22002` and Northern
Draug `70197` both select up to eight targets; art `13210100` and rules text remain shared. Great Griffin needs a headless
test that clears its own row hazard and moves only the selected enemy Bronze
unit from the enemy graveyard into the owner's graveyard. Global Chinese text
normalization must be restricted to card `Info`: parse all three Chinese locale
surfaces, require them to match, and reject `一张`, `其他`, ASCII punctuation,
spaces after full stops, and missing terminal punctuation.
