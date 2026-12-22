# Zone transitions and state cleanup

Last verified: 2026-12-23

Verified against the DIY-AI engine used by CardMap `1.0.0.198`. These are
current implementation rules, not a proposal to unify the helpers. Source:
`src/Cynthia.Card.Common/CardEffects/CardEffect.cs` and
`src/Cynthia.Card.Server/GwentServerModels/GwentServerGame.cs` below
`src/Cynthia.Card/`; proof is `ZoneTransitionStateTests` in Gameplay.Tests.

## Cleanup is distinct from unlocking

- `Repair()` clears Armor, HealthStatus (Boost and damage), IsCardBack,
  IsResilience, IsShield, IsSpying, Conceal, IsReveal, and IsImmue. It preserves
  IsLock unless explicitly passed `true`.
- Both Repair forms preserve base Strength, including prior Strengthen/Weaken,
  IsDoomed, Countdown/IsCountdown, and the existing effect objects/private
  accumulated fields. They do not restore the initial card definition.
- `Repair(true)` directly clears the lock field without AfterCardUnLock.
  `Resurrect` instead calls `Lock(source)` when locked, sending AfterCardUnLock;
  it never calls Repair. Unlocking alone does not clear other temporary state.
- Among status fields, `Reset` clears only HealthStatus; it also emits
  AfterCardReset and banishes a Unit with nonpositive base Strength.
  `Transform` creates a new CardStatus
  and new effect instance(s), after which the caller may add explicit settings.
  Neither term is interchangeable with ordinary movement or resurrection.

## Scenario map

| Scenario | Native behavior / actual card examples |
| --- | --- |
| Board to cemetery | Normal ToCemetery invokes Repair(), so temporary state clears but lock remains. Doomed and Tokens end banished. Raw ShowCardMove to cemetery does not perform this death/cleanup pipeline. |
| Cemetery Summon to board | No Repair or unlock; Summon clears reveal. Same-side landing preserves the remaining marked state. |
| Cemetery Resurrect to board | Unlock without Repair; successfully moving sends AfterCardResurrect. Effects such as Draug transform first, so their state change cannot represent generic resurrection. |
| Board replay | Play alone does not Repair or unlock. Decoy, Geralt Axii and Shupe's replay branch explicitly Repair(true), then enqueue/play and apply their own rewards. There is no universal Replay helper. |
| Board to deck | Princess Pavetta, Milva, Cintrian Field Medic, Queen Calanthe and Lyrian Landsknecht explicitly Repair(true). The Great Oak returns its played Dryad through raw movement without that cleanup. |
| Cemetery return to deck | Assire, Zoltan's Company and Swamp Thing use Repair(), preserving lock. Vandergrift's Blade no longer has a return-to-deck ability. |
| Cemetery Resurrect to deck | Unlock without Repair and emit resurrection events despite no battlefield entry. Dimun Smuggler, Nenneke and Saesenthessis: Blaze use this; Ciri Dash also adds its own Strengthen. |
| Hand to deck | Swap/mulligan clears reveal but preserves lock and power changes. Raw movement does not even clear reveal. |

Card-specific listeners can make additional changes after any native helper.
In particular, resurrection into Stay followed by Play also executes the normal
play pipeline. Do not infer behavior solely from the source/destination zones.

## Other transitions and important boundaries

- Hand/deck discard uses ToCemetery/Repair: temporary state clears, lock stays.
- Board-to-hand cleanup depends on the effect. Emhyr uses Repair(true).
  Amnesty toggles Lock and sets current power to 1 before raw movement.
  Check the destination independently of state retention.
- Same-side board Move preserves state. Charm/cross-side placement also updates
  spying as part of landing; it is not wholesale state cleanup.
- Resilient round survival clears Armor and positive HealthStatus, consumes
  Resilience, but retains negative HealthStatus (damage). It does not Repair.
- The server's SendEvent skips locked cards in all zones. A locked Ulle,
  Sigvald, Morkvarg or Ciri Dash cannot use its own suppressed event to invoke
  resurrection and unlock itself; an external effect must actually call it.
- Native Resurrect unlocks before checking target-row capacity. A full-row
  failed attempt can therefore unlock without moving or sending resurrection.
  Ulle/Sigvald check for a free location before attempting automatic revival.
  This observed engine edge is documented, not changed by this card batch.

## Sending deck units to the cemetery

- **Symptom** Svalblod (70099) left a one-power Doomed Dimun Corsair
  (64028) in the cemetery. The card was still present on the server.
- **Cause** The final pass moved low-strength units with ShowCardMove.
  Raw movement bypasses Repair, Doomed and the pending removal guard.
- **Fix** Use the source-free ToCemetery for this zone change. Damage
  already owns any lethal removal. A surviving two-strength target still
  qualifies by its initial Strength. Neither pass counts as a discard.
