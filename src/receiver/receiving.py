"""DropBridge proxy receiver. stdout carries only tray events, stderr carries logs."""
import hashlib
import io
import json
import logging
import os
from pathlib import Path
import secrets
import select
import socket
import sys
import tempfile
import threading
import time

from cryptography.hazmat.primitives.serialization import Encoding, PublicFormat
from OpenSSL import SSL

if not Path(__file__).with_name('dropbridge_identity.py').is_file():
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import dropbridge_identity
import mdns
import receiver
import transfer


def server_context(keys):
    cert, key = dropbridge_identity.ensure_pair(keys)
    ctx = SSL.Context(SSL.TLS_SERVER_METHOD)
    ctx.set_min_proto_version(SSL.TLS1_2_VERSION)
    ctx.use_certificate_file(cert)
    ctx.use_privatekey_file(key)
    ctx.check_privatekey()
    ctx.check_privatekey()
    # Request a client certificate, including self-signed ones. The handshake
    # proves possession of the key. Only a locally approved key can skip the UI.
    ctx.set_verify(SSL.VERIFY_PEER, lambda *_: True)
    ctx.set_options(SSL.OP_NO_RENEGOTIATION)
    # Without an id, OpenSSL refuses every sender that continues an earlier
    # session, because a client certificate is asked for.
    ctx.set_session_id(b'DropBridge')
    return ctx


class Client(io.RawIOBase):
    """Socket interface used by StreamRequestHandler, with timed TLS I/O."""

    def __init__(self, sock, context):
        self.socket = sock
        sock.setblocking(False)
        self.tls = SSL.Connection(context, sock)
        self.tls.set_accept_state()

    def fileno(self):
        return self.socket.fileno()

    def settimeout(self, seconds):
        self.timeout = seconds

    def _io(self, operation, *args):
        deadline = time.monotonic() + self.timeout
        while True:
            try:
                return operation(*args)
            except SSL.WantReadError:
                readers, writers = [self.socket], []
            except SSL.WantWriteError:
                readers, writers = [], [self.socket]
            except SSL.ZeroReturnError as exc:
                raise EOFError from exc
            except SSL.Error as exc:
                raise ConnectionError(str(exc)) from exc
            if not self.timeout:
                raise BlockingIOError
            ready = select.select(readers, writers, [], max(0, deadline - time.monotonic()))
            if not any(ready):
                raise TimeoutError('TLS I/O timed out')

    def do_handshake(self):
        try:
            self._io(self.tls.do_handshake)
        except EOFError as exc:
            raise ConnectionError('client closed during TLS handshake') from exc

    def fingerprint(self):
        cert = self.tls.get_peer_certificate(as_cryptography=True)
        if cert is None:
            return None
        public = cert.public_key().public_bytes(Encoding.DER, PublicFormat.SubjectPublicKeyInfo)
        return hashlib.sha256(public).hexdigest()

    def readable(self):
        return True

    def makefile(self, mode, buffering):
        if mode != 'rb':
            raise ValueError(mode)
        return io.BufferedReader(self, buffering if buffering > 0 else io.DEFAULT_BUFFER_SIZE)

    def readinto(self, buffer):
        try:
            return self._io(self.tls.recv_into, buffer)
        except EOFError:
            return 0

    def sendall(self, data):
        view = memoryview(data)
        while view:
            try:
                sent = self._io(self.tls.send, view)
            except EOFError as exc:
                raise ConnectionError('client closed during TLS write') from exc
            if not sent:
                raise ConnectionError('TLS connection closed')
            view = view[sent:]


class Handler(receiver.Handler):
    def setup(self):
        self.request = Client(self.request, self.server.context)
        super().setup()
        self.server.watcher.peer.key = self.request.fingerprint()

    def handle_ask(self, body):
        gate = self.server.watcher
        with gate.condition:
            if gate.paused:
                self.reject(503, 'receiver restarting')
                return
            gate.asking += 1
            gate.release(self.accepted)
            self.accepted = None
        try:
            super().handle_ask(body)
        finally:
            with gate.condition:
                gate.asking -= 1

    def handle_upload(self):
        # The upstream handler admits an upload only after checking the media
        # type, the slot limit and the decision on this connection. Always
        # release our own token, even if the final HTTP reply cannot be sent.
        self.upload_status = None
        try:
            super().handle_upload()
        finally:
            self.server.watcher.release(self.accepted)
            self.accepted = None
            self.server.watcher.upload_ended(self.upload_status == 408)

    def send_response(self, code, message=None):
        self.upload_status = code
        super().send_response(code, message)

    def finish(self):
        self.server.watcher.release(self.accepted)
        try:
            super().finish()
        finally:
            try:
                self.request.tls.shutdown()
            except SSL.Error:
                pass


def label(value, fallback=''):
    if not isinstance(value, str):
        return fallback
    text = ''.join(c for c in value[:160] if c.isprintable()).strip()
    return text or fallback


