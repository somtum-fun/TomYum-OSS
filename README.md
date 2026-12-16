# TomYum

![TomYum-OSS: an osu! server written in C#, for lazer, stable and many client versions](docs/assets/banner.png)

An extensible [osu!](https://osu.ppy.sh) bancho server written in C# / .NET 10, supporting **both** the
osu!stable and osu!lazer clients, from 2008's builds to today's.

## Technologies

- ASP.NET Core (.NET 10)
- MySQL 8.4 (EF Core + Pomelo 9)
- Redis
- Docker / k8s / k3s
- Caddy (edge + storage fronting)

## Progress

> Status: **used in production** (osu!stable, osu!lazer and the website on one account system).
> Version **`1.0.0`** (2026-12-01); [Semantic Versioning](https://semver.org) from here on. Docs:
> [docs.somtum.fun](https://docs.somtum.fun). What changed is in [CHANGELOG.md](CHANGELOG.md); what's next, in
> [docs/ROADMAP.md](docs/ROADMAP.md).

## Supported rulesets

| Ruleset | ID | ShortName (lazer) | osu!stable | osu!lazer | pp algorithm |
|---|:-:|:-:|:-:|:-:|---|
| osu! | 0 | `osu` | ✅ | ✅ | ppy's official calculator |
| osu!taiko | 1 | `taiko` | ✅ | ✅ | ppy's official calculator |
| osu!catch | 2 | `fruits` | ✅ | ✅ | ppy's official calculator |
| osu!mania | 3 | `mania` | ✅ | ✅ | ppy's official calculator |
| osu! (Relax) | 4 | `osu` + RX | ✅ | ✅ | [akatsuki-pp-rs](https://github.com/osuAkatsuki/akatsuki-pp-rs) (Akatsuki's `osu_2019` relax formula) |
| osu!taiko (Relax) | 5 | `taiko` + RX | ✅ | ✅ | akatsuki-pp-rs |
| osu!catch (Relax) | 6 | `fruits` + RX | ✅ | ✅ | akatsuki-pp-rs |
| osu! (Autopilot) | 8 | `osu` + AP | ✅ | ✅ | akatsuki-pp-rs |
| Custom lazer rulesets | 10+ | their own | – | ✅ | [Pla-ra](docs/plara.md), or ranked by score |

IDs follow bancho.py: Relax is the mode + 4 and Autopilot the mode + 8 (osu!mania has no Relax).
Relax and Autopilot have their own leaderboards, stats and rankings, ranked by pp, and lazer plays
with those mods count towards them too. Their pp comes from the `pp-sidecar` (`sidecars/pp-sidecar`).

### Custom rulesets

Lazer rulesets from [rulesets.info](https://rulesets.info) (sentakki, tau, Rush!, soyokaze, ...) can be played and
ranked too. Staff turn one on in the website's admin panel and pin a release of it: the website and the servers use
that release (its DLL checked against its SHA-256). Each gets an id from 10 up, with its own leaderboards, rankings
and profile stats.

They're ranked by **pp** from [Pla-ra](docs/plara.md), one calculator for every custom ruleset (the ruleset's own
difficulty and performance calculators where it has working ones, a shared model where it doesn't), the same on the
server and in the game. Staff can rank a ruleset by **ranked score** instead, per ruleset. Pla-ra is open source:
[somtum-fun/plara](https://github.com/somtum-fun/plara). More: [custom rulesets](https://docs.somtum.fun/features/custom-rulesets).

## Core features

* Login and in-game registration, one account for osu!stable, osu!lazer and the website
* Score submission and leaderboards (global, selected mods, friends, country), with replays
* Chat: channels, PMs, away messages, friends-only PMs, friends shared with lazer and the website
* BanchoBot with `!`-commands, and an IRC server (port 6667) for IRC clients and bots
* Multiplayer: lobby, rooms, the full match lifecycle, `!mp` commands, the tournament client
* Tournament referees: `!mp make` rooms run from their `#mp_<id>` channel (in game or over IRC) with osu!'s
  referee commands, without taking a slot
* Spectating (stable, and lazer through [osu-server-spectator](https://github.com/ppy/osu-server-spectator))
* osu!lazer: multiplayer, playlists, the daily challenge and Ranked Play (matchmaking)
* Server website: [osu-web](https://github.com/ppy/osu-web) with TomYum's changes ([osu-web-tomyum](https://github.com/somtum-fun/osu-web-tomyum))
* Support for non-standard modes: Relax and Autopilot, ScoreV2 in multiplayer
* Custom beatmaps (uploaded sets, graveyard, guest difficulties) next to the official ones
* osu!direct, favourites, screenshots, in-game comments, star ratings with mods
* Beatmap lookups that keep working when osu! or a mirror doesn't answer: maps stored whole, a sync of newly ranked
  ones, beatmap mirrors set in the admin panel with failover ([docs/beatmaps.md](docs/beatmaps.md))
* osu!lazer players can spectate osu!stable players (the `tomyum-stable-spectate` plugin, experimental)
* Beatmap hype and nominations on the website, with BN imports
* Achievements (medals)
* Rank snapshots (rank history for every mode)
* Seasonal backgrounds, uploaded from the admin panel
* Moderation: restrictions, silences, a chat log, score removal and staff panels on the website
* Anti-cheat hooks: hardware/client hash checks and alt detection; replay checks can be added as a plugin
* Bad scores refused: counts or combo no map has, scores past stable's range, impossible mod/mode mixes; pp is
  never NaN, infinite or negative
* Plugins: compiled `.dll` or loose `.cs`, with events, commands and HTTP routes

## Additional features

* Automated tests (unit tests, plus integration tests against a real MySQL)
* pp reworks from the admin panel, and an updater that keeps the pp libraries current
* Metrics for Prometheus (the `tomyum-metrics` plugin) and a watchdog that sends alerts by Discord DM
* Redis for caching and shared state
* Limits under load and abuse: per-session packet budgets, a memory budget for outbound queues, connections per
  address (bancho TCP and IRC), rate limits on open web endpoints
* Score submission that holds up under load (about 3x the scores a second of 0.9.0 in a load test), and background
  jobs that survive faults and Redis timeouts
* Docker Compose, k8s and k3s deployment, with Caddy in front
* Database migrations (EF Core)
* Nightly database backups
* A changelog made from the repositories' history on every deploy
* Email (sign-up verification)
* Several TomYum nodes behind one address (cluster mode through Redis; on VMs with `deploy/cluster`, or on
  Kubernetes/k3s with `deploy/k8s`): see [docs/scaling.md](docs/scaling.md) and [docs/scale-up.md](docs/scale-up.md)

## Building

### Prerequisites

- .NET SDK 10.0 (pinned in `global.json`)
- MySQL / MariaDB Server
- Redis Server

### Building

1. Clone the repository to your local machine.
```bash
git clone https://github.com/somtum-fun/TomYum-OSS.git
```
2. Navigate to the project directory.
```bash
cd TomYum
```
3. Restore the project dependencies.
```bash
dotnet restore TomYum.sln
```
4. Build the solution (warnings are errors).
```bash
dotnet build TomYum.sln
```
5. Run the tests.
```bash
dotnet test TomYum.sln
```

## Usage

### Running

1. Start local dependencies (MySQL + Redis).
```bash
docker compose -f deploy/docker/docker-compose.yml up -d mysql redis
```
2. Run the server host (health probe at `/health`).
```bash
scripts/dev-server.sh
```
This wraps `dotnet run` with the right environment (`ASPNETCORE_ENVIRONMENT=Development` so the
config loads, and the DB password injected to match the compose defaults). On a successful start
the log prints `Database schema up to date (...)`, confirming it is using MySQL rather than the
in-memory fallback. Pass `DB=off scripts/dev-server.sh` to run without a database.

TomYum routes by subdomain (`c`, `c4`, `cho` for bancho, `osu` for `/web/*.php`). Front it
with Caddy and point the subdomain records at your host — see `deploy/caddy/Caddyfile`.

### Website (osu-web)

The website is [osu-web](https://github.com/ppy/osu-web), run alongside TomYum on the same MySQL and
Redis, with Caddy splitting `osu.<domain>` between the two. See [docs/osu-web.md](docs/osu-web.md)
for setup and the plan for sharing one database. Moving an existing TomYum server with players onto
the website: [tools/MigrateToOsuWeb](tools/MigrateToOsuWeb/README.md); moving a bancho.py server
(bancho.py, bancho.py-ex, kawata.py) here: [tools/ImportBanchoPy](tools/ImportBanchoPy/README.md).
Running the whole stack on one machine to try it: [docs/local-testing.md](docs/local-testing.md).

### Deployment

Docker, k8s, k3s, and Caddy scaffolding lives under `deploy/`. Prebuilt multi-arch (`linux/amd64`, `linux/arm64`) images are published on every release:
- `ghcr.io/somtum-fun/tomyum-server`
- `ghcr.io/somtum-fun/tomyum-plara`
- `ghcr.io/somtum-fun/tomyum-gateway`
- `ghcr.io/somtum-fun/tomyum-pp-sidecar`
- `ghcr.io/somtum-fun/tomyum-score-processor`
- `ghcr.io/somtum-fun/tomyum-spectator`

Set `TOMYUM_IMAGE_PREFIX` in `.env` (for example `docker.io/<namespace>`) to pull from a Docker Hub mirror instead of GHCR, or pass `./setup.sh --build` to build all images locally from source.

## Documentation

The docs are at **[docs.somtum.fun](https://docs.somtum.fun)**: requirements, a step-by-step production setup, your domain
and Cloudflare, configuration, updating and backups.

[Introduction](https://docs.somtum.fun/guide/introduction) · [production setup](https://docs.somtum.fun/guide/production) ·
[domain setup](https://docs.somtum.fun/guide/domain-setup) · [osu-web](https://docs.somtum.fun/guide/osu-web) · [lazer](https://docs.somtum.fun/clients/lazer) ·
[old clients](https://docs.somtum.fun/clients/old-clients) · [custom beatmaps](https://docs.somtum.fun/features/custom-beatmaps) ·
[plugins](https://docs.somtum.fun/operations/plugins) · [configuration](https://docs.somtum.fun/reference/configuration) ·
[local testing](https://docs.somtum.fun/guide/local-testing) · [roadmap](https://docs.somtum.fun/reference/roadmap)

In this repository: [beatmaps and mirrors](docs/beatmaps.md) · [custom rulesets (Pla-ra)](docs/plara.md) ·
[several nodes](docs/scaling.md) · [how to scale up](docs/scale-up.md) ·
[third-party packages](docs/third-party-packages.md) · [changelog](CHANGELOG.md).

Configuration samples are under `config/`, and deployment scaffolding (Docker, k8s, k3s, Caddy)
under `deploy/`.

## Contributing

- **Fork** the Project
- Create your **Feature Branch** `git checkout -b feature/AmazingFeature`
- Commit your **Changes** `git commit -m 'Add some AmazingFeature'`
- Push **to the Branch** `git push origin feature/AmazingFeature`
- Open a **Pull Request**

Everyone taking part follows our [Code of Conduct](CODE_OF_CONDUCT.md) (the Contributor Covenant); report
problems to [mind@somtum.fun](mailto:mind@somtum.fun).

Our team believes in using AI as an assistant, always under human review. Low-effort AI-generated ("slop") pull requests or comments may be closed without notice.

## Security

Found a security problem? Please don't open an issue: email [mind@somtum.fun](mailto:mind@somtum.fun).
See [SECURITY.md](SECURITY.md).

## License

TomYum is licensed under the MIT License. Please see the [LICENSE](LICENSE) file for more
information. Copyright (c) 2026 blueskychan-dev, somtum.fun & sundeiii.

## Acknowledgments

- Heavily inspired by [bancho.py](https://github.com/osuAkatsuki/bancho.py)
- [BanchoNET](https://github.com/NovemoG/BanchoNET) — osu!stable server in C#
- [Sunrise](https://github.com/SunriseCommunity/Sunrise) — osu!stable server in C#
- [osu!](https://github.com/ppy/osu) and [osu-server-spectator](https://github.com/ppy/osu-server-spectator) — official lazer client & spectator server
- [g0v0-server](https://github.com/GooGuTeam/g0v0-server) — osu!lazer server (Python), referenced for lazer API/flow understanding
- [rosu-pp](https://github.com/MaxOhn/rosu-pp) — fast PP/difficulty calculation
