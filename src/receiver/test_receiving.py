"""Receiver confirmation and proxy announcements over loopback, without a radio."""
import http.client
import io
import json
import os
from pathlib import Path
import plistlib
import queue
import socket
import ssl
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'upstream' / 'winawdl' / 'airdrop'))
sys.path.insert(0, str(Path(__file__).resolve().parent))
import receiving
import sender


class Events(io.StringIO):
    def __init__(self):
        super().__init__()
        self.prompts = []
        self.uploads = queue.Queue()
        self.waiting = queue.Queue()
        self.pauses = queue.Queue()
        self.discovery = queue.Queue()
        self.commands = queue.Queue()
        self.choice = 'reject'

    def write(self, text):
        if text.strip():
            event = json.loads(text)
            if event['event'] == 'uploads':
                self.uploads.put(event)
            if event['event'] == 'waiting':
                self.waiting.put(event['count'])
            if event['event'] == 'paused':
                self.pauses.put(event['idle'])
            if event['event'] == 'mdns':
                self.discovery.put(event['degraded'])
            if event['event'] == 'ask':
                self.prompts.append(event)
                if self.choice:
                    self.commands.put(event['id'] + ' ' + self.choice)
        return super().write(text)


class AnnouncerTest(unittest.TestCase):
    def setUp(self):
        self.events = Events()
        self.proxy = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.addCleanup(self.proxy.close)
        self.proxy.bind(('127.0.0.1', 0))
        self.proxy.settimeout(3)
        self.service = receiving.mdns.Service(receiving.receiver.SERVICE_TYPE, '123456abcdef',
                                              'test.local', 'fe80::1', 8771, 'flags=1019')
        self.ann = receiving.Announcer(self.service, self.proxy.getsockname()[1],
                                       receiving.Approval('.', self.events))
        self.ann.RETRY_SECONDS = 0.01
        self.addCleanup(self.ann.stop)

    def broken(self):
        sock = mock.MagicMock()
        sock.__enter__.return_value = sock
        sock.recv.side_effect = ConnectionResetError(10054, 'UDP reset')
        return sock

    def test_reset_then_real_udp_and_query(self):
        first = self.broken()
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as second, \
                mock.patch.object(socket, 'socket', side_effect=[first, second]):
            self.ann.start()
            try:
                for _ in range(3):
                    packet, address = self.proxy.recvfrom(9000)
                    self.assertEqual(packet, self.service.response())
                first.__exit__.assert_called_once()
                self.proxy.sendto(receiving.mdns.query([(self.service.type_name, 12)]), address)
                self.proxy.settimeout(0.4)
                for _ in range(2):
                    self.assertEqual(self.proxy.recv(9000), packet)
                self.assertTrue(self.events.discovery.empty())
            finally:
                self.ann.stop()
            self.assertEqual(self.proxy.recv(9000), self.service.response(alive=False))

    def test_repeated_errors_report_and_clear_once(self):
        send_error = self.broken()
        send_error.send.side_effect = OSError('send failed')
        reply_error = self.broken()
        reply_error.recv.side_effect = [receiving.mdns.query([(self.service.type_name, 12)])]
        reply_error.send.side_effect = [1, 1, 1, OSError('reply failed')]
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as good, \
                mock.patch.object(socket, 'socket', side_effect=[
                    OSError('open failed'), send_error, self.broken(), reply_error, good]):
            self.ann.start()
            try:
                self.assertTrue(self.events.discovery.get(timeout=3))
                self.assertEqual(self.proxy.recv(9000), self.service.response())
                self.assertFalse(self.events.discovery.get(timeout=3))
                self.assertTrue(self.events.discovery.empty())
                self.assertTrue(self.ann.thread.is_alive())
            finally:
                self.ann.stop()

    def test_stop_interrupts_retry(self):
        self.ann.RETRY_SECONDS = 8
        self.ann.ALERT_AFTER = 1
        with mock.patch.object(socket, 'socket', side_effect=OSError('open failed')):
            self.ann.start()
            self.assertTrue(self.events.discovery.get(timeout=2))
            start = time.monotonic()
            self.ann.stop()
            self.assertLess(time.monotonic() - start, 1)
            self.assertFalse(self.ann.thread.is_alive())

    def test_watchdog_replaces_only_dead_worker(self):
        with mock.patch.object(self.ann, '_run', return_value=None):
            self.ann.start()
            dead = self.ann.thread
            dead.join(1)
        self.ann.start()
        worker = self.ann.thread
        self.assertIsNot(dead, worker)
        self.assertEqual(self.proxy.recv(9000), self.service.response())
        self.ann.start()
        self.assertIs(self.ann.thread, worker)
        self.ann.stop()
        self.ann.start()
        self.assertIs(self.ann.thread, worker)
        self.assertFalse(worker.is_alive())


