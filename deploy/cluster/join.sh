#!/bin/sh
# join.sh: make this fresh VM a TomYum game node, or take it out again. Run as root on Debian 12/13 or
# Ubuntu 22.04/24.04 (any cloud, or a machine at home with port 22 and UDP 51820 reachable from the cluster).
#
#   sh join.sh join TOKEN [--name NAME] [--public-ip IP] [--private-ip IP] [--cloud NAME]
#   sh join.sh drain        out of the load balancer, players move to the other nodes, TomYum stops (stays listed)
#   sh join.sh rejoin       back in after a drain (also takes the newest image and settings)
#   sh join.sh leave        drain, then leave the cluster for good (the VM can be deleted afterwards)
#   sh join.sh status
#   sh join.sh check        (at boot, by tomyum-node-check.service) stops TomYum if the node was drained while it was down
#
# The token comes from `tomyum-join token` on the main node. What join does here: installs Docker (from Docker's
# own packages), WireGuard and SSH; makes a `tomyum` user the main node may log in as (its key comes with the
# token); opens 22/tcp and 51820/udp in ufw when ufw is on; then asks the main node to add this VM. The main node
# runs TomYum's cluster tool, which sets up the mesh, copies the settings, plugins and image, starts TomYum, waits
# for /health and only then puts the node in the routing. Nothing else is installed or changed.
set -eu

STATE=/etc/tomyum-node
LOG=/var/log/tomyum-join.log
USER_NAME=tomyum

say() { printf 'join.sh: %s\n' "$*"; }
die() { printf 'join.sh: %s\n' "$*" >&2; exit 1; }

[ "$(id -u)" = 0 ] || die "run me as root (sudo sh join.sh ...)"

need_os() {
	. /etc/os-release
	case "${ID:-}:${ID_LIKE:-}" in
	debian:* | ubuntu:* | *:*debian*) ;;
	*) die "Debian or Ubuntu only (this is ${PRETTY_NAME:-unknown})" ;;
	esac
}

packages() {
	export DEBIAN_FRONTEND=noninteractive
	say "packages (curl, jq, ssh, sudo, WireGuard)"
	apt-get update -qq
	apt-get install -y -qq ca-certificates curl gnupg jq openssh-client openssh-server sudo wireguard-tools >/dev/null
	if ! docker compose version >/dev/null 2>&1; then
		# Docker's own packages: the stack needs Engine 27+ and Compose 2.26+, newer than some distributions ship.
		. /etc/os-release
		say "Docker (download.docker.com, $ID $VERSION_CODENAME)"
		install -m 0755 -d /etc/apt/keyrings
		curl -fsSL "https://download.docker.com/linux/$ID/gpg" -o /etc/apt/keyrings/docker.asc
		chmod a+r /etc/apt/keyrings/docker.asc
		echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/$ID $VERSION_CODENAME stable" >/etc/apt/sources.list.d/docker.list
		apt-get update -qq
		apt-get install -y -qq docker-ce docker-ce-cli containerd.io docker-compose-plugin >/dev/null
	fi
	systemctl enable -q --now docker ssh 2>/dev/null || systemctl enable -q --now docker sshd
}

# The token: tyj1.<base64url JSON>
token_field() { printf '%s' "$TOKEN_JSON" | jq -r "$1"; }

