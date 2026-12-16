"""The tray's sending process against a receiver behind stand-ins for awdl_netd's
two proxies, all on this computer. Run: python -m unittest src/sender/test_sending.py"""
import json
import os
import plistlib
import socket
import ssl
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import sending  # noqa: E402
import identity  # noqa: E402
import mdns  # noqa: E402
import transfer  # noqa: E402

ADDRESS = 'fe80::1:2:3:4'
WAIT_SECONDS = 20


class Phone(BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'

    def log_message(self, *_):
        pass

    def answer(self, status=200, body=b''):
        self.send_response(status)
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        told = self.server.told
        if self.path == '/Upload':
            with tempfile.TemporaryFile() as raw:
                transfer.read_request_body(self.rfile, self.headers, raw, 1 << 30)
                told['names'] = transfer.store_upload(
                    raw, told['folder'], 't', transfer.ReceiveBudget(told['folder'], 50))
            self.answer()
            return
        body = transfer.read_small_body(self.rfile, self.headers)
        me = plistlib.dumps({'ReceiverComputerName': told['name'],
                             'ReceiverModelName': 'iPhone18,1'}, fmt=plistlib.FMT_BINARY)
        if self.path == '/Ask':
            told['ask'] = plistlib.loads(body)
            if told.get('hold'):
                told['hold'].wait(WAIT_SECONDS)
            if told.get('decline'):
                self.answer(401)
                return
        self.answer(body=me)


class Server(ThreadingHTTPServer):
    daemon_threads = True

    def handle_error(self, *_):
        pass


class SendingTest(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(temp.cleanup)
        self.folder = temp.name
        received = os.path.join(self.folder, 'received')
        os.mkdir(received)
        self.told = {'name': '测试 iPhone', 'folder': received}
        certificate, key = identity.ensure_self_signed(os.path.join(self.folder, 'phone'))
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(certificate, key)
        self.server = Server(('127.0.0.1', 0), Phone)
        self.server.told = self.told
        self.server.socket = context.wrap_socket(self.server.socket, server_side=True)
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        self.addCleanup(self.server.server_close)
        self.addCleanup(self.server.shutdown)

        self.proxy = socket.create_server(('127.0.0.1', 0))
        self.addCleanup(self.proxy.close)
        threading.Thread(target=self._proxy, daemon=True).start()
        self.responder = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.responder.bind(('127.0.0.1', 0))
        self.addCleanup(self.responder.close)
        self.present = True
        threading.Thread(target=self._respond, daemon=True).start()

        self.process = subprocess.Popen(
            [sys.executable, sending.__file__, '--name', '我的电脑', '--keys', self.folder,
             '--mdns-port', str(self.responder.getsockname()[1]),
             '--proxy-port', str(self.proxy.getsockname()[1])],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            encoding='utf-8')
        self.addCleanup(self._stop)
        self.events = []
        self.changed = threading.Condition()
        threading.Thread(target=self._read, daemon=True).start()
        self.wait('ready')

    def _stop(self):
        self.process.stdin.close()
        self.assertEqual(self.process.wait(WAIT_SECONDS), 0)
        self.process.stdout.close()

    def _read(self):
        for line in self.process.stdout:
            with self.changed:
                self.events.append(json.loads(line))
                self.changed.notify_all()

    def _respond(self):
        service = mdns.Service('_airdrop._tcp.local', '0a1b2c3d4e5f', 'phone.local', ADDRESS,
                               self.server.server_address[1], 'flags=1019')
        while True:
            try:
                packet, source = self.responder.recvfrom(9000)
                if self.present and '_airdrop._tcp.local' in mdns.question_names(packet):
                    self.responder.sendto(service.response(), source)
            except OSError:
                return

    def _proxy(self):
        while True:
            try:
                local, _ = self.proxy.accept()
            except OSError:
                return
            threading.Thread(target=self._tunnel, args=(local,), daemon=True).start()

    def _tunnel(self, local):
        line = b''
        while not line.endswith(b'\n'):
            line += local.recv(1)
        _, address, port = line.split()
        self.assertEqual(address.decode(), ADDRESS)
        far = socket.create_connection(('127.0.0.1', int(port)))

        def pump(source, target):
            try:
                while data := source.recv(65536):
                    target.sendall(data)
            except OSError:
                pass
            for sock in (source, target):
                try:
                    sock.shutdown(socket.SHUT_RDWR)
                except OSError:
                    pass
        back = threading.Thread(target=pump, args=(far, local), daemon=True)
        back.start()
        pump(local, far)
        back.join()
        far.close()
        local.close()

    def do(self, **command):
        self.process.stdin.write(json.dumps(command) + '\n')
        self.process.stdin.flush()

    def wait(self, event, **fields):
        wanted = {'event': event, **fields}
        deadline = time.monotonic() + WAIT_SECONDS
        with self.changed:
            while True:
                for said in self.events:
                    if wanted.items() <= said.items():
                        return said
                left = deadline - time.monotonic()
                self.assertGreater(left, 0, f'no {wanted} among {self.events}')
                self.changed.wait(left)

    def found(self):
        self.do(do='look', on=True)
        peer = self.wait('peer')
        self.assertEqual((peer['name'], peer['model']), ('测试 iPhone', 'iPhone18,1'))
        return peer['id']

    def file(self, name, size):
        path = os.path.join(self.folder, name)
        data = os.urandom(size)
        with open(path, 'wb') as out:
            out.write(data)
        return path, data

    def test_two_files(self):
        self.process.stdin.write('\ufeff')
        peer = self.found()
        self.do(do='name', name='改名后的电脑')
        files = [self.file('照片 1.jpg', 3_000_000), self.file('b.txt', 10)]
        self.do(do='send', id='1', peer=peer, files=[path for path, _ in files])
        self.wait('send', id='1', state='asking')
        sent = self.wait('send', id='1', state='sent')
        self.assertEqual(sent['done'], sent['total'])
        self.assertEqual(self.told['ask']['SenderComputerName'], '改名后的电脑')
        for path, data in files:
            with open(os.path.join(self.told['folder'], os.path.basename(path)), 'rb') as got:
                self.assertEqual(got.read(), data)

    def test_declined_then_accepted(self):
        peer = self.found()
        path, _ = self.file('a.bin', 1000)
        self.told['decline'] = True
        self.do(do='send', id='1', peer=peer, files=[path])
        self.wait('send', id='1', state='declined')
        self.told['decline'] = False
        self.do(do='send', id='2', peer=peer, files=[path])
        self.wait('send', id='2', state='sent')

    def test_cancelled_while_asking(self):
        peer = self.found()
        path, _ = self.file('a.bin', 1000)
        self.told['hold'] = threading.Event()
        self.addCleanup(self.told['hold'].set)
        self.do(do='send', id='1', peer=peer, files=[path])
        self.wait('send', id='1', state='asking')
        time.sleep(0.3)
        self.do(do='cancel', id='1')
        self.wait('send', id='1', state='cancelled')

    def test_what_cannot_go(self):
        peer = self.found()
        self.do(do='send', id='1', peer=peer, files=[self.folder])
        self.wait('send', id='1', state='failed', reason='not_a_file')
        self.do(do='send', id='2', peer='nobody', files=[])
        self.wait('send', id='2', state='failed', reason='gone')
        self.do(do='dance')
        self.wait('error')

    def test_receiver_that_leaves_the_list(self):
        self.found()
        self.do(do='look', on=False)
        self.wait('peer_gone')
        self.wait('looking', on=False)

    def test_sender_repairs_mismatch_without_rotating_valid_key(self):
        with tempfile.TemporaryDirectory() as keys:
            cert, key = map(Path, sending.sending_identity(keys))
            old = cert.read_bytes()
            other = Path(sending.sending_identity(Path(keys) / 'other')[1]).read_bytes()
            key.write_bytes(other)
            paths = sending.sending_identity(keys)
            ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT).load_cert_chain(*paths)
            self.assertEqual(key.read_bytes(), other)
            self.assertNotEqual(cert.read_bytes(), old)
            self.assertEqual(next(cert.parent.glob('repair-*/' + cert.name)).read_bytes(), old)
            saved = cert.read_bytes()
            sending.sending_identity(keys)
            self.assertEqual(cert.read_bytes(), saved)

    def test_certificate_is_kept_and_renewed(self):
        with tempfile.TemporaryDirectory() as keys:
            certificate, key = sending.sending_identity(keys)
            first = Path(certificate).read_bytes()
            sending.sending_identity(keys)
            self.assertEqual(Path(certificate).read_bytes(), first)
            Path(key).unlink()
            sending.sending_identity(keys)
            self.assertNotEqual(Path(certificate).read_bytes(), first)


if __name__ == '__main__':
    unittest.main()
