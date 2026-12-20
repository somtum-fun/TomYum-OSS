# Changelog

TomYum follows [Semantic Versioning](https://semver.org) from 1.0.0 on. Versions before 0.9.0 are summarised in
[docs/ROADMAP.md](docs/ROADMAP.md#versions).

## Unreleased

### Added
- **Pla-ra v2 & custom ruleset profiles:** added `osu!space` (`osu.Game.Rulesets.Space`) and `keybosu!` (`osu.Game.Rulesets.Keybosu`) profiles, host assembly resolution for rulesets built against newer lazer tags, `NF` pp support on `sentakki`, and dedicated bullet-dodging rules (`Dodging` on `bosu` and `touhosu`: `√rate` speed scaling, `0.97^hits` per-hit penalty, and a 2,000-note length bonus cap).
- **Ordered download mirror fallback:** `BeatmapMirrorPool.DownloadMirrors` exposes all enabled download mirrors in priority order, and `DirectEndpoints` tries them sequentially with `X-No-Fallback: 1` when proxying legacy plain-HTTP downloads.

### Fixed
- **Pla-ra sidecar verification & progressive memory usage:** `PlaraService` now requires `judged == claimed` on passes, caps claimed accuracy by the ruleset's `ScoreProcessor`, validates `.osu` MD5 `checksum` when provided, and avoids `O(N^2 log N)` allocations in `PlaraDifficultyCalculator.CreateDifficultyAttributes` during `CalculateTimed()`.
- **Local DB & mirror-pool `osu-search-set.php` fallback:** `DirectEndpoints.HandleSearchSetAsync` now resolves already-imported official sets directly from the local database (avoiding mirror 429s on `/np` and `osu://b/` links) and falls back through `IOsuApiClient` before `Direct:MirrorBaseUrl`.
- **Inactive players in `/top` & unranked `#1` check:** `OsuWebCommunity.GetRankingAsync` and `GetRankedCountAsync` apply `RankingInactivity`, and `TookFirstPlaceAsync` ignores unranked (`s.ranked = 0`) plays.
- **Sandboxed mobile MAC-hiding adapter hashes:** `ClientHashMatch` treats dot-only adapter lists (`md5(".")`..`md5("." * 64)`) from Android 11+ / iOS / sandboxed clients as meaningless so unrelated mobile devices do not collide on `adaptersMd5`.
- **Production Caddyfile lazer screenshots:** `deploy/production/Caddyfile` excludes `/ss/<id>/<hash>` from `@tomyum` so osu!lazer web screenshots route to `osu-web`.

## 1.5.2 (2026-12-15)

### Fixed
- **Unranked `ModRelax` (`RX`) `perfect_timing` handling:** lazer and custom-ruleset `RX` plays with `perfect_timing: true` are now forced unranked (`ranked = 0`, `pp = null` / `0 pp`) across `LazerScoreJson`, `RoutingPerformanceCalculator`, `LazerRelaxImport`, `PpIfRanked`, `TomYum.Plara`, and `deploy/score-processor/TomYumRankedMods`.
- **2B / Aspire beatmap object-count & combo check:** `ScoreChecks.MapProblem` and `ScoreSubmissionEndpoint` now re-check against raw `.osu` `[HitObjects]` counts (`OsuObjectCounts`) when mirror/lazer decoders drop negative or astronomical-length Aspire sliders, preventing false score rejections on stable.
- **Total registered player count:** `OsuWebCommunity.GetServerNumbersAsync` now counts all registered accounts (`user_id <> 1`), matching website registration totals.
- **`pp-updater` container-only host compatibility:** `deploy/pp-updater/updater.py` now skips the bare-host `dotnet build` precheck when the host has no installed .NET SDK and builds inside Docker instead.
- **Docker build context size:** `.dockerignore` now excludes `deploy/*` (keeping `deploy/docker/`), `sidecars/`, and `plugins/` from the server image build context.

## 1.5.1 (2026-12-10)

### Added
- **Relax/Autopilot Difficulty Adjust (`DA`) pp support:** `HttpPerformanceCalculator` and `pp-sidecar` (`akatsuki-pp-rs`) now pass and apply `DA` (`circle_size`, `approach_rate`, `overall_difficulty`, `drain_rate`) overrides across all rulesets, with an explicit mod allowlist and response echo check so unmodeled lazer mods return `0 pp` instead of unadjusted pp.
- **Lazer mod acronym filtering on Relax/Autopilot leaderboards:** `/_admin/mode-scores` now supports `modAcronyms` filtering against `Score.LazerScore` JSON.

### Fixed
- **Restricted lazer scores on leaderboards:** `OsuWebScoreMirror.GetLinkedScoreIdsAsync` now queries `osu.scores` directly so restricting or unrestricting a player re-indexes both mirrored stable and native lazer scores in search.
- **Concurrent beatmap import race:** `BeatmapRepository.UpsertAsync` now serializes concurrent imports of the same beatmap id to prevent `Duplicate entry ... for key 'beatmaps.PRIMARY'` errors.
- **osu! API v2 OAuth resilience:** `OsuApiV2Client` now invalidates cached tokens and retries once on `401`, with a 5-minute backoff on `oauth/token` `401` failures.
- **Plara OOM guard:** `PlaraDifficultyCalculator.JudgedObjects` caps judged objects at 500,000 and sorts in-place to prevent out-of-memory errors on high-object-count custom ruleset maps.

## 1.5.0 (2026-12-07)

### Added
- **AI-generated beatmap handling:** automatic detection on custom beatmap uploads (`AiMapDetector`), blocking `Qualified`/`Ranked`/`Loved` across `!map`, staff status changes, and `/_admin`, allowing `Approved` for NAT/full BNs, and hiding AI-marked sets in `/web/osu-search.php` unless opted in.
- **Relax/Autopilot boards & rankings:** `BoardPp` migration and backfill so Loved and Qualified boards rank by pp (shown without awarding profile pp), `rankChange` against 30 days ago on Relax/Autopilot rankings, and ranking inactivity cutoff applied to mode stats and rank history snapshots.
- **Beatmaps & stats:** imported beatmaps preserve osu!'s explicit-content (NSFW) flag with one-off backfill; `POST /_admin/stats/backfill` fills play count, total score, and ranked score for players imported with pp only; `ClientVerification:LegacyVerifyUrl` lets pre-2016 builds use a classic verification page.
- **`deploy/cluster` & `deploy/gateway`:** `tomyum-cluster images` and `rework` commands, `deploy --image`, secondary-node `tomyum-discord` mount without a bot token, `pp-updater` cluster guidance, and gateway TCP bancho ports (`13380-13384`).

### Changed
- **Performance library:** updated `ppy.osu.Game` from `2026.1026.0` to `2026.1204.0` and `score-processor` to `0ac4100`.
- **Production compose & proxy hardening:** isolated `osu-web` cache on Redis DB 1 so `cache:clear` preserves sessions, hardened Caddy proxy headers and `osu-web` cookie/camo defaults, and added `PerformanceIndexes` database migration.

### Fixed
- **Live stable-to-lazer spectating (`tomyum.stable-spectate` 0.2.0 / 0.2.1):** multi-node cluster merge, end-of-play beatmap preservation, hiding loud BanchoBot when a real lazer watcher joins, immediate Redis wake, pause/pass tracking, and re-announcing lazer watchers until stable registers them.
- **Security & stability hardening:** fixed `LegacyPackets` integer overflow, `PasswordGuesses` cross-IP spray accounting, `.osz` streaming unpack size caps, `/web/osu-search.php` page clamp, failed-play score cap, `PacketBudget` for `SpectateFrames`, `GatewayLink`/`IrcSession` IP propagation + 45s registration timeout + private `#mp_` match guards, `HostPlayerView` restricted filter, chunked plugin HTTP bodies, and `TomYum.Plara` outbound download/SSRF guards + optional API key.
- **Beatmap mirror & pp sidecar:** fetch set metadata (`/api/v2/s/{id}`) when mirror `/b` or `/md5` omits the nested `set` object, cap leaderboard beatmap lookups at 15s, return clean 404 when `.osu` files are missing, return 5xx from `pp-sidecar` on NaN/infinite results instead of null JSON, and add Touch Device fallback detection for close-circle maps.

## 1.4.0 (2026-12-01)

### Added
- Plugins: `PlayerLogoutEvent` when an osu!stable or IRC session ends, once, with why (`logout`, `timeout`,
  `kicked` or `relog`). Every way the server ends a session passes its reason.
- `deploy/cluster`: a new VM joins the cluster with one script (`join.sh join <token>`, the token from
  `tomyum-join token` on the main node: one use, 2 hours by default); a joined node can drain, rejoin or leave
  itself, and a drained node doesn't serve again after a reboot. The join key only runs `tomyum-join`'s fixed actions.

### Fixed
- `deploy/k8s` starts as shipped: the example storage provider (no bucket) stopped the server at startup; shared files
  are now a commented S3 example, the website's accounts a commented line. A startup probe gives the first start
  (database migrations) up to 5 minutes; nodes prefer one per machine; a commented LoadBalancer for IRC.
- Cluster mode: players on different nodes now reach each other everywhere, not only in private messages: channel
  messages, spectating (frames, joins and leaves, #spectator chat), multiplayer rooms (lobby, invites, host moves,
  room packets), and presence/stats requests. Before, 1.3.0 had the cluster plumbing but the game's handlers didn't
  use it. `deploy/cluster-test` passes again (20/20 channel, 3/3/3/3 spectating, 0 lost PMs).
- Every poll counts as a session's activity, an empty one too: a client that polled without packets for a minute was
  ended as idle.
- `deploy/cluster`: a cluster without plugin or file folders syncs a node's settings again (tar refused an empty
  archive); `front = caddy` without `lb_hosts` stops with a message instead of writing a broken Caddyfile.
- Tests: the osu-web schema has `tomyum_account_flags.banned_at`, so logins against it work (and the cluster test).

## 1.3.0 (2026-12-01)

### Added
- **Cluster mode: several TomYum nodes behind one address** (`Cluster:Enabled`, `Cluster:NodeId`, `Cluster:InternalUrl`;
  off by default, needs Redis). Each player's session lives on one node; Redis carries who's online where and a message
  bus between nodes. Across nodes: logins (one session per account), the user list and presence, PMs, channel chat
  (and IRC's NAMES/LIST), spectating, multiplayer rooms (lobby, joins, tournament clients, `!mp`), staff actions and
  disconnects, maintenance, map status overrides, custom medals, per-player limits, staff-uploaded images, score
  submission (passed on to the player's node), and the website's online list. A poll that lands on the wrong node is
  forwarded to its session's node; jobs that write shared tables run on one node, the leader, chosen through Redis
  and replaced within 30 s if it dies. Each player has a home node for their login. `/_admin/cluster` lists the nodes
  (machine, load, plugins, version, latency). docs/scaling.md has the design and the measured capacity; docs/scale-up.md
  says what to add when.
- `deploy/cluster/tomyum-cluster`: runs TomYum on several VMs on any cloud with one script over ssh (WireGuard mesh,
  the main node's stack, extra TomYum nodes, a workers node for search and the score queues, rolling deploys,
  Cloudflare DNS or a load balancer or a tunnel in front).
- `deploy/cluster-test`: two nodes, MySQL, Redis and a round-robin balancer on one machine, with a stable-client load
  test (`bancho_load.py`).
- `deploy/k8s`: TomYum as a StatefulSet of N cluster nodes (each pod's name is its node id) with a headless Service
  for forwarding between them; `deploy/k3s/README.md` updated.

## 1.2.0 (2026-12-01)

### Added
- Plugins: `IHostPlayerControl.EndSessionAsync(userId, reason, refuseSameBuild)` ends an osu!(stable) player's session;
  with `refuseSameBuild`, that account's logins on the same client version are refused for an hour with the reason as
  the login error (a different build gets in at once). `IHostPlayerView`'s players carry `ClientVersion` and
  `ClientKind` (`legacy` or `stable`).
- Plugin routes recognise a lazer player: `AuthenticatedUserId` is set from their login (`Authorization: Bearer`,
  checked against the website's signature, lazer's client and revocation), and `requireAuth` routes accept it.

### Changed
- A plugin can no longer replace the host's own services (`IHostPlayerView`, `IHostOnlineCounts`, `IHostMessenger`,
  `IHostSpectating`, `IHostPlayerControl`) with `PublishHostService`.
- The new-device messages always say "new device" and "your account" (never a bare "verified"); the login flow is the
  same.

### Fixed
- Every game sign-up (`POST /users` from the game) goes to TomYum, which passes lazer's form on to the website; a stable
  build that sent `Accept: application/json` was sent to the website and couldn't show its answer. All Caddyfiles.
- `deploy/k8s`: the storage default provider is `TOMYUM_storage__DefaultProviders__0` (a list); the old key was
  ignored.

## 1.1.0 (2026-12-01)

### Added
- **Update check**: once a day TomYum asks GitHub for its latest release (`Updates:Check`, on by default;
  `Updates:IntervalHours` 24; `Updates:Repository`). A newer one shows as a warning in the log, a banner on the
  website's admin panel and `UpdateAvailableEvent` for plugins, once per release; security releases are flagged. Only
  GitHub is contacted, and nothing about the server is sent.
- **Custom medals**: players ask for a medal on the website (name, description, hint, category, icon) with an unlock
  rule in bancho.py's condition language (`score.acc`, `score.mods`, `score.bmap.diff`, …); once the Medal Team approves
  it, the game awards it to stable plays at submission and to lazer plays when they're processed, with the in-game
  pop-up. Staff list them through `/_admin/medals`.
- **Object storage** for replays, screenshots and custom beatmap sets and media: any S3-compatible store (AWS S3,
  Cloudflare R2, MinIO, Backblaze B2, Wasabi, OVH) or Azure Blob Storage (a connection string, or the account name and
  key), routed per asset type (`storage:*`, off by default). The server keeps its own folders; the store holds a copy,
  uploaded in the background and fetched back when a file isn't on disk. Files already on a server are uploaded once
  when it's turned on. A slow or failing store never fails a request (10 s read deadline) or stops the server.
- The website's map leaderboards and a player's bests can be limited to plays with given mods
  (`OsuWebCommunity.GetBeatmapLeaderboardAsync` / `GetBestAsync`, `withMods`: up to 6 acronyms, all required), for
  plugins such as a Discord bot.

### Changed
- The score sanity pp line (`Scores:Sanity`) is off unless switched on.
- The production compose: the Pla-ra service (custom rulesets' stars and pp), our build of ppy's notification server
  (`tomyum/osu-notification-server:b0271b7-jwt`: ppy's `:latest` is Node 18 and `:master` breaks lazer's sockets;
  `setup.sh` builds it from osu-web-tomyum's `docker/notification-server/build.sh`), and the score indexer pinned by
  digest.
- The watchdog has no built-in Discord recipient: set `WATCHDOG_DISCORD_USER` (in `.env` or the environment); unset,
  the checks run and nothing is sent.

### Fixed
- A player's first scores in a mode arriving together no longer fail (HTTP 500) on their stats row, and a medal two
  scores earn at once no longer loses that score's other new medals.
- Running without a database (`DB=off scripts/dev-server.sh`) starts again; `scripts/dev-server.sh` is executable.
- The sample `config/tomyum.yaml.example` matches the settings the server reads.

## 1.0.0 (2026-12-01)

The first stable release: from here on TomYum follows Semantic Versioning.

### Added
- **Tournament referees**: `!mp make <name>` makes a room that stays open when empty until `!mp close`, run from its
  `#mp_<id>` channel (in game or over IRC) without taking a slot, with osu!'s referee commands (`settings`, `set`,
  `size`, `map`, `mods`, `team`, `move`, `lock`/`unlock`, `name`, `password`, `clearhost`, `timer`/`aborttimer`,
  `ban`/`unban`, `addref`/`removeref`/`listrefs`, `start`, `abort`, `host`, `kick`, `invite`). Referees may be any
  account, online or not; tournament client windows follow the room's lobby updates.
- `!moderated on` / `!moderated off` (osu!'s name for `!lock` / `!unlock`), with osu!'s replies; every channel lock
  change is logged with what made it.
- The `.osu` file cache is capped (`Performance:OsuCacheMaxMegabytes`, 5120 = 5 GB by default): the least recently used downloads
  go first, custom maps are kept.
- `/web/osu-title-image.php` and `/web/check-updates-legacy.php` for old clients (an empty answer instead of a 404,
  and never an update).
- **Limits under load and abuse**: per-session packet budgets (`Bancho:PacketBudget:Enforce=false` only logs), a
  memory budget for all sessions' outbound queues together (`Bancho:MaxQueuedMegabytesTotal`; the sessions furthest
  behind are ended first), TCP bancho connections per address (`Bancho:Tcp:MaxConnectionsPerAddress`, 64), IRC 16 per
  address, per-address limits on a few open web endpoints, and comments at 10 a minute per player. Private and
  loopback addresses aren't limited.
- Impossible score values (counts or combo no map has, a score past stable's range, Relax in mania, Autopilot outside
  osu!) are refused; accuracy can't overflow; pp is never NaN, infinite or negative, in any calculator.
- setup.sh points the search alias `scores` at the score indexer's index, so a new server's leaderboards work.

### Changed
- **Score submission scales**: the website's global ranks are recomputed every 10 s when something changed instead of
  after every score (about 3x the submissions a second in a load test, and no more deadlocks with the score
  processor); a leaderboard's names come from one query.
- Background jobs: a fault in one never stops the server, and Redis timeouts are handled like Redis errors.
- The replay is read only after the password checks out, and at most 8 MB.
- Website first places count ranked plays only, as the leaderboards do.
- Staff score removal only touches the moderated player's own scores.
- ppy's score processor of 2026-11-30, kept on game packages 2026.1026.0 (2026.1124.0 changes the legacy max-score
  estimate: move the server and the players' clients to a new lazer release together).
- Relax/Autopilot leaderboards give the whole board's size (lazer's "#3 of 120").
- Lazer sign-ups get the server's own country lookup when Cloudflare gives no country; Cloudflare's other location
  headers aren't passed on to osu-web.
- The plugin loader's loose sources skip `bin/` and `obj/`.

## 0.9.0 (2026-11-23)

The last series before 1.0.0: what's left for it is in [docs/ROADMAP.md](docs/ROADMAP.md).

### Added
- **Pla-ra**: stars and pp for custom lazer rulesets, the same on the server and in the game, with a pp calculator on
  the beatmap page; staff can rank a ruleset by score instead ([docs/plara.md](docs/plara.md)).
- **Beatmaps without osu! or a mirror in the way** ([docs/beatmaps.md](docs/beatmaps.md)): maps are kept whole
  (osu!'s status number and details) and newly ranked ones are synced every `Beatmaps:SyncHours` (6); lookups of
  ranked, approved and loved maps are kept in Redis for a day. Database migration `BeatmapLookupDetails` (two
  nullable columns on `beatmaps`).
- **Beatmap mirrors set in the website's admin panel**: lookup mirrors in order of priority, each at its own rate,
  passed over when one refuses or fails; a download mirror for `/d/`; each mirror's health shown. Without a list,
  `Mirror:*` and `Direct:*` as before.
- **The rankings' inactivity rule from the admin panel**: after how many days without a score a player is inactive,
  and whether inactive players are taken off the rankings or kept and greyed out.
- osu!lazer players watch osu!(stable) players (`tomyum-stable-spectate`, experimental), and the stable player sees
  who watches; someone not on stable can't be spectated from stable.
- Stable sign-ups checked by the website's email rules.
- The pp updater's `REDIS_CONTAINER`, for a server whose Redis isn't the stack's own.

### Changed
- Production: a password on Redis (`REDIS_PASSWORD`) and Elasticsearch logins (`ES_SECURITY`, `ES_PASSWORD`), both
  off until set; the database account has rights on the app's databases only (`mysql-narrow-grants.sh` for existing
  installs); MySQL's connection limit (`DB_MAX_CONNECTIONS`) and a cap on the score-statistics stream.
- Performance: connection pools capped (48 per database), spectators and online players found without scanning every
  session, the website's chat sent in batches, leaderboards that don't wait on osu! for stored maps.
- Redis is optional for a TomYum without the website.
- pp: a lazer rate mod is paid at its own speed (DT/NC below 1.5×).
- Builds no longer need `NuGetAudit=false`: AutoMapper stays on 13.0.1 (MIT) with its advisories suppressed, since
  nothing on the server maps with it.

### Fixed
- A score on a known map is no longer refused as one on an unknown map when osu! and the mirror don't answer.

### Docs
- [Beatmaps and mirrors](docs/beatmaps.md), [Pla-ra](docs/plara.md); a licence review of the packages the server
  ships ([docs/third-party-packages.md](docs/third-party-packages.md), [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)).
