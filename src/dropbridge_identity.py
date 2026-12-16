"""Local TLS identities for the tray's two independent roles."""
import datetime
import logging
import os
from pathlib import Path
import tempfile

from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import rsa
from cryptography.x509.oid import NameOID

import identity


def _read(path):
    try:
        return path.read_bytes()
    except FileNotFoundError:
        return None


def _publish(path, data):
    # Use unique temporary names on the same volume. If the process exits
    # between the two replacements the next launch reuses the published key.
    out = tempfile.NamedTemporaryFile(dir=path.parent, delete=False)
    temporary = Path(out.name)
    try:
        with out:
            out.write(data)
            out.flush()
            os.fsync(out.fileno())
        os.replace(temporary, path)
    finally:
        temporary.unlink(missing_ok=True)


def ensure_pair(keys, *, sending=False):
    folder = Path(keys) / 'sending' if sending else Path(keys)
    folder.mkdir(parents=True, exist_ok=True)
    cert, key = folder / identity.CERTIFICATE, folder / identity.KEY
    raw_cert, raw_key = _read(cert), _read(key)
    now = datetime.datetime.now(datetime.timezone.utc)
    private = None
    if raw_key is not None:
        try:
            private = serialization.load_pem_private_key(raw_key, password=None)
        except ValueError:
            pass  # Truncated/invalid PEM. Permission errors must propagate.
        except TypeError as exc:
            raise identity.IdentityError('cannot use an encrypted private key') from exc
    renew = False
    if private is not None and raw_cert is not None:
        try:
            previous = x509.load_pem_x509_certificate(raw_cert)
            if previous.public_key() == private.public_key():
                if previous.not_valid_after_utc > now + datetime.timedelta(days=30):
                    return str(cert), str(key)
                renew = True
        except ValueError:
            pass

    new_key = private is None
    if new_key:
        private = rsa.generate_private_key(public_exponent=65537, key_size=2048)
    public = private.public_key()
    role = 'sender' if sending else 'receiver'
    name = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, 'AirDrop ' + role)])
    builder = (x509.CertificateBuilder()
               .subject_name(name).issuer_name(name).public_key(public)
               .serial_number(x509.random_serial_number())
               .not_valid_before(now - datetime.timedelta(days=1))
               .not_valid_after(now + datetime.timedelta(days=365)))
    if sending:
        builder = (builder.add_extension(x509.SubjectKeyIdentifier.from_public_key(public), False)
                   .add_extension(x509.AuthorityKeyIdentifier.from_issuer_public_key(public), False))
    else:
        builder = builder.add_extension(x509.BasicConstraints(ca=True, path_length=None), True)
    made = builder.sign(private, hashes.SHA256())

    # Back up only files that will actually be replaced. A usable private
    # key stays in place even on certificate renewal or a mismatched pair.
    if not renew and (raw_cert is not None or (new_key and raw_key is not None)):
        backup = Path(tempfile.mkdtemp(prefix='repair-', dir=folder))
        if raw_cert is not None:
            _publish(backup / cert.name, raw_cert)
        if new_key and raw_key is not None:
            _publish(backup / key.name, raw_key)
        logging.warning('repairing %s identity, previous files in %s', role, backup.name)
    if new_key:
        _publish(key, private.private_bytes(serialization.Encoding.PEM,
                                           serialization.PrivateFormat.PKCS8,
                                           serialization.NoEncryption()))
    _publish(cert, made.public_bytes(serialization.Encoding.PEM))
    return str(cert), str(key)