class IdentityTest(unittest.TestCase):
    def test_wrong_key_reissues_receiver_certificate(self):
        with tempfile.TemporaryDirectory() as tmp:
            pair = receiving.dropbridge_identity.ensure_pair
            cert, key = map(Path, pair(tmp))
            old = cert.read_bytes()
            wrong_key = Path(pair(Path(tmp) / 'other')[1]).read_bytes()
            key.write_bytes(wrong_key)
            trust = Path(tmp) / 'trusted-devices.json'
            trust.write_text('{}')
            receiving.server_context(tmp)
            self.assertEqual(key.read_bytes(), wrong_key)
            repaired = cert.read_bytes()
            self.assertNotEqual(repaired, old)
            self.assertEqual(next(Path(tmp).glob('repair-*/' + cert.name)).read_bytes(), old)
            receiving.server_context(tmp)
            self.assertEqual(cert.read_bytes(), repaired)
            self.assertEqual(trust.read_text(), '{}')
            self.assertEqual(len(list(Path(tmp).glob('repair-*'))), 1)

    def test_interrupted_repair_keeps_replacement_key(self):
        with tempfile.TemporaryDirectory() as tmp:
            local = receiving.dropbridge_identity
            cert, key = map(Path, local.ensure_pair(tmp))
            key.write_bytes(b'incomplete')
            publish = local._publish
            def interrupt(path, data):
                if path == cert:
                    raise OSError('interrupted')
                publish(path, data)
            with mock.patch.object(local, '_publish', side_effect=interrupt):
                with self.assertRaises(OSError):
                    receiving.server_context(tmp)
            fresh = key.read_bytes()
            self.assertNotEqual(fresh, b'incomplete')
            self.assertEqual(next(Path(tmp).glob('repair-*/' + key.name)).read_bytes(), b'incomplete')
            receiving.server_context(tmp)
            self.assertEqual(key.read_bytes(), fresh)


