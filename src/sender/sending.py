#!/usr/bin/env python3
"""Sends files to iPhones, iPads and Macs for the tray.

Reads one JSON command a line and writes one JSON event a line; the log goes to
the error stream. The protocol and most of the work are WinAWDL's engine.py (MIT,
in the same folder when packaged). Two things differ here: there is no AWDL
network adapter, so receivers are found through awdl_netd's mDNS proxy and
reached through its outbound proxy, and receiving stays with receiver.py.

Commands: {"do": "look", "on": true}, {"do": "send", "id": "1", "peer": ...,
"files": [...]}, {"do": "cancel", "id": "1"}, {"do": "name", "name": ...},
{"do": "quit"}. The end of the input is a quit as well.

Events: ready, looking {on}, peer {id, name, model}, peer_gone {id},
unwilling {count}, send {id, state, total, done, reason, detail} with the states
asking, sending, finishing, sent, declined, refused, cancelled and failed."""
import argparse
import http.client
import json
import logging
import socket
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
for folder in (HERE, HERE.parents[1] / 'upstream' / 'winawdl' / 'airdrop'):
    if (folder / 'engine.py').is_file():
        sys.path.insert(0, str(folder))
        break

if not (HERE / 'dropbridge_identity.py').is_file():
    sys.path.insert(0, str(HERE.parent))
import dropbridge_identity
import engine  # noqa: E402
import identity  # noqa: E402
import mdns  # noqa: E402
import receiver  # noqa: E402
import sender  # noqa: E402

PROTOCOL = 1
MDNS_PORT = 15353
PROXY_PORT = 8772
ASK_PERIOD_SECONDS = 1.0
LISTEN_SECONDS = 0.3


def sending_identity(keys_dir):
    return dropbridge_identity.ensure_pair(keys_dir, sending=True)


class ProxyConnection(http.client.HTTPConnection):
    """HTTPS to a receiver on AWDL, through awdl_netd's outbound proxy."""

    proxy_port = PROXY_PORT

    def __init__(self, address, port, _scope, context, timeout):
        super().__init__(address, port, timeout=timeout)
        self.context = context

    def connect(self):
        sock = socket.create_connection(('127.0.0.1', self.proxy_port), timeout=self.timeout)
        try:
            sock.sendall(f'CONNECT {self.host} {self.port}\n'.encode('ascii'))
            self.sock = self.context.wrap_socket(sock)
        except OSError:
            sock.close()
            raise


class ProxyBrowser:
    """Asks for AirDrop receivers through awdl_netd's mDNS proxy."""

    def __init__(self, port):
        self.port = port
        self.instances = mdns.Instances(receiver.SERVICE_TYPE)
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.bind(('127.0.0.1', 0))
        self.sock.settimeout(LISTEN_SECONDS)
        self._next_ask = 0.0

    def poll(self):
        now = time.monotonic()
        try:
            if now >= self._next_ask:
                self._next_ask = now + ASK_PERIOD_SECONDS
                self.sock.sendto(mdns.query(self.instances.questions()),
                                 ('127.0.0.1', self.port))
            while time.monotonic() < now + LISTEN_SECONDS:
                self.instances.feed(self.sock.recv(mdns.MAX_PACKET), None)
        except socket.timeout:
            pass
        except OSError:
            # Windows reports the proxy's closed port here while the link
            # restarts; it is back within a second.
            time.sleep(LISTEN_SECONDS)

    def devices(self):
        return {key: where for key, where
                in self.instances.devices(engine.PEER_SILENCE_SECONDS).items() if where[0]}

    def close(self):
        self.sock.close()


class Looking(engine.Looking):
    def __init__(self, events, context, port):
        super().__init__(events, context, None)
        self.port = port

    def _run(self, scope, stop):
        browser = ProxyBrowser(self.port)
        try:
            self.events.say('looking', on=True)
            while not stop.is_set():
                browser.poll()
                self._reconcile(browser.devices(), scope, stop)
        finally:
            browser.close()


class Name:
    def __init__(self, name):
        self.name = name


def serve(commands, events, args):
    context = sender.client_context(args.keys)
    name = Name(args.name)
    looking = Looking(events, context, args.mdns_port)
    looking.link(0)
    sending = engine.Sending(events, name, looking, context)
    events.say('ready', protocol=PROTOCOL)
    try:
        for line in commands:
            if not line.strip():
                continue
            try:
                command = json.loads(line.lstrip('\ufeff'))
                do = command.get('do')
            except (ValueError, AttributeError):
                events.say('error', reason='a command is one JSON object a line')
                continue
            if do == 'quit' or events.closed.is_set():
                break
            if do == 'look':
                looking.look(bool(command.get('on')))
            elif do == 'send':
                sending.start(str(command.get('id')), command.get('peer'),
                              [str(path) for path in command.get('files') or []], 0)
            elif do == 'cancel':
                sending.cancel(str(command.get('id')))
            elif do == 'name':
                name.name = str(command.get('name') or name.name)
            else:
                events.say('error', reason=f'unknown command {do!r}')
    finally:
        looking.look(False)


def parse_args(argv):
    parser = argparse.ArgumentParser(description=__doc__.split('\n\n')[0])
    parser.add_argument('--name', default=socket.gethostname().split('.')[0],
                        help='the name receivers show')
    parser.add_argument('--keys', required=True, help="the data folder's keys")
    parser.add_argument('--mdns-port', type=int, default=MDNS_PORT)
    parser.add_argument('--proxy-port', type=int, default=PROXY_PORT)
    parser.add_argument('--trace', action='store_true')
    return parser.parse_args(argv)


def main(argv=None):
    args = parse_args(argv)
    for stream in (sys.stdin, sys.stdout, sys.stderr):
        stream.reconfigure(encoding='utf-8')
    logging.basicConfig(level=logging.DEBUG if args.trace else logging.INFO,
                        stream=sys.stderr, format='%(asctime)s %(levelname)s %(message)s')
    events = engine.Events(sys.stdout)
    sender.Connection = ProxyConnection
    ProxyConnection.proxy_port = args.proxy_port
    sender.identity.ensure_self_signed = sending_identity
    try:
        serve(sys.stdin, events, args)
    except (identity.IdentityError, ImportError, OSError) as error:
        logging.exception('cannot send')
        events.say('fatal', detail=str(error))
        return 2
    return 0


if __name__ == '__main__':
    sys.exit(main())
