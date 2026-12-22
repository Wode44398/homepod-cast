"""Client-side SRP-6a for HAP transient pair-setup.

Group: RFC 5054 3072-bit, g = 5, SHA-512, I = "Pair-Setup", P = "3939".

REAL-DEVICE RESULT (HomePod 2, AirTunes/960.13.1, 2026-09-06):

  Apple's server hashes A **exactly as it arrived on the wire** - it does not
  re-serialise it.  Proven with a forced 383-byte A (see docs/research/
  probe-realdevice.md 4.3): wire 383 + hash 383 -> OK, wire 384 + hash 384 ->
  OK, and both mixed combinations -> TLV Error 0x02 (Authentication).
  So the only rule is *self-consistency*, which is why ``a_hash`` defaults to
  "wire".  S is hashed minimal-length (K = SHA512(minb(S))), confirmed by two
  soak rounds that happened to produce a leading-zero S and still succeeded.
  Salt is used verbatim as the 16 received bytes (one soak round hit a
  leading-zero salt and succeeded).

Knobs, kept so the failing combinations stay reproducible:

  * ``wire_pad``  - A on the wire: "min" (pyatv, 383/384B) or "pad" (always 384)
  * ``a_hash`` / ``b_hash`` - "wire" (verbatim bytes, CORRECT), "min" or "pad"
  * ``hash_pad``  - serialisation of S inside K = H(S): "min" (CORRECT) or "pad"

k = H(N || PAD(g)) and u = H(PAD(A) || PAD(B)) are padded to 384 in every
variant; srptools and pair_ap agree on that and it is not configurable.
"""

from __future__ import annotations

import hashlib
import os

N_HEX = (
    "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA6"
    "3B139B22514A08798E3404DDEF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C2"
    "45E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE"
    "9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163F"
    "A8FD24CF5F83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4A"
    "BC9804F1746C08CA18217C32905E462E36CE3BE39E772C180E86039B2783A2EC07A2"
    "8FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA051015"
    "728E5A8AAAC42DAD33170D04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71"
    "575D060C7DB3970F85A6E1E4C7ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261A"
    "D2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200CBBE117577A615D"
    "6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFF"
    "FFFFFFFFFFFFFF"
)

N = int(N_HEX, 16)
G = 5
USERNAME = "Pair-Setup"
PIN = "3939"


def sha512(*chunks: bytes) -> bytes:
    h = hashlib.sha512()
    for c in chunks:
        h.update(c)
    return h.digest()


def minb(value: int) -> bytes:
    """Minimal-length big-endian bytes (srptools int_to_bytes; 0 -> b'\\x00')."""
    length = (value.bit_length() + 7) // 8 or 1
    return value.to_bytes(length, "big")


N_BYTES = len(minb(N))  # 384


def pad(value: int, length: int = N_BYTES) -> bytes:
    return value.to_bytes(length, "big")