def preview(ask):
    files = ask.get('Files') or []
    links = 'links' in (ask.get('TransferType') or {})
    if links:
        urls = [s for s in ask.get('Items', []) if transfer.is_web_link(s)]
        if not urls or files:
            return None
        summary = f'{len(urls)} 个链接'
        names = [label(s) for s in urls[:5]]
    else:
        if not files or len(files) > transfer.MAX_ARCHIVE_MEMBERS:
            return None
        summary = f'{len(files)} 个文件'
        sizes = [f.get('FileSize') for f in files]
        if all(type(n) is int and 0 <= n < 2**63 for n in sizes):
            total = sum(sizes)
            summary += f' · {total / 1e6:.2f} MB' if total >= 1000000 else f' · {total:,} B'
        names = [label(f.get('FileName'), '未命名文件') for f in files[:5]]
    if len(urls if links else files) > 5:
        summary += ' · 仅列出前 5 项'
    return dict(sender=label(ask.get('SenderComputerName'), '未知设备'),
                model=label(ask.get('SenderModelName')), summary=summary, names=names)


class Approval(receiver.Reporter):
    UPLOAD_WINDOW = 30

    def __init__(self, keys, output, timeout=45):
        self.path = Path(keys) / 'trusted-devices.json'
        self.output = output
        self.timeout = timeout
        self.peer = threading.local()
        self.condition = threading.Condition()
        self.pending = None
        self.closed = False
        self.uploads = set()
        self.waiting = {}
        self.asking = 0
        self.paused = None

    def release(self, token):
        with self.condition:
            if self.waiting.pop(token, None) is not None:
                self._emit('waiting', count=len(self.waiting))

    def expire(self):
        with self.condition:
            now = time.monotonic()
            for token, until in list(self.waiting.items()):
                if now >= until:
                    self.release(token)

    def _emit(self, event, **info):
        print(json.dumps(dict(event=event, **info), ensure_ascii=True), file=self.output, flush=True)

    def _known(self):
        try:
            devices = json.loads(self.path.read_text(encoding='utf-8'))
            return devices if isinstance(devices, dict) else {}
        except (OSError, ValueError):
            return {}

    def _remember(self, key, sender):
        devices = self._known()
        devices[key] = sender
        temp = tempfile.NamedTemporaryFile('w', dir=self.path.parent, delete=False)
        try:
            with temp:
                json.dump(devices, temp, ensure_ascii=True)
            os.replace(temp.name, self.path)
        except OSError:
            Path(temp.name).unlink(missing_ok=True)
            raise

    def commands(self, stream):
        try:
            for line in stream:
                with self.condition:
                    # A .NET redirected input stream can start with a UTF-8 BOM.
                    parts = line.lstrip('\ufeff').strip().split()
                    if len(parts) == 2 and parts[0] == 'pause':
                        # Serialize the final idle check with admission. A new
                        # Ask may have arrived since the tray checked its clock.
                        idle = not (self.asking or self.waiting or self.uploads or self.paused)
                        if idle:
                            self.paused = parts[1]
                        self._emit('paused', id=parts[1], idle=idle)
                    elif len(parts) == 2 and parts[0] == 'resume':
                        if self.paused == parts[1]:
                            self.paused = None
                    elif parts == ['forget']:
                        try:
                            self.path.unlink(missing_ok=True)
                            self._emit('cleared')
                        except OSError:
                            self._emit('storage_error')
                    elif (len(parts) == 2 and parts[0] == self.pending and
                          parts[1] in ('accept', 'trust', 'reject') and self.answer is None):
                        self.answer = parts[1]
                        self.condition.notify_all()
        finally:
            with self.condition:
                self.closed = True
                self.condition.notify_all()

    def asked(self, ask, address, left):
        info = preview(ask)
        if not info:
            return None
        key = getattr(self.peer, 'key', None)
        with self.condition:
            if self.closed:
                return None
            if not key or key not in self._known():
                if self.pending:
                    return None  # Never stack prompts for different senders.
                self.pending = secrets.token_hex(16)
                self.answer = None
                until = time.monotonic() + self.timeout
                try:
                    self._emit('ask', id=self.pending, canTrust=bool(key), **info)
                    while not self.closed and time.monotonic() < until and not left():
                        if self.answer:
                            break
                        self.condition.wait(0.2)
                    else:
                        return None
                    if self.answer == 'reject':
                        return None
                    if key and self.answer == 'trust':
                        try:
                            self._remember(key, info['sender'])
                        except OSError:
                            self._emit('storage_error')
                finally:
                    old, self.pending = self.pending, None
                    self._emit('closed', id=old)
            if not ask.get('Files'):
                return 0  # Links finish in /Ask.
            token = object()
            self.waiting[token] = time.monotonic() + self.UPLOAD_WINDOW
            self._emit('waiting', count=len(self.waiting))
            return token

    def upload_started(self, accepted, tid, total):
        with self.condition:
            if accepted not in self.waiting or time.monotonic() >= self.waiting[accepted]:
                self.release(accepted)
                return None
            # Publish active first so the tray never sees a gap at handoff.
            self.peer.upload = accepted
            self.uploads.add(accepted)
            self._emit('uploads', active=len(self.uploads))
            self.release(accepted)
            return accepted

    def upload_ended(self, stalled):
        token = getattr(self.peer, 'upload', None)
        if token is None:
            return
        with self.condition:
            del self.peer.upload
            self.uploads.remove(token)
            self._emit('uploads', active=len(self.uploads), stalled=stalled)
            if not self.uploads:
                self.condition.notify_all()


