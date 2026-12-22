"""HKDF-SHA512, ChaCha20-Poly1305 and the HAP encrypted framing layer."""

from __future__ import annotations

import hashlib
import hmac
import threading

from cryptography.hazmat.primitives.ciphers.aead import ChaCha20Poly1305

HASH_LEN = 64
MAX_FRAME_PLAINTEXT = 1024
TAG_BYTES = 16


# --------------------------------------------------------------------- HKDF


def hkdf_extract(salt: bytes, ikm: bytes) -> bytes:
    if not salt:
        salt = b"\x00" * HASH_LEN
    return hmac.new(salt, ikm, hashlib.sha512).digest()


def hkdf_expand(prk: bytes, info: bytes, length: int) -> bytes:
    okm = b""
    t = b""
    counter = 1
    while len(okm) < length:
        t = hmac.new(prk, t + info + bytes([counter]), hashlib.sha512).digest()
        okm += t
        counter += 1
    return okm[:length]


def hkdf(ikm: bytes, salt: bytes, info: bytes, length: int = 32) -> bytes:
    return hkdf_expand(hkdf_extract(salt, ikm), info, length)


CONTROL_SALT = b"Control-Salt"
CONTROL_WRITE_INFO = b"Control-Write-Encryption-Key"
CONTROL_READ_INFO = b"Control-Read-Encryption-Key"
EVENTS_SALT = b"Events-Salt"
EVENTS_WRITE_INFO = b"Events-Write-Encryption-Key"
EVENTS_READ_INFO = b"Events-Read-Encryption-Key"


def derive_keys(ikm: bytes) -> dict[str, bytes]:
    """All four HAP keys plus the pyatv shk candidate, from one IKM."""
    return {
        "control_write": hkdf(ikm, CONTROL_SALT, CONTROL_WRITE_INFO),
        "control_read": hkdf(ikm, CONTROL_SALT, CONTROL_READ_INFO),
        "events_write": hkdf(ikm, EVENTS_SALT, EVENTS_WRITE_INFO),
        "events_read": hkdf(ikm, EVENTS_SALT, EVENTS_READ_INFO),
    }


# ------------------------------------------------------------------ ChaCha


def nonce_for(counter: int) -> bytes:
    """12-byte HAP nonce: 4 zero bytes || counter u64 little-endian."""
    return b"\x00\x00\x00\x00" + counter.to_bytes(8, "little")


class Crypto:
    """ChaCha20-Poly1305 returning ciphertext||tag, matching BouncyCastle."""

    def __init__(self, key: bytes):
        if len(key) != 32:
            raise ValueError(f"ChaCha20-Poly1305 key must be 32 bytes, got {len(key)}")
        self._aead = ChaCha20Poly1305(key)
        self._lock = threading.Lock()

    def encrypt(self, plaintext: bytes, counter: int, aad: bytes) -> bytes:
        with self._lock:
            return self._aead.encrypt(nonce_for(counter), plaintext, aad)

    def decrypt(self, ct_and_tag: bytes, counter: int, aad: bytes) -> bytes:
        with self._lock:
            return self._aead.decrypt(nonce_for(counter), ct_and_tag, aad)


# ------------------------------------------------------- HAP framed session


