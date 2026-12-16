"""Receiver confirmation over loopback TLS, with no radio, mDNS or desktop access."""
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
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'upstream' / 'winawdl' / 'airdrop'))
sys.path.insert(0, str(Path(__file__).resolve().parent))
import receiving
import sender


class Events(io.StringIO):
    def __init__(self):
        super().__init__()
        self.prompts = []
        self.uploads = queue.Queue()
        self.commands = queue.Queue()
        self.choice = 'reject'

    def write(self, text):
        if text.strip():
            event = json.loads(text)
            if event['event'] == 'uploads':
                self.uploads.put(event)
            if event['event'] == 'ask':
                self.prompts.append(event)
                if self.choice:
                    self.commands.put(event['id'] + ' ' + self.choice)
        return super().write(text)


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
                    if not first:
                        self.assertTrue(messages.empty(), 'trusted key prompted after restart')
                finally:
                    conn.close()
                    proc.terminate()
                    proc.wait(timeout=5)


if __name__ == '__main__':
    unittest.main()
