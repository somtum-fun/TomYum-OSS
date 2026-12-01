#!/usr/bin/env python3
"""Plays osu!stable clients against a TomYum cluster (docker-compose.yml here) and checks it behaves as one server.

1. Makes test accounts in the cluster's database.
2. Logs them all in through the load balancer (round robin: sessions end up on every node).
3. Checks every login's user list has everyone already online, wherever they are.
4. Each player PMs the next one: every PM must arrive (most go between nodes, and half of all polls land
   on the wrong node, so forwarding is exercised too).
5. Load: everyone polls once a second for --seconds, PMing someone now and then; counts polls, errors,
   PMs sent and received, and how long they took.

Standard library only. Exit code 0 when every check passed.
"""
import argparse
import hashlib
import http.client
import os
import random
import struct
import subprocess
import sys
import threading
import time

# Packet ids (TomYum.Bancho ServerPacketId / ClientPacketId).
S_USER_ID, S_SEND_MESSAGE, S_USER_LOGOUT, S_NOTIFICATION, S_USER_PRESENCE, S_RESTART = 5, 7, 12, 24, 83, 86
C_SEND_PUBLIC, C_LOGOUT, C_SEND_PM, C_JOIN_CHANNEL = 1, 2, 25, 63
C_START_SPECTATING, C_STOP_SPECTATING, C_SPECTATE_FRAMES = 16, 17, 18
C_JOIN_LOBBY, C_CREATE_MATCH, C_JOIN_MATCH, C_PART_MATCH, C_MATCH_READY, C_MATCH_START, C_MATCH_COMPLETE = 30, 31, 32, 33, 39, 44, 49
S_UPDATE_MATCH, S_NEW_MATCH, S_DISPOSE_MATCH, S_MATCH_JOIN_SUCCESS, S_MATCH_JOIN_FAIL, S_MATCH_START, S_MATCH_COMPLETE = 26, 27, 28, 36, 37, 46, 58
S_SPECTATOR_JOINED, S_SPECTATOR_LEFT, S_SPECTATE_FRAMES, S_FELLOW_JOINED, S_FELLOW_LEFT, S_CHANNEL_JOIN = 13, 14, 15, 42, 43, 64

PASSWORD = 'cluster-test'
PASSWORD_MD5 = hashlib.md5(PASSWORD.encode()).hexdigest()


def uleb128(n):
    out = bytearray()
    while True:
        b = n & 0x7F
        n >>= 7
        out.append(b | (0x80 if n else 0))
        if not n:
            return bytes(out)


def bstr(s):
    data = s.encode()
    return b'\x0b' + uleb128(len(data)) + data if data else b'\x00'


def packet(pid, payload=b''):
    return struct.pack('<HBI', pid, 0, len(payload)) + payload


def read_str(buf, i):
    if buf[i] == 0:
        return '', i + 1
    i += 1
    n = shift = 0
    while True:
        b = buf[i]
        i += 1
        n |= (b & 0x7F) << shift
        shift += 7
        if not b & 0x80:
            break
    return buf[i:i + n].decode(errors='replace'), i + n


def packets(buf):
    i = 0
    while i + 7 <= len(buf):
        pid, _, n = struct.unpack_from('<HBI', buf, i)
        yield pid, buf[i + 7:i + 7 + n]
        i += 7 + n


def message(payload):
    sender, i = read_str(payload, 0)
    text, i = read_str(payload, i)
    target, i = read_str(payload, i)
    return sender, text, target


