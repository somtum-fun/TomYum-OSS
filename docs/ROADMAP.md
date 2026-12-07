# TomYum Roadmap

_Last updated: 2026-12-07 (version 1.5.0)._ .NET 10; used in production for stable, lazer and the website.

`0.5.0` is the first **stable** release. `0.6.0` to `1.0.0` are small fixes and growing up:
scaling, object storage, Kubernetes, and a core generic enough for anyone's server. How each feature
works is in its own page under `docs/` and on [docs.somtum.fun](https://docs.somtum.fun); the history of
how it was built is in git.

Legend: `[ ]` todo · `[~]` in progress · `[x]` done · ⏸ deferred by decision.

## Versions
- `0.1.0-dev` (2026-07-07): `.osu` cache, pp sidecar, database migrations, the plugin host.
- `0.2.0-dev` (2026-10-01): lazer and the website (osu-web) as accounts and scores, moderation and the
  staff panels, anti-cheat hooks, IRC, bot accounts, BN/NAT tools, maintenance mode, support tickets.
- `0.3.0-dev` (2026-10-03): old clients, Relax/Autopilot with Akatsuki pp, pp reworks from the admin
  panel, monitoring, metrics as a plugin, tickets from any IMAP mailbox.
- `0.5.0` (2026-10-12): the first stable release. Old clients finished (every build from 2008 to 2015, with TCP
  bancho for the oldest); stable sessions fixed (one client per account, no "already logged in", idle
  sessions ended); ranking rules (days in qualified, an inactivity rule); no server's names in core
  defaults; a security review of the whole server and its fixes (2026-10-11/12).
- `0.5.5` (2026-10-14): security fixes. Following a match from the tournament client is for staff, the
  Tournament Committee (the website's `tc` group) and the room's own players, and its watchers never get the
  room's password; wrong passwords count per account and address, so nobody can lock a player out by
  guessing their name; `#announce` is staff-only; `X-Real-IP`/`CF-IPCountry` are only believed from your
  own proxy (a loopback or private-network address); the website's blocks and "friends only" apply to
  in-game private messages.
- `0.6.0` (2026-10-25): a bigger plugin API (command options, commands as a user, accounts, chat, replays,
  beatmaps, pp, rulesets, a state store, a scheduler; feed events for scores, medals, registrations, status
  changes, reports, chat and server errors; a player message on vetoes); custom lazer rulesets from
  rulesets.info, ranked by score (with osu-web-tomyum); lazer scores must fit their map (judgements,
  combo, play time).
- `0.7.0` (2026-10-28): lazer Relax/Autopilot plays count like stable's: pp from the play's own mods (a
  DT's own speed, Difficulty Adjust's settings) and judgements, accuracy as lazer shows it, a player's best
  and ranked score as stable submissions do, and the score their client gave; Relax/Autopilot boards with
  lazer mods' settings, every country in their rankings, profile best lists on maps that give pp, and their
  "achieved rank" activity again, while the website's #1s and placements count vanilla plays only; everyone's
  pp per mode and day (`pp_history`, for a profile's pp graph); `/pp-if-ranked`; converts' star ratings in
  the website's `osu_beatmap_difficulty`; custom rulesets' mods (`/custom-rulesets/mods`) and no osu! pp for
  their plays; pre-2024 lazer builds' scores processed; fixes (an osu! lookup that didn't answer isn't
  remembered as an unsubmitted map, two requests storing the same new map, one set import at a time, Last.fm,
  over-long staff log text).
- `0.7.1` (2026-11-01): password checks no longer hold a thread (one Redis batch), a Redis timeout no
  longer fails a login or score, bcrypt held to half the cores; StackExchange.Redis 3, ppy rulesets
  2026.1026.0, security updates to the packages and infrastructure.
- `0.9.0` (2026-11-23): the last series before `1.0.0` ([CHANGELOG.md](../CHANGELOG.md)). Pla-ra (pp for custom
  rulesets); beatmaps stored whole with a sync of newly ranked maps, mirrors set in the admin panel with failover;
  the rankings' inactivity rule from the admin panel; performance fixes from load tests; Redis and Elasticsearch
  passwords and a database account with rights on the app's databases only.
- `1.0.0` (2026-12-01): the first stable release ([CHANGELOG.md](../CHANGELOG.md)). Tournament referees, limits under
  load and abuse, score submission about 3x faster under load (global ranks batched), sturdier background jobs. SemVer
  from here on.
- `1.3.0` (2026-12-01): cluster mode (several TomYum nodes behind one address, through Redis), the VM cluster tool,
  a two-node test kit, and Kubernetes manifests for N nodes.
- `1.4.0` (2026-12-01): cluster mode works across nodes in the game too (chat, spectating, multiplayer; 1.3.0's handlers
  stayed per node), one-script node joins (`deploy/cluster/join.sh`), the k8s manifest starts as shipped, and a
  `PlayerLogoutEvent` for plugins. Checked on k3s (3 nodes) and with `deploy/cluster-test`.
- `1.5.0` (2026-12-07): `ppy.osu.Game` `2026.1204.0` pp update, AI-generated beatmap detection and BN/NAT handling,
  Relax/Autopilot `BoardPp` and `rankChange`, `tomyum.stable-spectate` 0.2.1 cluster/live-frame fixes, `PerformanceIndexes`
  and security/proxy/IRC/Pla-ra hardening, `deploy/cluster` `images`/`rework` commands, and Redis DB 1 cache isolation.
- `1.2.0` (2026-12-01): plugins can end a stable session (and refuse that build for an hour) and see each player's
  client; plugin routes know lazer players; sign-up routing and new-device wording fixes.
- `1.1.0` (2026-12-01): object storage (S3-compatible and Azure Blob), custom medals, an update check against GitHub
  Releases, a mod filter for leaderboards and bests, fixes (first-score races, running without a database).

## 0.6.0 – 1.0.0: small fixes, scaling, a generic core
- [ ] Small fixes from production.
- [ ] Scaling, stage by stage (stop at the first that's enough; one 4 vCPU/8 GB VM holds a few hundred
      daily players):
  - [ ] Scale up: a bigger VM, more osu-web workers, MySQL buffer pool, Elasticsearch heap.
  - [ ] Split the stack: MySQL and Redis on their own or managed; Elasticsearch, the score indexer and
        the pp sidecar on a workers VM.
  - [ ] Copies of what's stateless (osu-web, pp sidecar, workers) behind a load balancer.
  - [x] Bancho on many nodes (1.3.0, cluster mode): online state, channels, matches and spectating across nodes
        through Redis; background jobs on one node (a Redis lock); `deploy/cluster` for VMs (docs/scaling.md).
  - [x] Kubernetes: `deploy/k8s` runs N TomYum nodes (1.3.0; TomYum only, the rest of the stack is yours to add).
- [x] Object storage for replays, screenshots and custom beatmaps: S3-compatible stores (AWS S3, R2, MinIO, B2,
      Wasabi, OVH) and Azure Blob, routed per asset type (docs: object storage).
- [x] Custom medals: players ask, the Medal Team approves, bancho.py's rule language (docs: custom medals).
- [x] The remaining plugin events (`ScoreSubmitting` with a veto, `ChatMessage`).
- [ ] Server-specific behaviour behind plugins or settings (welcome texts, store, maintenance texts,
      ticket categories, the Relax/Autopilot pp source, custom medals); no server names or addresses in
      code, docs or defaults.
- [ ] Docs for operators and contributors. Done: a changelog per version (CHANGELOG.md, from 0.9.0), a licence
      review of what's bundled ([third-party-packages.md](third-party-packages.md)).
- [x] Then `1.0.0`; afterwards SemVer: breaking changes bump the major version.

## Working rules
- Commit every slice (revertable). Test every slice. Warnings are errors.
- Every feature ships a page in `docs/` (or updates one) and updates this roadmap.