decode_token() {
	case "$1" in tyj1.*) ;; *) die "that isn't a tomyum-join token (they start with tyj1.)" ;; esac
	b64=$(printf '%s' "${1#tyj1.}" | tr '_-' '/+')
	case $((${#b64} % 4)) in 2) b64="$b64==" ;; 3) b64="$b64=" ;; esac
	TOKEN_JSON=$(printf '%s' "$b64" | base64 -d 2>/dev/null) || die "the token is damaged (copied in full?)"
	printf '%s' "$TOKEN_JSON" | jq -e .v >/dev/null 2>&1 || die "the token is damaged (copied in full?)"
}

# ssh to the main node with the join key; the main node's host keys come with the token, so nothing is trusted blindly.
main_ssh() {
	action=$1
	ssh -i "$STATE/join_ed25519" -o IdentitiesOnly=yes -o BatchMode=yes -o UserKnownHostsFile="$STATE/known_hosts" \
		-o StrictHostKeyChecking=yes -o ServerAliveInterval=30 -o ConnectTimeout=20 \
		-p "$(cat "$STATE/port")" "$(cat "$STATE/main")" "$action"
}

write_key_material() {
	install -d -m 700 "$STATE"
	token_field .key >"$STATE/join_ed25519"
	chmod 600 "$STATE/join_ed25519"
	host=$(token_field .host)
	port=$(token_field .port)
	target=$host
	[ "$port" = 22 ] || target="[$host]:$port"
	token_field '.host_keys[]' | sed "s|^|$target |" >"$STATE/known_hosts"
	printf '%s@%s\n' "$(token_field .user)" "$host" >"$STATE/main"
	printf '%s\n' "$port" >"$STATE/port"
}

cluster_user() {
	# The user the main node's cluster tool logs in as: passwordless sudo (it runs docker and writes /etc), its key only.
	id "$USER_NAME" >/dev/null 2>&1 || useradd -m -s /bin/bash "$USER_NAME"
	usermod -aG docker "$USER_NAME"
	echo "$USER_NAME ALL=(ALL) NOPASSWD:ALL" >/etc/sudoers.d/90-tomyum-cluster
	chmod 440 /etc/sudoers.d/90-tomyum-cluster
	home=$(getent passwd "$USER_NAME" | cut -d: -f6)
	install -d -m 700 -o "$USER_NAME" -g "$USER_NAME" "$home/.ssh"
	token_field .cluster_key >"$home/.ssh/authorized_keys"
	chown "$USER_NAME:$USER_NAME" "$home/.ssh/authorized_keys"
	chmod 600 "$home/.ssh/authorized_keys"
}

firewall() {
	if command -v ufw >/dev/null 2>&1 && ufw status 2>/dev/null | grep -q "Status: active"; then
		say "ufw: allowing 22/tcp and 51820/udp"
		ufw allow 22/tcp >/dev/null
		ufw allow 51820/udp >/dev/null
	fi
}

cmd_join() {
	[ $# -ge 1 ] || die "usage: join.sh join TOKEN [--name NAME] [--public-ip IP] [--private-ip IP] [--cloud NAME]"
	token=$1
	shift
	name="" public_ip="" private_ip="" cloud=""
	while [ $# -gt 0 ]; do
		case "$1" in
		--name) name=$2; shift 2 ;;
		--public-ip) public_ip=$2; shift 2 ;;
		--private-ip) private_ip=$2; shift 2 ;;
		--cloud) cloud=$2; shift 2 ;;
		*) die "unknown option $1" ;;
		esac
	done
	if [ -f "$STATE/node" ]; then
		die "this VM is already $(cat "$STATE/node") in a cluster (join.sh status; join.sh leave first)"
	fi
	need_os
	packages
	decode_token "$token"
	write_key_material
	cluster_user
	firewall
	[ -n "$public_ip" ] || public_ip=$(curl -fsS4 -m 10 https://api.ipify.org || curl -fsS4 -m 10 https://ifconfig.me) ||
		die "couldn't find this VM's public address: pass --public-ip"
	if [ -z "$cloud" ]; then
		# A label for status and pools only.
		vendor=$(cat /sys/class/dmi/id/sys_vendor 2>/dev/null || true)
		case "$vendor" in
		*Microsoft*) cloud=azure ;; *Hetzner*) cloud=hetzner ;; *Amazon*) cloud=aws ;;
		*OracleCloud* | *Oracle*) cloud=oracle ;; *DigitalOcean*) cloud=digitalocean ;; *) cloud=other ;;
		esac
	fi
	request=$(jq -n --arg id "$(token_field .id)" --arg secret "$(token_field .secret)" --arg name "$name" \
		--arg public_ip "$public_ip" --arg private_ip "$private_ip" --arg user "$USER_NAME" --arg cloud "$cloud" \
		--rawfile keys /dev/stdin \
		'{id:$id, secret:$secret, name:$name, public_ip:$public_ip, private_ip:$private_ip, ssh_user:$user, ssh_port:22,
		  cloud:$cloud, host_keys:($keys | split("\n") | map(select(length > 0)))}' \
		<<EOF
$(for f in /etc/ssh/ssh_host_ed25519_key.pub /etc/ssh/ssh_host_ecdsa_key.pub; do [ -f "$f" ] && cut -d' ' -f1,2 "$f"; done)
EOF
)
	say "asking $(cat "$STATE/main") to add this VM ($public_ip); the main node's log follows (5-10 minutes)"
	out=$(mktemp)
	(umask 077; touch "$LOG")
	# The node's own secret is in the last line: kept out of the screen and the log.
	printf '%s' "$request" | main_ssh join 2>&1 | tee "$out" | sed 's/ secret=.*/ secret=(saved)/' | tee -a "$LOG" || true
	result=$(grep '^TOMYUM-JOIN-OK name=' "$out" | tail -1 || true)
	rm -f "$out"
	[ -n "$result" ] || die "the main node didn't add this VM (see above, and $LOG)"
	node=$(printf '%s' "$result" | sed 's/.* name=\([^ ]*\).*/\1/')
	secret=$(printf '%s' "$result" | sed 's/.* secret=\([^ ]*\).*/\1/')
	printf '%s\n' "$node" >"$STATE/node"
	(umask 077; printf '%s\n' "$secret" >"$STATE/secret")
	boot_check
	say "done: this VM is $node, in the load balancer. join.sh drain / leave take it out again."
}