class Srp6a:
    def __init__(
        self,
        password: str = PIN,
        a_bytes: bytes | None = None,
        hash_pad: str = "min",
        wire_pad: str = "min",
        a_hash: str = "wire",
        b_hash: str = "wire",
    ):
        assert hash_pad in ("min", "pad")
        assert wire_pad in ("min", "pad")
        assert a_hash in ("wire", "min", "pad")
        assert b_hash in ("wire", "min", "pad")
        self.password = password
        self.hash_pad = hash_pad      # controls S only, once a_hash/b_hash are "wire"
        self.wire_pad = wire_pad
        self.a_hash = a_hash
        self.b_hash = b_hash
        self.a = int.from_bytes(a_bytes or os.urandom(32), "big")
        self.A = pow(G, self.a, N)
        self.k = int.from_bytes(sha512(minb(N), pad(G)), "big")
        self.K: bytes | None = None
        self.M1: bytes | None = None
        self.expected_M2: bytes | None = None
        self.S: int | None = None
        self.short_A = len(minb(self.A)) < N_BYTES
        self.short_B = False
        self.short_S = False

    # -- serialisation helpers -------------------------------------------

    def _h(self, value: int) -> bytes:
        """Serialisation used inside the K hash (S)."""
        return pad(value) if self.hash_pad == "pad" else minb(value)

    def client_public_wire(self) -> bytes:
        return pad(self.A) if self.wire_pad == "pad" else minb(self.A)

    def _a_for_hash(self) -> bytes:
        if self.a_hash == "wire":
            return self.client_public_wire()
        return pad(self.A) if self.a_hash == "pad" else minb(self.A)

    def _b_for_hash(self, server_public: bytes) -> bytes:
        if self.b_hash == "wire":
            return server_public
        B = int.from_bytes(server_public, "big")
        return pad(B) if self.b_hash == "pad" else minb(B)

    # -- protocol ---------------------------------------------------------

    def process_challenge(self, salt: bytes, server_public: bytes) -> bytes:
        B = int.from_bytes(server_public, "big")
        if B % N == 0:
            raise ValueError("SRP-6a safety check failed: B % N == 0")
        self.B = B
        self.short_B = len(minb(B)) < N_BYTES

        u = int.from_bytes(sha512(pad(self.A), pad(B)), "big")
        inner = sha512(f"{USERNAME}:{self.password}".encode())
        x = int.from_bytes(sha512(salt + inner), "big")
        v = pow(G, x, N)
        S = pow((B - self.k * v) % N, self.a + u * x, N)
        self.S = S
        self.short_S = len(minb(S)) < N_BYTES
        self.K = sha512(self._h(S))

        hn = int.from_bytes(sha512(minb(N)), "big")
        hg = int.from_bytes(sha512(minb(G)), "big")
        hn_xor_hg = minb(hn ^ hg)

        a_bytes = self._a_for_hash()
        b_bytes = self._b_for_hash(server_public)
        self.M1 = sha512(
            hn_xor_hg
            + sha512(USERNAME.encode())
            + salt
            + a_bytes
            + b_bytes
            + self.K
        )
        self.expected_M2 = sha512(a_bytes + self.M1 + self.K)
        return self.M1

    def verify_server_proof(self, proof: bytes) -> bool:
        return self.expected_M2 is not None and proof == self.expected_M2

    # -- HKDF input keying material --------------------------------------

    def ikm(self, mode: str) -> bytes:
        """mode: 'raw' (64B K, pyatv master) or 'hex' (128B lowercase ASCII)."""
        assert self.K is not None, "process_challenge not called"
        if mode == "raw":
            return self.K
        if mode == "hex":
            return self.K.hex().encode("ascii")
        raise ValueError(f"unknown ikm mode {mode}")


def selftest() -> None:
    """Deterministic vector from docs/research/pyatv-authoritative-corrections.md."""
    a = bytes.fromhex("11" * 32)
    salt = bytes.fromhex("22" * 16)
    # server side with fixed b so we can prove S_client == S_server
    b = int.from_bytes(bytes.fromhex("33" * 32), "big")
    x = int.from_bytes(sha512(salt + sha512(f"{USERNAME}:{PIN}".encode())), "big")
    v = pow(G, x, N)
    k = int.from_bytes(sha512(minb(N), pad(G)), "big")
    B = (k * v + pow(G, b, N)) % N

    c = Srp6a(PIN, a_bytes=a, hash_pad="min", wire_pad="min")
    c.process_challenge(salt, pad(B))
    u = int.from_bytes(sha512(pad(c.A), pad(B)), "big")
    S_server = pow(c.A * pow(v, u, N), b, N)
    assert S_server == c.S, "S mismatch between client and server derivation"
    print("SRP selftest: N bits", N.bit_length(), "N_BYTES", N_BYTES)
    print("  K  =", c.K.hex()[:32], "...")
    print("  M1 =", c.M1.hex()[:32], "...")
    print("  ikm(raw) len", len(c.ikm("raw")), " ikm(hex) len", len(c.ikm("hex")))


if __name__ == "__main__":
    selftest()
