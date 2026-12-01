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

A new VM: Ubuntu 24.04, your ssh key, passwordless sudo, ports 80/443 open to Cloudflare's ranges and UDP 51820 open
to the other nodes. `add` takes about ten minutes, most of it copying the image.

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
