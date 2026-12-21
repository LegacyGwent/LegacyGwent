# Operations

Last verified: 2026-12-21

## Game login and replacement audits

- On each service's own Mongo instance, use `gwent_audit.logins` for game
  sessions. Filter by exact `UserName` and UTC time, sorting by `AtUtc`
  descending. The separate audit database stays out of game-data sync. The
  TTL index expires events after 30 days. Keep raw IPs in operator-only tools.
- `RepeatLogin` means valid credentials met an existing session. `Replaced`
  confirms removal by that login, and `Login` confirms session admission.
  Link these with the random audit SessionId and PreviousSessionId. A closed
  session emits SessionEnded unless replaced. GameResumed records a successful
  in-match restore. Requests for profile data never replace a game session.
- SameConnection compares the actual SignalR connections. IP is the socket
  peer, with IPv4-mapped addresses normalized. Shared or changed IPs alone
  cannot establish identity. Mongo outages are retried off the game path.
  Queue overflow or abrupt process loss can leave gaps. Verify both indexes
  and event writes after deployment.

## Stable DIY

- Service: `card-diy.service`.
- Public port: 5005.
- Working directory: `/usr/share/card-diy/publish`.
- MongoDB: loopback 28020; logical databases `gwentdiy` and `Web`.
- This legacy service has no dedicated health endpoint: `/healthz` currently
  falls through to the HTML home page. Use HTTP 200 plus unchanged service PID
  and lifecycle state when proving it survived an isolated DIY-AI deployment.
- Do not restart or reuse these resources for DIY-AI work.

## DIY-AI

- Service: `card-diy-ai.service`, public port 5010.
- Mongo service: `mongod-diy-ai.service`, loopback 28021, logical databases
  `gwentdiy` and `Web`, data directory `/var/lib/mongodb-diy-ai`.
- Releases: `/usr/share/card-diy-ai/releases/<commit>` with atomic `current`
  symlink switching.
- Releases contain a self-contained `linux-x64` .NET 10 host. systemd invokes
  `/usr/local/sbin/run-card-diy-ai`, which executes `Cynthia.Card.Server`; its
  temporary `/usr/bin/dotnet` fallback keeps pre-migration releases usable for
  atomic rollback until they age out.
- Self-contained is not libc-independent. The publish requires glibc 2.27 or
  newer and `deploy.sh` rejects older hosts before switching releases. The
  current Debian 9 host reports glibc 2.28, but Debian 9 itself is outside the
  official .NET 10 support matrix.
- The host's ICU 57 is too old for .NET 10. Keep both
  `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` and
  `DOTNET_SYSTEM_GLOBALIZATION_PREDEFINED_CULTURES_ONLY=0` in
  `/etc/card-diy-ai.env`: the second setting lets legacy NLog construct its
  `en-US` format provider while all culture data remains invariant.
- **Symptom** Health returns 200 while AIS admission fails loading
  `libonnxruntime.so` on the legacy AI host. **Cause** Debian 9 has
  CXXABI_1.3.10. ORT 1.32.0 requires 1.3.11 for aligned allocation.
  **Fix** Verify Debian bullseye's signed package index for
  `libstdc++6_10.2.1-6_amd64.deb` (SHA-256
  `5c155c58935870bf3b4bfe769116841c0d286a74f59eccfd5645693ac23f06b1`).
  Extract with `dpkg-deb -x` and install only the resolved shared object as
  root-owned `/usr/local/lib/card-diy-ai/gcc-10/libstdc++.so.6`.
  Install the reviewed `deploy/diy-ai/run-server.sh` at the AI launcher path.
  **Prevention** Keep the library private to the ONNX launch branch after
  sudo drops privileges. Avoid system package replacement or global loader
  changes. Normal release deployment does not update this launcher.
  **Verification** Load the published ORT library as the service account,
  then confirm an AIS challenge completes and the process uses this library.
- Deployment command: `/usr/local/sbin/deploy-card-diy-ai`.
- Before the first .NET 10 deployment, copy `deploy/diy-ai` from the exact
  release candidate to the host and run `prepare-net10-host.sh` as root. It
  installs the new deploy script, launcher, unit, and globalization setting
  without restarting the current service. Only then may the .NET 10 commit
  reach auto-deploy.
- Health check: `http://127.0.0.1:5010/healthz` and public equivalent.
- Deployment keeps five releases and restores the previous symlink when health
  verification or the candidate restart fails. It verifies the restored
  release too and stops the service if even rollback cannot become healthy.
