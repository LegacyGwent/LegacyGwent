# Knowledge index

Last verified: 2026-12-21

Read this file first, then load only the rows relevant to the task.

| Task signal | Reference | Scope |
| --- | --- | --- |
| Components, source ownership, runtime flow | [architecture.md](architecture.md) | Repository layout and component boundaries |
| Accounts, cards, decks, AI, matchmaking | [business-rules.md](business-rules.md) | Verified gameplay and domain behavior |
| Season notifications, offline backlog, acknowledgement loops | [account-messages.md](account-messages.md) | Account ownership, monotonic IDs, atomic queues, Unity async dispatch |
| Blacklist, ordinary/premium card rows, deck counts | [deck-editing.md](deck-editing.md) | Identity-based bans, shared copy limits, package-aware presentation |
| Card identity, selected DIY effects, balance variants, generate rules | [card-rules.md](card-rules.md) | Verified card-specific behavior |
| August 5-6 Monster card batches | [monster-batches-august-2026.md](monster-batches-august-2026.md) | Restored pool, effects, and edge conditions |
| August 6 Nilfgaard/global card batch | [nilfgaard-batch-august-2026.md](nilfgaard-batch-august-2026.md) | Restored pool, effects, rounding rule, and regressions |
| August 7 Northern Realms/global card batch | [northern-realms-batch-august-2026.md](northern-realms-batch-august-2026.md) | Restored pool, delayed effects, armor transfer, and lock timing |
| August 13 card batch | [august-13-batch-2026.md](august-13-batch-2026.md) | War Council Truce split, Cerys discard lifecycle, Living Armor rarity |
| August 30 card batches | [august-30-batch-2026.md](august-30-batch-2026.md) | Egmond/Coën timing, visible Countdowns, Queen Adalia, Dandelion character tags |
| September 2 card batch | [september-2-batch-2026.md](september-2-batch-2026.md) | Targeted selections, lethal Banish timing, Crew, Countdown, and generated-card power checks |
| September 5 card batch | [september-5-batch-2026.md](september-5-batch-2026.md) | Alp strongest drain, Swamp Rain repeats, Milaen Ambush damage, Sihil selection, and localized options |
| September 7 card batch | [september-7-batch-2026.md](september-7-batch-2026.md) | Split Draug variants, intrinsic-spy filtering, wounded Mad Charge, and token reminder |
| September 11 card batch | [september-11-batch-2026.md](september-11-batch-2026.md) | Blade kill/banish timing, successful Sigvald resurrection counter, exact Dandelion hand play, and leader metadata |
| September 13 card batch | [september-13-batch-2026.md](september-13-batch-2026.md) | Smuggler resurrection clarification and Ulle baseline/superseded counter |
| September 14 card batch | [september-14-batch-2026.md](september-14-batch-2026.md) | Iris Truce counter, Ulle duel cost, Nenneke resurrection, Nilfgaard deck damage, Rience/Ramon and art |
| September 15 card batch | [september-15-batch-2026.md](september-15-batch-2026.md) | Gascon movement, Crow engines, Axel Three-Eyes, deck-power filters, and Draug replacement |
| September 24-25 card batches | [september-24-batch-2026.md](september-24-batch-2026.md) | Soldier-count damage, initial Armor restoration, Egmond repeat timing, Gaunter guesses, Witcher selection, and Cat School row-count effects |
| September 27 card batch | [september-27-batch-2026.md](september-27-batch-2026.md) | Raffard's Vengeance Countdown/Crew order, art IDs, and identity/category corrections |
| September 29 card batch | [september-29-batch-2026.md](september-29-batch-2026.md) | Gaetan/Brehen pre-damage row counts, concealed Ambush, servant Conceal timing, and Ophelie power |
| October 7 card batch | [october-7-batch-2026.md](october-7-batch-2026.md) | Egmond timer, Cat School snapshot/damage, and exchange exclusions |
| October 12 card batch | [october-12-batch-2026.md](october-12-batch-2026.md) | Restored Cultist, transform facts/current-state copies, actual-loss Artis, and named DIY effect imports |
| October 24 card batch | [october-24-batch-2026.md](october-24-batch-2026.md) | Delayed movement damage, countdown chains, Vampire destruction, and local art delivery |
| November 14 cards, cemetery countdown visibility | [november-14-batch-2026.md](november-14-batch-2026.md) | Dryad selection/original copies, offboard status publication, and Cerys full-board retry |
| Zone changes, state reset, unlocking, replay and return-to-deck | [zone-state-transitions.md](zone-state-transitions.md) | A-H transition matrix, Repair versus Resurrect, preserved power/counters, and card-specific exceptions |
| Deployment, landing, damage, shield, duel, repeated effects | [gameplay-lifecycle.md](gameplay-lifecycle.md) | Server gameplay pipeline and timing boundaries |
| Complex card effects, headless matches, deterministic scenarios | [testing.md](testing.md) | Isolated in-process gameplay tests and fixture |
| Offline BO3 stress, HeadlessFastMode, parallel seeds | [headless-benchmark.md](headless-benchmark.md) | Benchmark CLI, timing boundaries, failure replay and pending-card isolation |
| Public tensors, EntityNet, IPC, PFSP or blind BO3 validation | [neural-training.md](neural-training.md) | Offline standard-only collection, safety checks and evaluation |
| Multi-generation QD, joint training, BT qualification and frozen A/B/C exams | [quality-diversity.md](quality-diversity.md) | Offline evolution, selection, audits and recovery |
| Offline v2 coevolution, CPU observer and frozen package comparison | [overnight.md](overnight.md) | Launch, monitoring, resumption and evidence |
| Versioned ais opponents, private replays and challenge board | [neural-serving.md](neural-serving.md) | CPU export, admission, visibility and local verification |
| Card-batch publication, preflight, repeated CI | [release-preflight.md](release-preflight.md) | First-push gates and release-loop prevention |
| Card-pool reset, retirement, deck-code compatibility | [card-pool-migrations.md](card-pool-migrations.md) | Immutable map ordering, classification, data migration |
| Windows setup, local server, MongoDB, Unity | [development.md](development.md) | Reproducible local workflows |
| Linux server, SSH, systemd, CI/CD, rollback | [operations.md](operations.md) | Stable and DIY-AI operations |
| Runtime packages, vulnerability audits, upgrade paths | [dependencies.md](dependencies.md) | Supported pins and phased security upgrades |
| Unity startup, runtime localization, platform launch | [unity-pitfalls.md](unity-pitfalls.md) | Unity runtime root causes and verified remedies |
| Android login, IL2CPP AOT, ambiguous rebuilt APKs | [android-login.md](android-login.md) | Exact missing generic signatures, shared converters, device and delivery acceptance |
| Unity CI, packaging, versions, release artifacts | [unity-release-pitfalls.md](unity-release-pitfalls.md) | Unity release root causes and verified remedies |
| Local premium build, long Windows paths, old Java keystore formats | [local-premium-packaging.md](local-premium-packaging.md) | Short-path retry and identity-preserving JKS conversion |
| Premium source delivery, package capabilities, Android variants | [premium-delivery.md](premium-delivery.md) | Versioned sources, standard/premium contracts, signing and verification boundaries |
| Editor premium cards stop after resource edits, missing cache, source preview | [premium-editor-readiness.md](premium-editor-readiness.md) | Automatic Editor source fallback, readiness checks and real playback acceptance |
| Branches, worktrees, PR integration, workflow triggers | [integration-pitfalls.md](integration-pitfalls.md) | Integration drift and automation traps |
| Other failure, confusing symptom, known trap | [pitfalls.md](pitfalls.md) | Cross-cutting root causes and verified remedies |
| Website, Blazor, local preview failure | [website-pitfalls.md](website-pitfalls.md) | Website-specific symptoms and verified remedies |
| Why the current approach was selected | [decisions.md](decisions.md) | Active architectural decisions |

Maintenance rule: rewrite a canonical reference when knowledge changes. Split a
file at 200 lines or 16 KiB and add each replacement directly to this table.