class Player:
    def __init__(self, args, name):
        self.args, self.name, self.token, self.user_id = args, name, None, None
        self.inbox = []           # (sender, text, received at)
        self.got = []             # (packet id, payload) of everything else
        self.lock = threading.Lock()
        self.restarts = 0
        self.errors = 0
        self.polls = 0
        self.login_presences = 0

    def post(self, body, token=None):
        # One kept-alive connection per player, as osu! keeps one: a new connection per poll runs a load
        # generator out of outgoing ports (and isn't what the server sees from real clients).
        headers = {'Host': 'c.cluster.test', 'User-Agent': 'osu!', 'Content-Type': 'application/octet-stream'}
        if token:
            headers['osu-token'] = token
        for attempt in (1, 2):
            if getattr(self, 'conn', None) is None:
                self.conn = http.client.HTTPConnection(self.args.host, self.args.port, timeout=20)
            try:
                self.conn.request('POST', '/', body=body, headers=headers)
                resp = self.conn.getresponse()
                return resp, resp.read()
            except (OSError, http.client.HTTPException):
                self.conn.close()
                self.conn = None
                if attempt == 2:
                    raise

    def login(self):
        md5 = lambda s: hashlib.md5((self.name + s).encode()).hexdigest()
        hashes = f'{md5("path")}:00-11-22-33-44-55.:{md5("mac")}:{md5("uninstall")}:{md5("disk")}:'
        body = f'{self.name}\n{PASSWORD_MD5}\nb20250815.1|7|0|{hashes}|0\n'.encode()
        resp, data = self.post(body)
        self.token = resp.getheader('cho-token')
        self.login_status = resp.status
        for pid, payload in packets(data):
            if pid == S_USER_ID:
                self.user_id = struct.unpack('<i', payload[:4])[0]
            elif pid == S_USER_PRESENCE:
                self.login_presences += 1
            elif pid == S_NOTIFICATION:
                note, _ = read_str(payload, 0)
                if self.user_id is None or self.user_id < 0:
                    self.login_note = note
        return self.token is not None and (self.user_id or 0) > 0

    def poll(self, body=b''):
        try:
            _, data = self.post(body, self.token)
        except (OSError, http.client.HTTPException):
            with self.lock:
                self.errors += 1
            return
        now = time.monotonic()
        with self.lock:
            self.polls += 1
            for pid, payload in packets(data):
                if pid == S_SEND_MESSAGE:
                    sender, text, _ = message(payload)
                    self.inbox.append((sender, text, now))
                elif pid == S_RESTART:
                    self.restarts += 1
                else:
                    self.got.append((pid, payload))

    def join(self, channel):
        self.poll(packet(C_JOIN_CHANNEL, bstr(channel)))

    def say(self, channel, text):
        self.poll(packet(C_SEND_PUBLIC, bstr(self.name) + bstr(text) + bstr(channel) + struct.pack('<i', 0)))

    def pm(self, to, text):
        self.poll(packet(C_SEND_PM, bstr(self.name) + bstr(text) + bstr(to) + struct.pack('<i', 0)))

    @property
    def node(self):
        return self.token.split('~', 1)[0] if self.token and '~' in self.token else '?'


def make_accounts(args, names):
    hashed = subprocess.run(args.docker.split() + ['run', '--rm', 'httpd:2-alpine', 'htpasswd', '-nbBC', '10', 'x', PASSWORD_MD5],
                            check=True, capture_output=True, text=True).stdout.strip().split(':', 1)[1]
    rows = ','.join(f"('{n}', '{n.lower()}', '{hashed}', '{n}@cluster.test', '', '', '', 'TH')" for n in names)
    sql = ('INSERT IGNORE INTO phpbb_users (username, username_clean, user_password, user_email, user_sig, user_occ, '
           f'user_interests, country_acronym) VALUES {rows};')
    subprocess.run(args.docker.split() + ['exec', '-i', args.db, 'mysql', '-uroot', '-ptest', 'osu'],
                   input=sql, check=True, text=True, capture_output=True)


