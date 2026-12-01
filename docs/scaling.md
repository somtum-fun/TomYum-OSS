# Scaling: TomYum on several nodes

One TomYum process on a 4 vCPU machine serves a few thousand players. This page is how several TomYum nodes run
behind one load balancer, without changing anything for a single-node install: everything here is off unless
`Cluster:Enabled` is set. To set up the machines, see [deploy/cluster](../deploy/cluster/README.md) (VMs) or
[deploy/k8s](../deploy/k8s/tomyum.yaml) (Kubernetes/k3s).

## The shape

Each player's session lives on **one node**, the one they logged in on, in memory as it does today
(`OnlinePlayer`: queue, channels, plugin state). What the other nodes need to know goes through Redis:

- **Who's online, and where:** a directory (`tomyum:online`) of user → node, token and presence snapshot.
- **A message bus:** Redis pub/sub, one channel per node (`tomyum:bus:<node>`) and one for all
  (`tomyum:bus:all`): "deliver these packets to user N", "to channel #x's members", "to everyone",
  "log user N out", "match M changed".
- **Polls reach the right node:** stable's session token starts with the node's id. A poll that lands on
  another node is forwarded to the owner over the cluster's own network (`Cluster:InternalUrl`).
  TCP bancho and IRC connections stay on the node they reached, which is fine: they're delivered to
  over the bus like everyone else.

This keeps the per-session code as it is (one node owns each session, so no locking across nodes) and costs
one Redis publish per message that crosses nodes, instead of a Redis round trip for every poll.