- A normal service stop can cancel `ScheduledEventService` and emit a single
  `TaskCanceledException`; correlate it with systemd lifecycle timestamps.
  Error markers after the new process begins are the deployment signal.
- Symptom: the client cannot fetch announcements or connect to 5010, and
  `card-diy-ai.service` is `inactive (dead)` with exit status 0.
- Cause: on October 4 the initial powder backfill repeatedly raised managed
  `OutOfMemoryException`; `BackgroundServiceExceptionBehavior.StopHost` then
  ended the host cleanly, so systemd's previous `Restart=on-failure` did not
  restart it. Production DI also registered `IMongoClient` as transient while
  the singleton database service resolved it for every collection access.
  This client churn affects reward, premium, daily quest, and result paths;
  no heap capture is available to attribute all memory growth to it.
- Fix: share one `IMongoClient` for the host lifetime and set the AI unit to
  `Restart=always`. Remove connection-string logging from client creation.
- Prevention: test the real `Startup` DI lifetime, not only fixtures that
  replace it with a singleton. A normal deployment does not install the unit:
  install the reviewed unit and `systemctl daemon-reload` separately.
- Verification: check 5010 `/healthz`, `systemctl show card-diy-ai -p Restart`,
  process RSS and Mongo connections over repeated backfill cycles; confirm
  5005 PID and service state are unchanged.
- Stable-to-AI database copy: `/usr/local/sbin/sync-card-diy-to-ai --execute`.
  It snapshots 28020 online, stops only `card-diy-ai`, backs up 28021 under
  `/var/backups/legacy-gwent/diy-ai-sync/<run>`, replaces both logical
  databases, and rolls back on restore or health failure. Preserve the reported
  run directory until the copied state has been accepted.
- Because stable MongoDB is a standalone process and remains online, the dump is
  best-effort rather than a transactional point-in-time snapshot. Check the
  recorded source drift files and compare collection-count digests afterward.

## GitHub Actions

- `DIY-AI CI` builds the full server solution (including AITest, ConsoleTest,
  and Server.Tests) with .NET 10, executes the server compatibility tests,
  validates a self-contained Linux publish, and smoke-tests the
  `runtime-deps:10.0` image with MongoDB 4.4.
- The legacy .NET workflow excludes `diy-ai` to avoid duplicate server builds.
- Desktop Unity CI runs automatically only when Unity or Common sources change;
  same-branch superseded builds are cancelled. It remains manually dispatchable.
- `DIY-AI Deploy` uses `actions/setup-dotnet@v4` with `10.0.x`, publishes
  self-contained `linux-x64`, uploads through dedicated account `card-deploy`,
  activates atomically, and verifies 5010 from the target host through the
  authenticated SSH channel.
- The self-contained archive can exceed 100 MB. On September 24, GitHub's
  runner-to-host `scp` was still progressing when the 30-minute deploy job
  limit cancelled it, leaving the old release healthy. The deploy job now has
  60 minutes; check remote upload size before treating a long upload as stuck.
- A normal `diy-ai` push reaches deployment only through the `deploy` job in
  `DIY-AI CI`, after both `server` and `policy` succeed. The deploy workflow is
  reusable and manually dispatchable, but it has no independent push trigger.
- Secrets live in GitHub Environment `diy-ai`; never record their values.
- The Environment uses a custom deployment branch policy allowing only
  `diy-ai`, so other branches cannot consume its deployment credentials.
- Pin SSH host keys through `DIY_AI_SSH_KNOWN_HOSTS`; do not run `ssh-keyscan` in
  delivery because it opens enough connections to trip SSH rate limiting.

## SSH guard

- Chain `CODEX_SSH_GUARD` remains active on port 22.
- Current threshold is per source: the 30th new connection within 60 seconds is
  dropped. There is no permanent DROP for the former suspect/office IP.
- Rules are persisted through `netfilter-persistent` or `/etc/iptables/rules.v4`.

## Maintainer SSH access

- This workstation uses the dedicated Ed25519 key
  `%USERPROFILE%/.ssh/legacygwent_codex_ed25519`; its public fingerprint is
  `SHA256:iuKo+4HhU/kbYYsKZWEWjLpr3aT/rduMiWKOqAOfvoo`.
- `%USERPROFILE%/.ssh/config` maps `Host cynthia.ovyno.com` to user `root`, that
  identity file, and `IdentitiesOnly yes`. The server password was not changed.
- Verify non-interactively with
  `ssh -o BatchMode=yes root@cynthia.ovyno.com`. Never store the private key,
  password, or an SSH session transcript in the repository.