def load_only(args, names):
    """Load only, as a server sees players arrive: each logs in and polls from then on, all at once. The run is
    measured from when everyone is in, for --seconds."""
    players = [Player(args, n) for n in names]
    everyone_in = threading.Event()
    stop = threading.Event()
    logged, failed_logins = [], []
    lock = threading.Lock()
    sent, sent_lock = {}, threading.Lock()
    login_started = time.monotonic()

    def run(pl):
        try:
            ok = pl.login()
            if not ok:
                pl.why = f'HTTP {getattr(pl, "login_status", "?")}, user id {pl.user_id}, {getattr(pl, "login_note", "no notice")}'
        except (OSError, http.client.HTTPException) as ex:
            ok = False
            pl.why = type(ex).__name__ + ': ' + str(ex)[:80]
        with lock:
            (logged if ok else failed_logins).append(pl)
            if len(logged) + len(failed_logins) == len(players):
                everyone_in.set()
        if not ok:
            return
        while not stop.is_set():
            started = time.monotonic()
            if everyone_in.is_set() and random.random() < args.pm_chance:
                other = random.choice(players)
                if other is not pl and other.token:
                    key = f'{pl.name}->{other.name}@{started:.6f}'
                    with sent_lock:
                        sent[key] = (other.name, started)
                    pl.pm(other.name, key)
                    time.sleep(max(0.0, 1.0 - (time.monotonic() - started)))
                    continue
            pl.poll()
            time.sleep(max(0.0, 1.0 - (time.monotonic() - started)))

    threads = [threading.Thread(target=run, args=(pl,), daemon=True) for pl in players]
    for t in threads:
        t.start()
    everyone_in.wait()
    login_took = time.monotonic() - login_started
    for pl in players:   # count only the measured window
        with pl.lock:
            pl.polls = pl.errors = pl.restarts = 0
            pl.inbox.clear()
    with sent_lock:
        sent.clear()
    time.sleep(args.seconds)
    stop.set()
    for t in threads:
        t.join()
    for _ in range(3):   # the last messages
        for pl in logged:
            pl.poll()
        time.sleep(0.3)

    by_node = {}
    for pl in logged:
        by_node[pl.node] = by_node.get(pl.node, 0) + 1
    received = {t: at for pl in players for _, t, at in pl.inbox}
    lost = [k for k in sent if k not in received]
    delays = sorted(received[k] - sent[k][1] for k in sent if k in received)
    pct = lambda q: delays[min(len(delays) - 1, int(q * len(delays)))] if delays else 0
    polls = sum(pl.polls for pl in players)
    errors = sum(pl.errors for pl in players)
    restarts = sum(pl.restarts for pl in players)
    print(f'logged in: {len(logged)}/{len(players)} in {login_took:.1f}s ({len(logged) / max(login_took, 0.001):.0f}/s); sessions per node: {by_node}')
    print(f'load: {args.seconds}s, {polls} polls ({polls / max(args.seconds, 1):.0f}/s), {errors} errors, {restarts} restarts; '
          f'PMs {len(sent)} sent, {len(sent) - len(lost)} received, {len(lost)} lost; '
          f'delay p50 {pct(0.5) * 1000:.0f} ms, p95 {pct(0.95) * 1000:.0f} ms, p99 {pct(0.99) * 1000:.0f} ms (includes waiting for the next poll)')
    for pl in logged:
        try:
            pl.poll(packet(C_LOGOUT, struct.pack('<i', 0)))
        except (OSError, http.client.HTTPException):
            pass
    if failed_logins:
        reasons = {}
        for pl in failed_logins:
            reasons[getattr(pl, 'why', '?')] = reasons.get(getattr(pl, 'why', '?'), 0) + 1
        print('failed logins: ' + '; '.join(f'{n} x {r}' for r, n in sorted(reasons.items(), key=lambda kv: -kv[1])[:4]))
    ok = not failed_logins and not lost and not errors and not restarts
    print('ok' if ok else 'FAILED')
    return 0 if ok else 1


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument('--host', default='127.0.0.1')
    p.add_argument('--port', type=int, default=int(os.environ.get('LB_PORT', 18080)))
    p.add_argument('--players', type=int, default=20)
    p.add_argument('--seconds', type=int, default=30)
    p.add_argument('--pm-chance', type=float, default=0.2, help='per poll, during the load phase')
    p.add_argument('--docker', default='sudo docker')
    p.add_argument('--db', default='tomyum-cluster-test-db-1')
    p.add_argument('--offset', type=int, default=0, help='first account number (to split the load over several processes)')
    p.add_argument('--load-only', action='store_true', help='skip the channel, spectating and multiplayer rounds')
    p.add_argument('--accounts-only', action='store_true', help='make the accounts (on the database machine) and stop')
    p.add_argument('--skip-accounts', action='store_true', help='the accounts exist already (made with --accounts-only)')
    args = p.parse_args()

    names = [f'clustertest{i:03d}' for i in range(args.offset, args.offset + args.players)]
    if args.load_only and args.skip_accounts:
        return load_only(args, names)
    if not args.skip_accounts:
        for start in range(0, len(names), 500):
            make_accounts(args, names[start:start + 500])
    if args.accounts_only:
        print(f'{len(names)} accounts ready')
        return 0
    players = [Player(args, n) for n in names]
    failures = []

    # Logins, one after another: each list must have everyone before it.
    for i, pl in enumerate(players):
        if not pl.login():
            failures.append(f'{pl.name} could not log in')
        elif pl.login_presences < i:
            failures.append(f'{pl.name} saw {pl.login_presences} players at login, expected at least {i}')
    by_node = {}
    for pl in players:
        by_node[pl.node] = by_node.get(pl.node, 0) + 1
    print(f'logged in: {sum(1 for pl in players if pl.token)}/{len(players)}; sessions per node: {by_node}')
    if len(by_node) < 2 and not args.load_only:
        failures.append('every session is on one node: the cluster test needs two')
    # Each login lands on its player's home node (PlayerAffinity.Pick: rendezvous over the live nodes).
    nodes = sorted(n for n in by_node if n != '?')

    def home(name):
        key = name.replace('_', ' ').lower()
        return max(nodes, key=lambda n: (int.from_bytes(hashlib.sha256((key + '\n' + n).encode()).digest()[:8], 'big'), [-ord(c) for c in n]))
    away = [pl.name for pl in players if pl.token and pl.node != home(pl.name)]
    if away:
        failures.append(f'{len(away)} sessions not on their home node, e.g. {away[:3]}')
    for pl in players:   # drain the login announcements
        pl.poll()
        pl.inbox.clear()

    # Every player PMs the next one, then everyone polls until it's there.
    sent_at = time.monotonic()
    for i, pl in enumerate(players):
        pl.pm(players[(i + 1) % len(players)].name, f'hello {i}')
    deadline = time.monotonic() + 10
    while time.monotonic() < deadline and not all(pl.inbox for pl in players):
        for pl in players:
            pl.poll()
        time.sleep(0.3)
    cross = 0
    for i, pl in enumerate(players):
        prev = players[i - 1]
        got = [t for s, t, _ in pl.inbox if s == prev.name]
        if got != [f'hello {i - 1 if i else len(players) - 1}']:
            failures.append(f'{pl.name} ({pl.node}) got {got} from {prev.name} ({prev.node})')
        cross += prev.node != pl.node
    took = max((t for pl in players for _, _, t in pl.inbox), default=sent_at) - sent_at
    print(f'PM round: {len(players)} sent, {cross} between nodes, all in by {took:.2f}s')
    for pl in players:
        pl.inbox.clear()

    # The channel, spectating and multiplayer rounds need players on two nodes (and aren't load).
    if not (args.load_only or len(by_node) < 2):
        # A channel: everyone joins #english, two players (one per node, if they are) say something; everyone else hears both.
        for pl in players:
            pl.join('#english')
        speakers = [players[0]] + [pl for pl in players if pl.node != players[0].node][:1]
        for i, pl in enumerate(speakers):
            pl.say('#english', f'channel {i}')
        deadline = time.monotonic() + 10
        expect = {f'channel {i}' for i in range(len(speakers))}
        heard = lambda pl: {t for s, t, _ in pl.inbox if t.startswith('channel ')}
        while time.monotonic() < deadline and not all(heard(pl) >= expect - ({f'channel {speakers.index(pl)}'} if pl in speakers else set()) for pl in players):
            for pl in players:
                pl.poll()
            time.sleep(0.3)
        deaf = [pl.name for pl in players if heard(pl) < expect - ({f'channel {speakers.index(pl)}'} if pl in speakers else set())]
        print(f'channel round: {len(speakers)} speakers on {len({pl.node for pl in speakers})} node(s); {len(players) - len(deaf)}/{len(players)} heard everything')
        if deaf:
            failures.append(f'{len(deaf)} players missed #english messages, e.g. {deaf[:3]}')
        for pl in players:
            pl.inbox.clear()

        # Spectating: a host, two spectators on its node and two on the other; frames, chat, one leaving.
        host = players[0]
        same = [pl for pl in players[1:] if pl.node == host.node][:2]
        other = [pl for pl in players[1:] if pl.node != host.node][:2]
        watchers = same + other
        for pl in players:
            pl.poll()
            pl.got.clear()
            pl.inbox.clear()
        for w in watchers:
            w.poll(packet(C_START_SPECTATING, struct.pack('<i', host.user_id)))

        def settle(check, seconds=8):
            end = time.monotonic() + seconds
            while time.monotonic() < end and not check():
                for pl in [host] + watchers:
                    pl.poll()
                time.sleep(0.2)
            return check()

        joined = lambda: {struct.unpack('<i', p[:4])[0] for pid, p in host.got if pid == S_SPECTATOR_JOINED} >= {w.user_id for w in watchers}
        if not settle(joined):
            failures.append(f'spectating: the host saw {[struct.unpack("<i", p[:4])[0] for pid, p in host.got if pid == S_SPECTATOR_JOINED]} join, expected {[w.user_id for w in watchers]}')
        for w in watchers:
            if not any(pid == S_CHANNEL_JOIN for pid, _ in w.got):
                failures.append(f'spectating: {w.name} ({w.node}) got no #spectator tab')
        last = watchers[-1]
        fellows = {struct.unpack('<i', p[:4])[0] for pid, p in last.got if pid == S_FELLOW_JOINED}
        if fellows != {w.user_id for w in watchers[:-1]}:
            failures.append(f'spectating: the last spectator was told of {fellows}, expected {[w.user_id for w in watchers[:-1]]}')

        for n in range(3):
            host.poll(packet(C_SPECTATE_FRAMES, bytes([n]) * 40))
        frames = lambda w: [p for pid, p in w.got if pid == S_SPECTATE_FRAMES]
        settle(lambda: all(len(frames(w)) >= 3 for w in watchers))
        for w in watchers:
            if len(frames(w)) != 3:
                failures.append(f'spectating: {w.name} ({w.node}) got {len(frames(w))} frame bundles, expected 3')

        last.say('#spectator', 'spectator chat')
        hears = lambda pl: any(t == 'spectator chat' for _, t, _ in pl.inbox)
        settle(lambda: all(hears(pl) for pl in [host] + watchers[:-1]))
        deaf = [pl.name for pl in [host] + watchers[:-1] if not hears(pl)]
        if deaf:
            failures.append(f'spectating: #spectator chat from another node missed by {deaf}')

        last.poll(packet(C_STOP_SPECTATING))
        left = lambda: any(pid == S_SPECTATOR_LEFT and struct.unpack('<i', p[:4])[0] == last.user_id for pid, p in host.got)
        told = lambda: all(any(pid == S_FELLOW_LEFT and struct.unpack('<i', p[:4])[0] == last.user_id for pid, p in w.got) for w in watchers[:-1])
        if not settle(lambda: left() and told()):
            failures.append(f'spectating: a spectator leaving from another node was not seen (host {left()}, others {told()})')
        for w in watchers[:-1]:
            w.poll(packet(C_STOP_SPECTATING))
        print(f'spectating: host on {host.node}, spectators {[w.node for w in watchers]}; '
              f'frames {[len(frames(w)) for w in watchers]}, chat heard by {4 - len(deaf)}/4')
        for pl in players:
            pl.got.clear()
            pl.inbox.clear()

        # Multiplayer: a room on the host's node; a player from the other node joins, readies, chats, plays and leaves;
        # lobby viewers on both nodes see it come and go.
        host = players[0]
        guest = next(pl for pl in players if pl.node != host.node)
        viewers = [next(pl for pl in players[1:] if pl.node == host.node and pl is not guest),
                   next(pl for pl in players if pl.node != host.node and pl is not guest)]
        room_players = [host, guest] + viewers
        for pl in room_players:
            pl.poll()
            pl.got.clear()
            pl.inbox.clear()
        viewers[0].poll(packet(C_JOIN_LOBBY))
        viewers[1].poll(packet(C_JOIN_LOBBY))
        room = (struct.pack('<HBBI', 0, 0, 0, 0) + bstr('cluster room') + bstr('') + bstr('a map') + struct.pack('<i', 1)
                + bstr('') + bytes([1] * 16) + bytes(16) + struct.pack('<i', 0) + bytes([0, 0, 0, 0]) + struct.pack('<i', 0))
        host.poll(packet(C_CREATE_MATCH, room))

        def settle_room(check, seconds=8):
            end = time.monotonic() + seconds
            while time.monotonic() < end and not check():
                for pl in room_players:
                    pl.poll()
                time.sleep(0.2)
            return check()

        joined_ids = [struct.unpack('<H', p[:2])[0] for pid, p in host.got if pid == S_MATCH_JOIN_SUCCESS]
        room_id = joined_ids[0] if joined_ids else None
        has = lambda pl, pid: any(x == pid for x, _ in pl.got)
        if room_id is None:
            failures.append('multiplayer: the host could not make a room')
        else:
            if not settle_room(lambda: all(has(v, S_NEW_MATCH) for v in viewers)):
                failures.append(f'multiplayer: lobby viewers saw the new room: {[has(v, S_NEW_MATCH) for v in viewers]}')
            late = next(pl for pl in players if pl.node != host.node and pl not in room_players)
            late.got.clear()
            late.poll(packet(C_JOIN_LOBBY))
            if not any(pid == S_NEW_MATCH and struct.unpack('<H', p[:2])[0] == room_id for pid, p in late.got):
                failures.append('multiplayer: a lobby opened on the other node did not list the room')

            host.got.clear()
            guest.poll(packet(C_JOIN_MATCH, struct.pack('<i', room_id) + bstr('')))
            if not settle_room(lambda: has(guest, S_MATCH_JOIN_SUCCESS) and has(host, S_UPDATE_MATCH)):
                failures.append(f'multiplayer: joining from the other node: guest joined {has(guest, S_MATCH_JOIN_SUCCESS)}, host told {has(host, S_UPDATE_MATCH)}')
            host.got.clear()
            guest.poll(packet(C_MATCH_READY))
            guest.say('#multiplayer', 'ready from the other node')
            if not settle_room(lambda: has(host, S_UPDATE_MATCH) and any(t == 'ready from the other node' for _, t, _ in host.inbox)):
                failures.append('multiplayer: the host missed the guest getting ready or its #multiplayer message')
            host.poll(packet(C_MATCH_START))
            if not settle_room(lambda: has(guest, S_MATCH_START)):
                failures.append('multiplayer: the guest never got the start')
            guest.poll(packet(C_MATCH_COMPLETE))
            host.poll(packet(C_MATCH_COMPLETE))
            if not settle_room(lambda: has(guest, S_MATCH_COMPLETE) and has(host, S_MATCH_COMPLETE)):
                failures.append(f'multiplayer: completion: host {has(host, S_MATCH_COMPLETE)}, guest {has(guest, S_MATCH_COMPLETE)}')
            guest.poll(packet(C_PART_MATCH))
            host.poll(packet(C_PART_MATCH))
            disposed = lambda v: any(pid == S_DISPOSE_MATCH and struct.unpack('<i', p[:4])[0] == room_id for pid, p in v.got)
            if not settle_room(lambda: all(disposed(v) for v in viewers)):
                failures.append(f'multiplayer: lobby viewers saw the room close: {[disposed(v) for v in viewers]}')
            print(f'multiplayer: room {room_id} on {host.node}, guest on {guest.node}, lobby viewers on {[v.node for v in viewers]}')
        for pl in players:
            pl.got.clear()
            pl.inbox.clear()

    # Load: everyone polls once a second, PMing someone now and then.
    sent, stop = {}, time.monotonic() + args.seconds
    sent_lock = threading.Lock()

    def run(pl):
        while time.monotonic() < stop:
            started = time.monotonic()
            if random.random() < args.pm_chance:
                other = random.choice(players)
                if other is not pl:
                    key = f'{pl.name}->{other.name}@{started:.6f}'
                    with sent_lock:
                        sent[key] = (other.name, started)
                    pl.pm(other.name, key)
                    continue
            pl.poll()
            time.sleep(max(0.0, 1.0 - (time.monotonic() - started)))

    threads = [threading.Thread(target=run, args=(pl,)) for pl in players]
    for t in threads:
        t.start()
    for t in threads:
        t.join()
    for _ in range(5):   # the last messages
        for pl in players:
            pl.poll()
        time.sleep(0.3)

    received = {t: (pl.name, at) for pl in players for _, t, at in pl.inbox}
    lost = [k for k in sent if k not in received]
    delays = sorted(received[k][1] - sent[k][1] for k in sent if k in received)
    polls = sum(pl.polls for pl in players)
    errors = sum(pl.errors for pl in players)
    restarts = sum(pl.restarts for pl in players)
    pct = lambda q: delays[min(len(delays) - 1, int(q * len(delays)))] if delays else 0
    print(f'load: {args.seconds}s, {polls} polls ({polls / max(args.seconds, 1):.0f}/s), {errors} errors, {restarts} restarts; '
          f'PMs {len(sent)} sent, {len(sent) - len(lost)} received, {len(lost)} lost; '
          f'delay p50 {pct(0.5) * 1000:.0f} ms, p95 {pct(0.95) * 1000:.0f} ms (includes waiting for the next poll)')
    if lost:
        node = {pl.name: pl.node for pl in players}
        too_fast = {pl.name for pl in players for s, t, _ in pl.inbox if s == 'BanchoBot' and 'too fast' in t}
        detail = [f"{k.split('@')[0]} ({node[k.split('->')[0]]} -> {node[k.split('->')[1].split('@')[0]]}"
                  f"{', sender was told too fast' if k.split('->')[0] in too_fast else ''})" for k in lost[:5]]
        failures.append(f'{len(lost)} PMs lost: {detail}')
    if errors or restarts:
        failures.append(f'{errors} failed polls, {restarts} sessions told to reconnect')

    for pl in players:
        pl.poll(packet(C_LOGOUT, struct.pack('<i', 0)))

    if failures:
        print('FAILED:\n  ' + '\n  '.join(failures))
        return 1
    print('ok')
    return 0


if __name__ == '__main__':
    sys.exit(main())
