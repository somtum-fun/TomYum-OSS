# tomyum-cluster

Run TomYum on several VMs (any cloud: Azure, AWS, DigitalOcean, ...) behind Cloudflare, with one script run over ssh.
Kubernetes isn't needed for a handful of nodes; this keeps everything as the same images and settings, so moving to
k3s later throws nothing away. How the cluster itself works: [docs/scaling.md](../../docs/scaling.md).

```
                Cloudflare (DNS round robin, or a Cloudflare Load Balancer with a pool per cloud)
               /                     |                         \
     main node (azure)          node (aws)                 node (digitalocean)
     host Caddy + stack         host Caddy + stack Caddy   host Caddy + stack Caddy
     the whole stack            TomYum                     TomYum
     TomYum                          \                         /
          \___________________ WireGuard mesh (10.99.0.0/24) ________/
```

- **The main node** runs `deploy/production` as before (website, MySQL, Redis, Elasticsearch, spectator, score
  processor, payments) plus a TomYum node, and publishes what the others need on its mesh address only.
- **Every other node** runs a TomYum node (its settings taken from the main node's, its own identity) and the same
  front as the main node: the host Caddy with the Cloudflare origin certificate, then the stack's Caddy. So Cloudflare
  may send any request to any node: a poll goes to the node its session token names, logins and the web and lazer
  endpoints are shared out round robin, and the website goes to the main node.
- **Nodes talk over WireGuard** (`mesh = wireguard`; UDP 51820 open between them), or over a private network they
  share in one cloud (`mesh = none`, `private_ip`). Redis and MySQL never face the internet.
- **Keep every node in one region** (Singapore: Azure Southeast Asia, AWS ap-southeast-1, DigitalOcean SGP1): every
  request reaches the one MySQL and Redis.
- **Plugins that watch the database** (`main_only_plugins`, e.g. a Discord bot) run on the main node only;
  they see every node's scores there.

## Use

```sh
cp cluster.example.ini cluster.ini     # then fill it in (git ignores cluster.ini)
./tomyum-cluster mesh                  # WireGuard on every node
./tomyum-cluster main                  # the main node joins the cluster (once; again after a node is added)
./tomyum-cluster add aws-1             # a new VM listed in cluster.ini: Docker, Caddy, mesh, settings, image, routing, DNS
./tomyum-cluster deploy                # a new TomYum image to every node, one at a time (settings and plugins re-synced)
./tomyum-cluster status
./tomyum-cluster workers               # the node with role = workers takes search, the score queues
./tomyum-cluster remove aws-1          # out of Cloudflare and the routing, then stopped
```

### Updating images and pp

Everything is built on the build machine (or `image_from`), then shipped to the node that runs it:

```sh
./tomyum-cluster deploy --image tomyum-server:NEW    # TomYum, every node one at a time (then set image = in cluster.ini)
./tomyum-cluster images score-processor=tomyum-score-processor:NEW circleguard=tomyum-circleguard:NEW
./tomyum-cluster images osu-web=tomyum/osu-web:NEW   # the website: osu-web, php, job and scheduler restart together
./tomyum-cluster images pp-sidecar plara             # same tag as the compose file uses, shipped as it is here
./tomyum-cluster images --pull beatmap-difficulty-lookup-cache   # ppy's images: pulled on the node
./tomyum-cluster rework vanilla "ppy 2026.1026.0" "ppy 2026.1124.0" --actor 2   # recalculate after a pp update
```

A vanilla pp update on a cluster (the admin panel's Update button only works on one machine): bump the ppy version
in `src/TomYum.Performance`, build the TomYum image, `deploy --image`, `images --pull beatmap-difficulty-lookup-cache`
(and the score processor's image when its `PROCESSOR_REF` changed), then `rework`.

A new VM: Ubuntu 24.04, your ssh key, passwordless sudo, ports 80/443 open to Cloudflare's ranges and UDP 51820 open
to the other nodes. `add` takes about ten minutes, most of it copying the image.

## A new node with one script (join.sh)

Instead of listing a VM in `cluster.ini` and running `add` yourself, the VM can ask to join. On the main node (where
`cluster.ini` and this tool are; the main node's own entry is `ssh = <you>@localhost` there), once:

```sh
./tomyum-join setup --cluster cluster.ini     # a join key that may only run tomyum-join, in ~/.config/tomyum-join
./tomyum-join token                           # a token: one use, 2 hours (--uses, --ttl)
```

On the new VM (Debian 12/13 or Ubuntu 22.04/24.04, as root; copy `join.sh` over):

```sh
sh join.sh join tyj1.eyJ2...                  # optional --name, --public-ip, --private-ip, --cloud
```

`join.sh` installs Docker (Docker's own packages), WireGuard and SSH, makes a `tomyum` user that trusts the main
node's key, and connects to the main node over SSH with the token's key. There `tomyum-join` checks the token, adds the
VM to `cluster.ini` (next free mesh address) and runs `tomyum-cluster add` for it: mesh, settings, plugins, image,
`/health`, then the routing. The VM prints the main node's progress and is in the load balancer when it ends
(under two minutes on a 2 vCPU VM).

| | On the node | On the main node |
|---|---|---|
| Out of the routing, its players move to the others, TomYum stops (stays listed) | `sh join.sh drain` | `./tomyum-join drain NAME` |
| Back in (newest image and settings) | `sh join.sh rejoin` | `./tomyum-join rejoin NAME` |
| Drain, then leave the cluster for good | `sh join.sh leave` | `./tomyum-join leave NAME` |
| What's in the cluster | `sh join.sh status` | `./tomyum-join nodes` |

- **No new web endpoint:** the join key is installed with `restrict,command=...`, so it can only run `tomyum-join`.
  The token carries the main node's SSH host keys (the VM checks it reached the right server) and works once and
  briefly. A joined node gets its own secret, which only lets it drain, rejoin or leave itself.
- **A joined node gets the cluster's settings, secrets included:** hand out tokens like a root password.
- Open 22/tcp and 51820/udp between the main node and the new VMs (the main node connects back to the VM over SSH).
- A node drained while it was down doesn't come back by itself: `join.sh` installs `tomyum-node-check.service`, which
  asks the main node at boot and stops TomYum if it was drained.
- Measured (Azure, 1,500 simulated players): a Debian 13 VM joined in 1 min 42 s, Ubuntu 24.04 in 1 min 47 s; a
  drained or powered-off node's players were back on the others in p95 9.4 s.

## A workers node

Give one node `role = workers` and run `./tomyum-cluster workers`: it gets Docker (and the mesh), the main node's
own definitions of Elasticsearch, the score indexer, the score processor and the difficulty lookup cache
(same settings and images, the built ones copied over), and publishes them on its cluster address under the same
names. The main node then stops running them and every service there, and every TomYum node, reaches them on the
workers node. Search starts empty there: the command fills it from the database (users, beatmaps, forum); new scores
arrive through the indexer's queue (run the indexer once with `all` for the old ones). The workers node serves no
players, so it isn't in the routing, the load balancer or `deploy`. Running the command again updates it.

## Cloudflare

**With a Cloudflare Tunnel** (`front = tunnel`, `lb = none`; how tomyum-infra sets up its servers): the main node's
stack already runs `cloudflared`, and every other node runs another connector of the same tunnel next to its stack
Caddy. Cloudflare sends each request to the nearest healthy connector, so the connectors give failover rather than an
even spread; the spreading is done by each node's stack Caddy, which sends polls to their session's node and shares
logins and the web and lazer endpoints out over every node. The node whose connector is nearest the players does that
routing for most of them (light work: Caddy only). For an even spread at Cloudflare's edge as well, put a Cloudflare
Load Balancer in front of the tunnel. No origin certificate or host Caddy is needed, and nodes need no open ports (only
the mesh or private network between them).

**With a host Caddy on each node** (`front = caddy`, the default):

- `lb = dns` (free): every host in `lb_hosts` gets one proxied A record per node. No health checks: take a dead node
  out with `remove`. Cloudflare doesn't spread requests evenly between the records, which doesn't matter much: a
  front only ends TLS and passes requests on, and logins are shared out over every node behind it.
- `lb = loadbalancer` (Cloudflare Load Balancing, a paid add-on): a monitor on `/health`, one pool per cloud (a node's
  `pool`, default its `cloud`), a load balancer `game.<domain>`, and the hosts CNAMEd to it. A cloud's own load
  balancer can stand for some nodes (`[front ...]` in the config): Cloudflare then sends their share to it.
- IRC (`irc.`), the old clients' TCP bancho (`server.`), the apex and `payment.` stay on the main node's own records.

The token (`cloudflare_token_file`) needs DNS edit on the zone, and for `lb = loadbalancer` Load Balancers (zone) and
Load Balancing: Monitors and Pools (account).