boot_check() {
	# The node's containers restart with Docker after a reboot. If the node was drained while it was off (the main
	# node couldn't stop it then), this stops them again before players are sent to it for long.
	install -m 755 "$0" /usr/local/sbin/tomyum-node
	cat >/etc/systemd/system/tomyum-node-check.service <<UNIT
[Unit]
Description=TomYum node: stop it if it was drained while it was down
After=docker.service network-online.target
Wants=network-online.target

[Service]
Type=oneshot
ExecStart=/usr/local/sbin/tomyum-node check

[Install]
WantedBy=multi-user.target
UNIT
	systemctl daemon-reload
	systemctl enable -q tomyum-node-check.service
	# On disk now: a VM powered off hard right after a join must not come back with empty files.
	sync
}

stop_node() {
	home=$(getent passwd "$USER_NAME" | cut -d: -f6 || true)
	if [ -n "$home" ] && [ -f "$home/tomyum-node/docker-compose.yml" ]; then
		(cd "$home/tomyum-node" && docker compose stop >/dev/null 2>&1) || true
	fi
}

cmd_check() {
	[ -f "$STATE/node" ] || exit 0
	out=$(node_request | main_ssh state 2>&1 || true)
	case "$out" in
	*state=drained* | *state=gone* | *"unknown node"*)
		say "the main node says $(cat "$STATE/node") is ${out##*state=}: stopping TomYum here"
		stop_node
		;;
	*state=enabled*) say "$(cat "$STATE/node") is enabled" ;;
	*) say "couldn't ask the main node; leaving TomYum as it is" ;;
	esac
}

node_request() {
	[ -f "$STATE/node" ] || die "this VM hasn't joined a cluster"
	jq -n --arg name "$(cat "$STATE/node")" --arg secret "$(cat "$STATE/secret")" '{name:$name, secret:$secret}'
}

cmd_simple() {
	action=$1
	req=$(node_request)
	out=$(mktemp)
	(umask 077; touch "$LOG")
	printf '%s' "$req" | main_ssh "$action" 2>&1 | tee "$out" | tee -a "$LOG" || true
	if ! grep -q '^TOMYUM-JOIN-OK' "$out"; then
		rm -f "$out"
		die "$action didn't finish (see above)"
	fi
	rm -f "$out"
}

cmd_leave() {
	cmd_simple leave
	# What the cluster tool left here: the node's compose project, its WireGuard interface, the cluster user.
	home=$(getent passwd "$USER_NAME" | cut -d: -f6 || true)
	if [ -n "$home" ] && [ -f "$home/tomyum-node/docker-compose.yml" ]; then
		(cd "$home/tomyum-node" && docker compose down -v >/dev/null 2>&1) || true
	fi
	systemctl disable -q tomyum-node-check.service 2>/dev/null || true
	rm -f /etc/systemd/system/tomyum-node-check.service /usr/local/sbin/tomyum-node
	systemctl disable -q --now wg-quick@tomyum 2>/dev/null || true
	rm -f /etc/wireguard/tomyum.conf
	rm -rf "$STATE"
	say "left the cluster. Docker and the $USER_NAME user are still here; delete the VM, or remove them by hand."
}

cmd_status() {
	if [ ! -f "$STATE/node" ]; then
		say "not in a cluster"
		return
	fi
	say "this VM is $(cat "$STATE/node"), main node $(cat "$STATE/main")"
	home=$(getent passwd "$USER_NAME" | cut -d: -f6)
	(cd "$home/tomyum-node" 2>/dev/null && docker compose ps --format '{{.Service}}: {{.Status}}') || say "no node stack here"
	wg show tomyum 2>/dev/null | grep -E 'peer|latest handshake' | sed 's/^/  /' || true
}

cmd=${1:-}
[ $# -gt 0 ] && shift
case "$cmd" in
join) cmd_join "$@" ;;
drain) cmd_simple drain ;;
rejoin) cmd_simple rejoin && boot_check ;;
check) cmd_check ;;
leave) cmd_leave ;;
status) cmd_status ;;
*) sed -n '2,9p' "$0" | sed 's/^# \{0,1\}//'; exit 2 ;;
esac