Jobs that write shared tables (rank history, backfills, pp reworks, the website's online statistics...) run
on **one node**, the leader, chosen with a Redis lock (`tomyum:cluster:leader`, renewed every 10 s, a 30 s
lease). If the leader dies, another node takes over within 30 s.

## One node or several

- **One TomYum on its own** (no website): no Redis. Leave `Redis:Configuration` unset (or `none`) and everything
  (sessions, chat, spectating, rate limits, password guesses, IRC tokens) is kept in memory.
- **With the website** (osu-web mode): the website's Redis is there anyway; TomYum uses it for the website's pieces
  (lazer presence, score indexing and processing) and for what should outlive a restart. With the cluster off, the
  game's own state (sessions, channels, spectating, rooms) stays in memory.
- **Several nodes** (`Cluster:Enabled`): Redis is required; TomYum refuses to start without it.

## Settings

| Setting | Default | What |
|---|---|---|
| `Cluster:Enabled` (`TOMYUM_CLUSTER__ENABLED`) | `false` | This node is one of several (needs Redis). |
| `Cluster:NodeId` | the machine name | Unique per node. |
| `Cluster:InternalUrl` | empty | Where the other nodes reach this one, e.g. `http://server-2:8080`. |
| `storage:providers:<name>:Kind` … | none | An object store: `CloudflareR2`/`AwsS3`/`OvhS3` (with `Endpoint`, `Bucket`, `Region`, `AccessKey`, `SecretKey`) or `Local` (`Bucket` = a folder). |
| `storage:defaultProviders:0` | none | The store every kind of file uses (or per kind: `storage:routes:Replay:writeTo:0`, `readFrom`). |

For Cloudflare R2: `TOMYUM_STORAGE__PROVIDERS__r2__KIND=CloudflareR2`,
`TOMYUM_STORAGE__PROVIDERS__r2__ENDPOINT=https://<account id>.r2.cloudflarestorage.com`,
`TOMYUM_STORAGE__PROVIDERS__r2__BUCKET=<bucket>`, `..._ACCESSKEY`/`..._SECRETKEY` from an R2 API token, and
`TOMYUM_STORAGE__DEFAULTPROVIDERS__0=r2`.

Object storage works on **one node** too (no cluster): new files are uploaded as they're written, a file missing on
disk is fetched back from the store, and the files already there are uploaded once at startup (`Storage backfill:
N file(s) here, N uploaded`; lazer replays from `Replays:LazerPath` likewise). That "once" is remembered in
Redis per store (kind, endpoint and bucket), so pointing a provider at a new bucket fills that bucket too. The local
folders are never emptied: turning storage off again just goes back to them.

### Trying object storage

`deploy/docker/docker-compose.storage-test.yml` adds a local S3-compatible store (SeaweedFS) and points TomYum at it,
to try all of this before a real bucket; its header has the commands. Checked on dev (2026-11-23, one node): 20,629
files and 84 lazer replays backfilled; a new screenshot uploaded as it was written; a screenshot and two replays moved
off the disk came back byte-identical through `/ss/` and the admin replay download.

## Slices

- [x] **1. Foundation** (2026-11-04): node id, leader lock (`ClusterLeadership`), the node list with each
      node's counters (`ClusterNodes`, `tomyum:cluster:node:<id>`), and the shared-table jobs on the leader
      only (`AddLeaderHostedService`). Per node: the listeners (TCP bancho, IRC), the idle-session reaper,
      chat log, match history, maintenance, the website chat bridge (it already takes website chat from
      Redis pub/sub), beatmap imports, render polling, the plugin host.
- [x] **2. Online across nodes** (2026-11-04): the directory (`tomyum:online:*`), the bus (with questions and
      answers), poll forwarding, one session per account across nodes (the session's node applies the login's own
      rule and logs it out, or says no), PMs (the recipient's rules on their node), presence/stats updates and the
      user list at login; score submission passed on to the session's node; staff changes, BanchoBot's notices,
      disconnects and stats refreshes reach the session's node; leaderboards and osu!direct see the player's mods
      and build on any node; website chat logged once. Since then: the website's online list and counts
      (slice 7), plugins' messages to players on other nodes (`HostMessenger`), and IRC's NAMES and LIST with every
      node's members (`ChannelRoster`, slice 3).
- [x] **3. Channels** (2026-11-04): the server's channels' messages reach their members on every node
      (`ChannelRegistry.Broadcast`: players, BanchoBot, #announce's firsts, maintenance, plugins); joins and parts
      stay local; a website command is answered once (by the caller's node, else the leader). Each node publishes its
      channels' members every 10 s (`tomyum:channels:<node>`, expiring with the node), so the channel list's counts and
      IRC's NAMES/LIST are the cluster's (`ChannelRoster`, a few seconds stale).
- [x] **4. Spectating** (2026-11-04): the host's node keeps the spectating (who watches, #spectator); a spectator
      on another node asks it to start, stop or say it can't (`SpectatorCluster`), and everything for the spectators
      (frames, joins and leaves, #spectator chat) reaches them on any node, frames in one message per bundle. A host
      leaving closes remote spectators' tabs. A plugin watching a player works on any node: the
      player's status, frames and score all reach their session's node, where the plugin attaches BanchoBot.
- [x] **5. Multiplayer** (2026-11-04): a room lives on its creator's node (`MatchCluster`); room ids are claimed in
      Redis so they're unique in the cluster. A player on another node has their room packets (join, slots, ready,
      mods, scores, #multiplayer chat, invites, leaving) handled there, in order, for a stand-in session that relays
      what it's sent back to them (`OnlinePlayer.Relay`). Lobby updates reach every node's lobby viewers, and a lobby
      opened anywhere lists every node's rooms. Leaving, making a room or logging out leaves a room elsewhere. A tournament
      client's window following a room elsewhere (match info, following, leaving, #multiplayer chat) gets its own
      stand-in on the room's node, keyed by its session, and its replies reach that window
      (`PlayerRegistry.EnqueueToSession`); `!mp` sent to BanchoBot from another node than the room's goes there as the
      room's chat; a room's node dying takes its remote players out of it.
- [x] **6. Home nodes** (2026-11-04): each player has a home node (`PlayerAffinity`): their session's, else a
      rendezvous hash of their name over the live nodes (a node joining takes only its share). Their stable login goes
      there, so what the server and its plugins keep about a player in memory is on one node. Score de-duplication and
      IRC tokens were already in Redis. Per-player limits (`PerUserLimit`, screenshots) are counted in Redis, the
      cluster's.
- [x] **7. Shared state** (2026-11-04): maintenance (turned on or off on one node: every node reloads it, counts down
      and disconnects its own players; the website and lazer told once, by the leader; staff alerts reach every
      node), staff map status overrides, the custom medal list, the restricted list (slice 2), the website's online
      list and counts (every node's players).
- [x] **8. Files in object storage** (2026-11-04): `TomYum.Storage` has its providers (S3-compatible: R2, S3, OVH,
      MinIO, SeaweedFS; a local folder) and router; `SharedFiles` keeps each node's folders as a cache in front of the
      store (uploads in the background, fetches a missing file once when it's opened, remembers what exists). Shared:
      stable replays, screenshots, custom beatmap sets with their backgrounds and previews (covers are made from the
      background on each node; deletes and uploads keep their order). Lazer replays: the node next to the spectator
      server uploads them as they're saved (`LazerReplayShare`, plus its folder once), and other nodes fetch them.
      Staff-uploaded images (badges, banners, medal icons): a manifest in Redis (`tomyum:assets`) and the files in the
      store; every node brings its folder up to date every 15 s (`AssetSync`). The `.osu` cache needs none (each node
      fetches its own); custom previews are made by each node for the sets it has.
      Tested against SeaweedFS and Cloudflare R2. Each store is probed at startup (write, read, delete), and files a server
      already had are uploaded once when storage is turned on (`SharedFilesBackfill`, on the leader). A new R2 account's
      S3 endpoint can refuse TLS for a few minutes after R2 is enabled.
- [x] **9. Proven:** several nodes under a load test of simulated stable clients: `deploy/cluster-test`
      (MySQL with the tests' schema, Redis, two nodes behind a round-robin balancer, `bancho_load.py`).
      2026-11-04, on one machine: 200 players (100 per node), 60 s, 277 polls/s with half forwarded, 3,014 PMs
      sent and received, none lost, no errors; killing the leader moved leadership and its jobs in 36 s.
      2026-11-04, on two Azure VMs (Standard_FX2ms_v2, Southeast Asia; MySQL, Redis, node-1 and the balancer on
      one, node-2 on the other, private network): three runs of 200 players for 60 s with the PM, channel, spectating
      and multiplayer rounds: 2,942 of 2,943, then 3,047 of 3,047 and 2,927 of 2,927 PMs; the one missing PM was
      between two players on the same node (no cross-node path involved; not seen again). Killing the leader's
      VM-side node moved leadership and its jobs to the other machine in 30 s. Still to do: lazer clients.

Known limits: a pp rework's progress shown in the admin panel is the leader's (the panel may ask another node);
the rest are listed with their slice.

## Capacity (measured 2026-11-04, Azure Southeast Asia)

Stable bancho load test (`deploy/cluster-test/bancho_load.py --load-only`): every simulated player logs in, polls
like a real client and sends PMs. Nodes on Standard_FX4ms_v2 (4 cores, 84 GB), MySQL + Redis + Caddy on an FX2ms_v2.

| Setup | Players | Result |
|---|---|---|
| 1 node | 3,000 | all in, 0 errors, about 1.3 cores and 2.2 GB, 3,172 polls/s |
| 1 node | 5,000 at once | login storm overloads it (presence fan-out on every login is O(n²)) |
| 2 nodes, token routing | 5,000 at once | 4,994 in (6 timed out mid-storm), 0 errors, 0 lost PMs, p95 under 1 s, about 1.7 cores each |
| 2 nodes | 6,000 | not measured: the load generator itself saturated (load average 270) |

The steady state is cheap; the limit is how many players log in at the same moment. Fixed while testing: empty
polls didn't count as activity (idle reaping), and every login read the other nodes' whole online list from Redis
(timeouts at about 2,500 logins per node); the list is now read once per 2 seconds and shared.

Route by the session token's node prefix at the load balancer, so polls go straight to their node instead of being
forwarded (Caddy):

```caddyfile
@n1 header_regexp osu-token ^node-1~
handle @n1 { reverse_proxy 10.0.0.11:8080 }
@n2 header_regexp osu-token ^node-2~
handle @n2 { reverse_proxy 10.0.0.12:8080 }
handle { reverse_proxy 10.0.0.11:8080 10.0.0.12:8080 { lb_policy round_robin } }
```