class Announcer:
    """Keep local proxy announcements alive independently of the TLS server."""

    RETRY_SECONDS = 0.25
    ALERT_AFTER = 3

    def __init__(self, service, port, gate):
        self.service = service
        self.port = port
        self.gate = gate
        self.thread = None
        self.stopping = threading.Event()
        self.failures = 0

    def start(self):
        # Called on the server thread at startup and by serve_forever's
        # periodic service_actions hook, even if no HTTP connections arrive.
        if self.stopping.is_set() or (self.thread and self.thread.is_alive()):
            return
        if self.thread:
            self._failed('worker exited unexpectedly')
        self.thread = threading.Thread(target=self._run, name='mdns-proxy', daemon=True)
        self.thread.start()

    def stop(self):
        self.stopping.set()
        with self.gate.condition:
            self.gate.condition.notify_all()
        if self.thread:
            self.thread.join()

    def _failed(self, error):
        self.failures += 1
        if self.failures in (1, self.ALERT_AFTER) or self.failures % 8 == 0:
            logging.warning('mDNS proxy failure #%d, retrying: %s', self.failures, error)
        if self.failures == self.ALERT_AFTER:
            with self.gate.condition:
                self.gate._emit('mdns', degraded=True)

    def _run(self):
        while not self.stopping.is_set():
            if self.failures:
                delay = min(8.0, self.RETRY_SECONDS * 2 ** min(self.failures - 1, 5))
                if self.stopping.wait(delay):
                    return
            try:
                with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
                    sock.settimeout(0.2)
                    sock.bind(('127.0.0.1', 0))
                    sock.connect(('127.0.0.1', self.port))
                    self._announce(sock)
                    if not self.stopping.is_set():
                        raise RuntimeError('announcement loop returned early')
                    sock.send(self.service.response(alive=False))
            except Exception as error:
                if not self.stopping.is_set():
                    self._failed(error)

    def _announce(self, sock):
        response = self.service.response()
        burst = 3
        due = 0
        while not self.stopping.is_set():
            renewal = False
            with self.gate.condition:
                if self.gate.uploads:
                    self.gate.condition.wait(0.2)
                    due = 0
                    continue
                if time.monotonic() >= due:
                    renewal = burst == 0
                    sock.send(response)
                    burst = max(0, burst - 1)
                    due = time.monotonic() + (0.1 if burst else 0.5)
            if burst:
                self.stopping.wait(0.1)
                continue
            try:
                packet = sock.recv(9000)
            except TimeoutError:
                packet = None
            if packet and mdns.question_names(packet) & self.service.names():
                with self.gate.condition:
                    if not self.gate.uploads:
                        sock.send(response)
                        sock.send(response)
            # A connected UDP send may succeed before recv reports WSAECONNRESET.
            # Wait through the first renewal and read before clearing the alert.
            if renewal and self.failures:
                logging.info('mDNS proxy announcements resumed')
                if self.failures >= self.ALERT_AFTER:
                    with self.gate.condition:
                        self.gate._emit('mdns', degraded=False)
                self.failures = 0


def listen(settings, gate, announcer=None):
    context = server_context(settings.keys)
    server = receiver.bind_receiver(settings.port, settings, gate, proxy=True)
    server.context = context
    server.RequestHandlerClass = Handler
    def maintain():
        gate.expire()
        if announcer:
            announcer.start()
    server.service_actions = maintain
    return server


def main():
    sys.stdin.reconfigure(encoding='utf-8')
    settings = receiver.parse_args(sys.argv[1:])
    logging.basicConfig(level=logging.INFO, stream=sys.stderr,
                        format='%(asctime)s %(levelname)s %(message)s')
    address = Path(settings.mdns_address_file).read_text(encoding='ascii').strip()
    service = receiver.stable_service_id(address, settings.keys)
    gate = Approval(settings.keys, sys.stdout)
    announcer = Announcer(
        mdns.Service(receiver.SERVICE_TYPE, service, f'{service}.local', address,
                     settings.port, f'flags={settings.flags}'), settings.mdns_proxy_port, gate)
    with listen(settings, gate, announcer) as server:
        threading.Thread(target=gate.commands, args=(sys.stdin,), daemon=True).start()
        announcer.start()
        logging.info('receiving as %s (approval enabled)', settings.name)
        try:
            server.serve_forever()
        finally:
            announcer.stop()
            server.reset_sessions()


if __name__ == '__main__':
    main()
