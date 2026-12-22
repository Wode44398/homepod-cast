"""HAP TLV8 codec (spec 2.2) plus the HAP error-code table."""

from __future__ import annotations

METHOD = 0x00
IDENTIFIER = 0x01
SALT = 0x02
PUBLIC_KEY = 0x03
PROOF = 0x04
ENCRYPTED_DATA = 0x05
SEQ_NO = 0x06
ERROR = 0x07
BACK_OFF = 0x08
CERTIFICATE = 0x09
SIGNATURE = 0x0A
PERMISSIONS = 0x0B
FRAGMENT_DATA = 0x0C
FRAGMENT_LAST = 0x0D
NAME = 0x11
FLAGS = 0x13

TYPE_NAMES = {
    0x00: "Method",
    0x01: "Identifier",
    0x02: "Salt",
    0x03: "PublicKey",
    0x04: "Proof",
    0x05: "EncryptedData",
    0x06: "SeqNo",
    0x07: "Error",
    0x08: "BackOff",
    0x09: "Certificate",
    0x0A: "Signature",
    0x0B: "Permissions",
    0x0C: "FragmentData",
    0x0D: "FragmentLast",
    0x11: "Name",
    0x13: "Flags",
}

ERROR_NAMES = {
    0x01: "Unknown",
    0x02: "Authentication (setup code / signature verification failed)",
    0x03: "Backoff (too many attempts, wait)",
    0x04: "MaxPeers",
    0x05: "MaxTries",
    0x06: "Unavailable",
    0x07: "Busy",
}

MAX_ENTRY = 255


def encode(entries) -> bytes:
    """entries: iterable of (type, bytes) pairs, order preserved."""
    out = bytearray()
    for typ, value in entries:
        if not (0 <= typ <= 255):
            raise ValueError(f"TLV8 type out of range: {typ}")
        if len(value) == 0:
            out += bytes([typ, 0])
            continue
        off = 0
        while off < len(value):
            chunk = min(MAX_ENTRY, len(value) - off)
            out += bytes([typ, chunk]) + value[off : off + chunk]
            off += chunk
    return bytes(out)


def decode(data: bytes) -> dict[int, bytes]:
    """Consecutive same-type entries are concatenated (HAP fragment rule)."""
    result: dict[int, bytes] = {}
    off = 0
    last = -1
    while off < len(data):
        if off + 2 > len(data):
            raise ValueError(f"truncated TLV8 header at {off}")
        typ = data[off]
        length = data[off + 1]
        if off + 2 + length > len(data):
            raise ValueError(f"truncated TLV8 value at {off}")
        value = data[off + 2 : off + 2 + length]
        if typ == last and typ in result:
            result[typ] += value
        else:
            result[typ] = value
        last = typ
        off += 2 + length
    return result


def describe(tlv: dict[int, bytes]) -> str:
    parts = []
    for typ, value in tlv.items():
        name = TYPE_NAMES.get(typ, f"0x{typ:02x}")
        if typ == ERROR and len(value) == 1:
            parts.append(f"{name}=0x{value[0]:02x} ({ERROR_NAMES.get(value[0], '?')})")
        elif len(value) <= 8:
            parts.append(f"{name}={value.hex()}")
        else:
            parts.append(f"{name}=<{len(value)}B {value[:8].hex()}...>")
    return ", ".join(parts)


def error_of(tlv: dict[int, bytes]):
    """Returns (code, human_name) if the TLV carries an Error entry."""
    raw = tlv.get(ERROR)
    if not raw:
        return None
    code = raw[0]
    return code, ERROR_NAMES.get(code, "unknown error code")