class ReceiveTest(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.dest = self.root / 'received'
        self.dest.mkdir()
        self.keys = str(self.root / 'server')
        self.events = Events()
        self.gate = receiving.Approval(self.keys, self.events, timeout=2)
        settings = receiving.receiver.parse_args(['--keys', self.keys, '--outdir', str(self.dest),
                                                  '--port', '0', '--name', 'PC'])
        self.server = receiving.listen(settings, self.gate)
        threading.Thread(target=self.server.serve_forever, args=(0.02,), daemon=True).start()
        threading.Thread(target=self.gate.commands, args=(iter(self.events.commands.get, None),),
                         daemon=True).start()
        self.addCleanup(self.server.server_close)
        self.addCleanup(self.server.shutdown)
        self.addCleanup(self.events.commands.put, None)
        self.file = self.root / '照片.jpg'
        self.file.write_bytes(b'abc' * 50000)
        self.files = sender.outgoing([str(self.file)])

    def connect(self, device='phone'):
        ctx = sender.client_context(str(self.root / device)) if device else ssl._create_unverified_context()
        conn = http.client.HTTPSConnection(*self.server.server_address, context=ctx, timeout=4)
        self.addCleanup(conn.close)
        return conn

    def post(self, conn, path, body, content='application/octet-stream'):
        conn.request('POST', path, body, {'Content-Type': content})
        response = conn.getresponse()
        response.read()
        return response.status

    def ask(self, conn, choice):
        self.events.choice = choice
        ask = sender.ask_body('同名设备', self.files, 'T')
        return self.post(conn, '/Ask', plistlib.dumps(ask))

    def upload(self, conn):
        return self.post(conn, '/Upload', sender.archive_body(self.files, sender.Progress(150000)),
                         'application/x-dvzip')

    def assert_refused(self, conn):
        # Wait for the HTTP response before writing a body the receiver will
        # never read. Otherwise Winsock can report a reset ahead of the 401.
        conn.putrequest('POST', '/Upload')
        conn.putheader('Content-Type', 'application/x-dvzip')
        conn.putheader('Content-Length', '1024')
        conn.putheader('Expect', '100-continue')
        conn.endheaders()
        response = conn.getresponse()
        self.assertEqual(response.status, 401)
        response.read()

    def test_once_only(self):
        conn = self.connect()
        self.assertEqual(self.post(conn, '/Discover', b''), 200)
        self.assertFalse(self.events.prompts)
        self.assertEqual(self.ask(conn, 'accept'), 200)
        self.assertFalse(list(self.dest.iterdir()))
        self.assertEqual(self.upload(conn), 200)
        self.assertEqual((self.dest / self.file.name).read_bytes(), self.file.read_bytes())
        self.assert_refused(conn)
        self.assertEqual(self.ask(self.connect(), 'reject'), 401)
        self.assertFalse(self.gate.path.exists())

    def test_two_uploads_and_rejected_third(self):
        # Both requests have the same (absent) TransferID. Keep both bodies
        # outstanding until a third request has been refused.
        body = b''.join(sender.archive_body(self.files, sender.Progress(150000)))
        clients = [self.connect() for _ in range(3)]
        for index, conn in enumerate(clients):
            self.assertEqual(self.ask(conn, 'accept'), 200)
            conn.putrequest('POST', '/Upload')
            conn.putheader('Content-Type', 'application/x-dvzip')
            conn.putheader('Content-Length', str(len(body)))
            conn.endheaders()
            if index < 2:
                self.assertEqual(self.events.uploads.get(timeout=2)['active'], index + 1)
        self.assertEqual(clients[2].getresponse().status, 503)
        self.assertEqual(len(self.gate.uploads), 2)
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as proxy:
            proxy.bind(('127.0.0.1', 0))
            service = receiving.mdns.Service(receiving.receiver.SERVICE_TYPE, '123456abcdef',
                                             'test.local', 'fe80::1', 8771, 'flags=1019')
            ann = receiving.Announcer(service, proxy.getsockname()[1], self.gate)
            ann.start()
            try:
                clients[1].send(body)
                response = clients[1].getresponse()
                self.assertEqual(response.status, 200)
                response.read()
                self.assertEqual(self.events.uploads.get(timeout=2)['active'], 1)
                proxy.settimeout(0.35)
                with self.assertRaises(TimeoutError):
                    proxy.recv(9000)
                clients[0].send(body)
                response = clients[0].getresponse()
                self.assertEqual(response.status, 200)
                response.read()
                self.assertEqual(self.events.uploads.get(timeout=2)['active'], 0)
                proxy.settimeout(2)
                self.assertEqual(proxy.recv(9000), service.response())
                self.assertTrue(self.events.uploads.empty())
                for name in ('照片.jpg', '照片-1.jpg'):
                    self.assertEqual((self.dest / name).read_bytes(), self.file.read_bytes())
            finally:
                ann.stop()

    def test_waiting_for_next_upload(self):
        conn = self.connect()
        for choice in ('trust', 'reject'):
            self.assertEqual(self.ask(conn, choice), 200)
            self.assertEqual(self.events.waiting.get(timeout=2), 1)
            self.events.commands.put('\ufeffpause check')
            self.assertFalse(self.events.pauses.get(timeout=2))
            self.assertEqual(self.upload(conn), 200)
            self.assertEqual(self.events.waiting.get(timeout=2), 0)
            # The HTTP reply can arrive before the handler's finally block.
            self.assertEqual(self.events.uploads.get(timeout=2)['active'], 1)
            self.assertEqual(self.events.uploads.get(timeout=2)['active'], 0)
        self.assertEqual(len(self.events.prompts), 1)
        self.events.commands.put('pause restart')
        self.assertTrue(self.events.pauses.get(timeout=2))
        self.assertEqual(self.ask(conn, 'accept'), 503)
        self.events.commands.put('resume restart')
        self.assertEqual(self.ask(self.connect(), 'accept'), 200)

    def test_waiting_expiry_and_disconnect(self):
        conn = self.connect()
        self.assertEqual(self.ask(conn, 'accept'), 200)
        self.assertEqual(self.events.waiting.get(timeout=2), 1)
        self.gate.UPLOAD_WINDOW = 0.25
        late = self.connect()
        self.assertEqual(self.ask(late, 'accept'), 200)
        self.assertEqual(self.events.waiting.get(timeout=2), 2)
        self.assertEqual(self.events.waiting.get(timeout=2), 1)
        self.assert_refused(late)
        conn.close()
        self.assertEqual(self.events.waiting.get(timeout=2), 0)
        self.assertFalse(self.gate.waiting)

    def test_interrupted_body(self):
        conn = self.connect()
        self.assertEqual(self.ask(conn, 'accept'), 200)
        conn.putrequest('POST', '/Upload')
        conn.putheader('Content-Type', 'application/x-dvzip')
        conn.putheader('Content-Length', '10000')
        conn.endheaders()
        self.assertEqual(self.events.uploads.get(timeout=2)['active'], 1)
        conn.close()
        self.assertEqual(self.events.uploads.get(timeout=2)['active'], 0)
        self.assertFalse(self.gate.uploads)
        self.assertFalse(list(self.dest.iterdir()))

    def test_pinned_key_not_name(self):
        self.assertEqual(self.ask(self.connect(), 'trust'), 200)
        self.assertTrue(self.events.prompts[0]['canTrust'])
        self.assertEqual(len(json.loads(self.gate.path.read_text())), 1)
        self.assertEqual(self.ask(self.connect(), 'reject'), 200)
        self.assertEqual(len(self.events.prompts), 1)
        self.assertEqual(self.ask(self.connect('another'), 'reject'), 401)
        self.assertEqual(len(self.events.prompts), 2)
        self.events.commands.put('forget')
        self.assertEqual(self.ask(self.connect(), 'reject'), 401)
        self.assertFalse(self.gate.path.exists())

    def test_resumed_session(self):
        # A sender may continue its last TLS session on a new connection. That
        # must work, and it is still the same device.
        ask = plistlib.dumps(sender.ask_body('同名设备', self.files, 'T'))
        head = f'POST /Ask HTTP/1.1\r\nHost: pc\r\nContent-Length: {len(ask)}\r\n\r\n'
        for version in (ssl.TLSVersion.TLSv1_2, ssl.TLSVersion.TLSv1_3):
            with self.subTest(version.name):
                ctx = sender.client_context(str(self.root / version.name))
                ctx.minimum_version = ctx.maximum_version = version
                prompts, session = len(self.events.prompts), None
                for resumed in (False, True):
                    # The first connection is trusted; a second prompt would refuse.
                    self.events.choice = 'reject' if resumed else 'trust'
                    raw = socket.create_connection(self.server.server_address, timeout=4)
                    with ctx.wrap_socket(raw, session=session) as conn:
                        conn.sendall(head.encode() + ask)
                        self.assertIn(b' 200 ', conn.recv(4096))
                        self.assertEqual(conn.session_reused, resumed)
                        session = conn.session
                self.assertEqual(len(self.events.prompts), prompts + 1)

    def test_no_certificate(self):
        self.assertEqual(self.ask(self.connect(None), 'trust'), 200)
        self.assertFalse(self.events.prompts[0]['canTrust'])
        self.assertFalse(self.gate.path.exists())
        self.assertEqual(self.ask(self.connect(None), 'reject'), 401)

    def test_timeout_and_missing_approval(self):
        self.gate.timeout = 0.1
        self.assertEqual(self.ask(self.connect(), None), 401)
        self.events.commands.put(self.events.prompts[0]['id'] + ' trust')
        self.assert_refused(self.connect())
        self.assertFalse(list(self.dest.iterdir()))
        self.assertFalse(self.gate.path.exists())

    def test_links_do_not_authorize_files(self):
        conn = self.connect()
        ask = plistlib.dumps({'TransferType': {'links': {}}, 'Items': ['https://example.org/']})
        self.assertEqual(self.post(conn, '/Ask', ask), 401)
        self.assertFalse(list(self.dest.iterdir()))
        self.events.choice = 'accept'
        conn = self.connect()
        self.assertEqual(self.post(conn, '/Ask', ask), 200)
        self.assert_refused(conn)
        self.assertEqual(len(list(self.dest.glob('*.url'))), 1)


class ProcessTest(unittest.TestCase):
    def test_tray_protocol(self):
        # Run the real entry point against a dummy UDP proxy bound only on
        # loopback. Never connect to the user's running netd or receiver.
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        root = Path(tmp.name)
        address = root / 'address'
        address.write_text('fe80::1', encoding='ascii')
        proxy = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        proxy.bind(('127.0.0.1', 0))
        self.addCleanup(proxy.close)
        ctx = sender.client_context(str(root / 'phone'))
        ask = plistlib.dumps({'SenderComputerName': '小林', 'Files': [{'FileName': '照片.jpg'}]})
        for first in (True, False):
            with socket.create_server(('127.0.0.1', 0)) as reservation:
                port = reservation.getsockname()[1]
            env = dict(os.environ, PYTHONPATH=str(Path(sender.__file__).parent) + os.pathsep +
                       os.environ.get('PYTHONPATH', ''))
            with subprocess.Popen(
                    [sys.executable, '-B', '-u', receiving.__file__, '--keys', str(root / 'pc'),
                     '--name', 'PC', '--outdir', tmp.name, '--port', str(port),
                     '--listen', '127.0.0.1', '--mdns-address-file', str(address),
                     '--mdns-proxy-port', str(proxy.getsockname()[1])],
                    stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                    env=env, text=True, errors='replace') as proc:
                messages = queue.Queue()
                def read(stream, output):
                    for line in stream:
                        output.put(line)
                threading.Thread(target=read, args=(proc.stdout, messages), daemon=True).start()
                logs = queue.Queue()
                threading.Thread(target=read, args=(proc.stderr, logs), daemon=True).start()
                conn = http.client.HTTPSConnection('127.0.0.1', port, context=ctx, timeout=4)
                try:
                    self.assertIn('receiving as PC', logs.get(timeout=5))
                    if first:
                        conn.request('POST', '/Ask', ask)
                        cancelled = json.loads(messages.get(timeout=3))
                        conn.close()
                        self.assertEqual(json.loads(messages.get(timeout=3)),
                                         {'event': 'closed', 'id': cancelled['id']})
                    conn.request('POST', '/Ask', ask)
                    if first:
                        event = json.loads(messages.get(timeout=3))
                        self.assertEqual(event['sender'], '小林')
                        self.assertTrue(event['canTrust'])
                        proc.stdin.write(event['id'] + ' trust\n')
                        proc.stdin.flush()
                    response = conn.getresponse()
                    self.assertEqual(response.status, 200)
                    response.read()
                    if first:
                        self.assertEqual(json.loads(messages.get(timeout=3))['event'], 'closed')
                    self.assertEqual(json.loads(messages.get(timeout=3)), {'event': 'waiting', 'count': 1})
                finally:
                    conn.close()
                    proc.terminate()
                    proc.wait(timeout=5)


if __name__ == '__main__':
    unittest.main()