class HapSession:
    """Framing: plaintext-len u16 LE || ciphertext || 16B tag; AAD = the 2 len bytes.

    Independent u64 frame counters per direction, both starting at 0.
    """

    def __init__(self, sock, write_key: bytes, read_key: bytes, log=None, label=""):
        self.sock = sock
        self.enc = Crypto(write_key)
        self.dec = Crypto(read_key)
        self.write_counter = 0
        self.read_counter = 0
        self._buf = bytearray()
        self._raw = bytearray()
        self._wlock = threading.Lock()
        self.log = log
        self.label = label

    # -- write

    def write(self, message: bytes) -> None:
        with self._wlock:
            out = bytearray()
            if not message:
                out += self._frame(b"")
            else:
                off = 0
                while off < len(message):
                    chunk = message[off : off + MAX_FRAME_PLAINTEXT]
                    out += self._frame(chunk)
                    off += len(chunk)
            self.sock.sendall(bytes(out))
        if self.log:
            self.log.wire("-->", f"{self.label} plaintext", message)
            self.log.wire("-->", f"{self.label} ciphertext", bytes(out), limit=256)

    def _frame(self, plaintext: bytes) -> bytes:
        aad = len(plaintext).to_bytes(2, "little")
        ct = self.enc.encrypt(plaintext, self.write_counter, aad)
        self.write_counter += 1
        return aad + ct

    # -- read

    def read_exactly(self, n: int) -> bytes:
        while len(self._buf) < n:
            self._read_frame()
        out = bytes(self._buf[:n])
        del self._buf[:n]
        return out

    def _recv(self, n: int) -> bytes:
        data = b""
        while len(data) < n:
            chunk = self.sock.recv(n - len(data))
            if not chunk:
                raise EOFError(f"{self.label}: peer closed after {len(data)}/{n} bytes")
            data += chunk
        return data

    def _read_frame(self) -> bytes:
        aad = self._recv(2)
        length = int.from_bytes(aad, "little")
        if length > MAX_FRAME_PLAINTEXT:
            raise ValueError(f"{self.label}: absurd frame length {length} (aad={aad.hex()})")
        body = self._recv(length + TAG_BYTES)
        pt = self.dec.decrypt(body, self.read_counter, aad)
        self.read_counter += 1
        self._buf += pt
        if self.log:
            self.log.wire("<--", f"{self.label} plaintext", pt)
        return pt

    def read_line(self) -> str:
        """One CRLF-terminated ASCII line, terminator stripped."""
        out = bytearray()
        while True:
            b = self.read_exactly(1)
            out += b
            if len(out) >= 2 and out[-2:] == b"\r\n":
                return out[:-2].decode("ascii", "replace")


class PlainSession:
    """Same interface as HapSession, but unencrypted; used before pairing."""

    def __init__(self, sock, log=None, label="plain"):
        self.sock = sock
        self._buf = bytearray()
        self.log = log
        self.label = label

    def write(self, message: bytes) -> None:
        self.sock.sendall(message)
        if self.log:
            self.log.wire("-->", f"{self.label}", message)

    def read_exactly(self, n: int) -> bytes:
        while len(self._buf) < n:
            chunk = self.sock.recv(65536)
            if not chunk:
                raise EOFError(f"{self.label}: peer closed with {len(self._buf)}/{n} buffered")
            self._buf += chunk
            if self.log:
                self.log.wire("<--", f"{self.label}", chunk)
        out = bytes(self._buf[:n])
        del self._buf[:n]
        return out

    def read_line(self) -> str:
        out = bytearray()
        while True:
            out += self.read_exactly(1)
            if len(out) >= 2 and out[-2:] == b"\r\n":
                return out[:-2].decode("ascii", "replace")


def selftest():
    # RFC 7539 2.8.2 vector
    key = bytes.fromhex(
        "808182838485868788898a8b8c8d8e8f909192939495969798999a9b9c9d9e9f"
    )
    nonce = bytes.fromhex("070000004041424344454647")
    aad = bytes.fromhex("50515253c0c1c2c3c4c5c6c7")
    pt = (
        b"Ladies and Gentlemen of the class of '99: If I could offer you "
        b"only one tip for the future, sunscreen would be it."
    )
    ct = ChaCha20Poly1305(key).encrypt(nonce, pt, aad)
    assert ct[:16].hex() == "d31a8d34648e60db7b86afbc53ef7ec2", ct[:16].hex()
    assert ct[-16:].hex() == "1ae10b594f09e26a7e902ecbd0600691", ct[-16:].hex()
    print("ChaCha20-Poly1305 RFC 7539 2.8.2: OK")

    # cross-check HKDF-SHA512 against cryptography's implementation
    from cryptography.hazmat.primitives import hashes
    from cryptography.hazmat.primitives.kdf.hkdf import HKDF

    mine = hkdf(b"\x0b" * 22, b"\x00" * 13, b"\xf0\xf1\xf2", 42)
    theirs = HKDF(
        algorithm=hashes.SHA512(), length=42, salt=b"\x00" * 13, info=b"\xf0\xf1\xf2"
    ).derive(b"\x0b" * 22)
    assert mine == theirs, (mine.hex(), theirs.hex())
    print("HKDF-SHA512 vs cryptography: OK ->", mine.hex()[:32], "...")
    print("nonce(1) =", nonce_for(1).hex())


if __name__ == "__main__":
    selftest()