- **Prevention** Distinguish entering the cemetery from transferring a
  card already there. Check current IsDoomed, not a printed keyword or ID.
- **Verification** SvalblodCemeteryTests plays the leader through
  RoundPlayCard from both seats and checks final cemetery views. It also
  covers changed Doomed status, shielded and lethal targets, cleanup and
  event counts. Direct effect calls can drain queued damage too early.

## Repeated deck and cemetery views

- **Symptom** Sorting a 30-card deck with Anna sent 32 complete deck views
  to each seat, including 32 copies of the opponent's own unchanged deck.
  Foltest sent 31 to the owner. Mourntart banishing 20 cards sent 21 views
  of that cemetery to each seat. Counting transport frames hides this cost.
- **Cause** ShowSetCard, LogicCardMove and direct Banish remove or update
  cards through different paths. Each automatic publication serialized a
  full list, even within a single play. Banish bypasses LogicCardMove.
- **Fix** RoundPlayCard defers only automatic zone views by seat. Explicit
  publications consume pending changes. Preserve movement, events, animation,
  counts, choices and the AIS operation format. A deck stays private to its
  owner except for authorized spectators. Both players see both cemeteries.
  HeadlessFastMode runs the resolution directly without buffering any views.
- **Prevention** Publish before either seat's input request, explicit send,
  and outer play exit, including discard, disabled final refresh and failure.
  An automatic client packet includes the recipient's pending views together.
  The 50-operation threshold is a send trigger, not a hard cap. An explicit
  deck status batch can span packets, but membership changes must get through.
  Unity reads Balance.ShowCardId strength from the cemetery on point updates,
  so publish changes to that display immediately. An open legacy right-click
  list is local and may require reopening. It sends no request to the server.
- **Verification** ZoneUpdateTests, SpectatorProtocolTests, AisRecorderTests
  and HeadlessFastModeTests cover both seats, interruptions, state and wire
  boundaries. ReconnectRegression fills a packet before a deck-to-cemetery
  move. For size comparisons use real ClientPlayer buffers and serialize both
  SignalR streams. A fixture without packet rollover can count fewer views.

## Spent leader in reconnect and spectator snapshots

- **Symptom** Reconnecting or joining a view after a leader play could throw
  ArgumentOutOfRangeException while constructing the board.
- **Cause** Both board DTO builders indexed the empty leader slot even though
  IsPlayersLeader was false. Unity still reads the leader's faction.
- **Fix** LeaderView uses the live slot when present, otherwise a display
  status from the starting leader and saved appearance. Availability stays
  separate. Never restore a spent card to the physical slot.
- **Prevention** Keep player and spectator full and cards-only views aligned.
- **Verification** ReconnectRegression checks all four paths after a real
  Foltest play and verifies the private deck and empty physical slot.

## Hand destination and point of view

- **Symptom** Amnesty (70115) used to give its caster the one-power enemy
  unit despite the rule returning it to the opponent.
- **Cause** ShowCardMove resolves RowToList relative to the moved card's
  PlayerIndex. EnemyHand on an enemy target selects the caster's hand.
  LogicCardMove then assigns the destination controller to the card.
- **Fix** Amnesty uses MyHand on the selected enemy unit, after toggling its
  lock and setting current power to one. The shared move contract is unchanged.
- **Prevention** Check both physical hand lists and the moved unit's
  PlayerIndex. A normalized MyHand row alone cannot distinguish the owners.
- **Verification** AmnestyTests exercises RoundPlayCard in both seat orders,
  checks the returned object, hand counts, power and both lock transitions,
  and excludes Spying, Gold and friendly units.

## Verification discipline

- Symptom: reports conflate remaining lock with all status being retained, or
  infer resurrection cleared a Boost already removed by earlier cemetery entry.
- Cause: Repair, unlocking, raw movement, Play and Resurrect are different paths;
  individual cards explicitly combine them and may add their own effects.
- Fix: identify the concrete helper and card, then distinguish each field's
  change. Do not modify a shared helper merely to match an assumed universal
  zone-reset rule.
- Prevention: test ordinary lifecycle transitions as well as deliberately marked
  synthetic states; report which is being tested. Preserve permanent power and
  counter assertions, and verify explicit card-level Repair calls separately.
- Verification: ZoneTransitionStateTests covers Repair's optional unlock,
  cemetery cleanup, Summon, Resurrect to board/deck/Stay, failed full-row revive,
  raw zone moves, direct Play versus Decoy, Pavetta, Nenneke, Swap, and retained
  Strengthen/Weaken. SeptemberThirteenthSmugglerTests additionally proves live
  resurrection listeners react to Smuggler's deck destination without Deploy.
