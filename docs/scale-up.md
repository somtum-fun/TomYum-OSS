# How to scale up

One page: what to add, when, and with which command. The numbers come from a staging cluster on Azure East Asia
(2026-11-30, TomYum 697fe12): a main VM with 4 vCPU/16 GB, a workers VM with 2 vCPU/8 GB and two TomYum nodes with
2 vCPU/4 GB each, driven by bench bots from Japan. Bots aren't players: real players chat less, but they also browse
the website. Treat the counts as rough and watch the signs. How the cluster works: [scaling.md](scaling.md); the
tool: `deploy/cluster/README.md`.

## The steps (stop at the first that's enough)

| Step | What | How | Roughly good for |
|---|---|---|---|
| 0 | One VM with the whole stack | `deploy/production/setup.sh` | 2,000–3,000 online stable players (3,000 measured on one 4-core node, scaling.md); ~700 lazer players in song select or ~300 website pages/s on 4 vCPU: the website is the first limit |
| 1 | A bigger main VM (8 vCPU) | resize the VM | about twice the website/lazer load of step 0 (estimated: PHP scaled with cores on staging) |
| 2 | A workers node: search and the score queues | `tomyum-cluster workers` | moves ~1–1.5 cores of score work off the main VM; needed once scores arrive by the dozen a second |
| 3 | More TomYum nodes | `tomyum-cluster add <node>` | about +2,000 online stable players per 2-vCPU node |
| 4 | Copies of the website (osu-web) | a php + nginx copy on another VM, `lb_policy least_conn` in the stack Caddy | ~80 lazer requests/s per extra vCPU |
| 5 | MySQL on its own machine | see below | when MySQL passes ~1.5 cores or score submission p95 goes above 2 s |

## The signs

- **Stable players lag** (polls slow, chat late): a TomYum node is out of CPU. Add a node. A 2-vCPU node holds
  ~2,000 players in normal chat; the worst case is one channel where everyone talks every few seconds (4,000 bots
  doing that saturate three nodes; TomYum then ends the sessions that fall too far behind instead of running out of
  memory).
- **The website or lazer is slow** (leaderboards, profiles): `php` near 100% of every core on the main VM (4 vCPU
  served ~320 lazer requests/s or ~305 page views/s). Bigger main VM, then website copies. Use `least_conn`: with
  round robin a smaller copy slows everyone down.
- **Scores take seconds to submit**: MySQL. Staging took ~35 scores/s (p50 0.7 s at 32/s; about 6,000 players
  submitting a score every 3 minutes); each score costs MySQL ~300 queries. Move MySQL (step 5) before adding
  anything else for scores.
- **Queues lag** (`score-processor`/`score-indexer` stats show a queue for minutes): a
  workers node (step 2), then a bigger one.
- **Lazer spectating/multiplayer**: the spectator server is one process on the main VM. 500 clients connecting at
  once is fine; 1,000 at once runs its database pool dry (connections fail, steady state is cheap).

## Commands

```sh
cd TomYum/deploy/cluster && cp cluster.example.ini cluster.ini   # list the VMs; one has main = true
./tomyum-cluster mesh            # WireGuard between them (changes apply without cutting traffic)
./tomyum-cluster main            # the main node joins the cluster (once)
./tomyum-cluster workers         # step 2: the node with role = workers
./tomyum-cluster add node-2      # step 3: ~2 minutes; players reach it once it's healthy
./tomyum-cluster deploy          # a new image everywhere, one node at a time (~15 s each)
./tomyum-cluster remove node-2   # its players log in again elsewhere (~10 s for them)
./tomyum-cluster status
```

What players see: a rolling deploy or `remove` costs a node's players one re-login (~10–15 s). A node that dies
(powered off) costs its players ~5–14 s (p95 13 s); the other nodes' players don't notice.

## MySQL on its own (step 5)

Every service finds MySQL as `db`. To move it: make the new server in the same region **on the private network**,
load a dump (`backup.sh`), point `db` at its address (for the main stack an `extra_hosts: {db: <address>}` on each
service, the same for the nodes and the workers node), restart, then stop the old `db`. Keep `max_connections` at
500 or more.

Managed MySQL (Azure Database for MySQL Flexible Server) was tried on staging with 2 vCores over its public
endpoint: scores 27/s instead of 37/s, lazer 191 req/s with p50 1.5 s instead of 320 req/s at 80 ms. Each query
took ~0.9 ms instead of ~0.05 ms, and 2 vCores ran at 97%. If you go managed: General Purpose with 4+ vCores, private
access (VNet integration) in the same zone as the VMs, and HA standby when downtime matters. A MySQL VM next to the
main VM on the private network is the cheaper first step.

## What stays single

The main VM keeps the website (unless copied), the spectator server, IRC and old clients' TCP bancho (they serve
players on every node, but connect to the main VM's address), MySQL and Redis. IRC and TCP bancho held 2,000
connections each at about half the main VM's CPU; Redis never passed 5% of a core.
