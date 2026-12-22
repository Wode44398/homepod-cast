"""Minimal binary-plist writer that forces every integer to the 8-byte form.

Used to prove that the HomePod's plist parser does not care about the integer
object width chosen by the encoder (plistlib picks the minimal width, and a
C# encoder such as plist-cil may not).
"""

from __future__ import annotations

import struct


def _obj_list(value, out):
    idx = len(out)
    out.append(value)
    if isinstance(value, dict):
        for k in value:
            _obj_list(k, out)
        for v in value.values():
            _obj_list(v, out)
    elif isinstance(value, list):
        for v in value:
            _obj_list(v, out)
    return idx


def dumps_wide_ints(root) -> bytes:
    objects: list = []
    order: list = []

    def collect(value):
        objects.append(value)
        ref = len(objects) - 1
        order.append((ref, value))
        return ref

    # flatten breadth-first so refs are stable
    refs: dict[int, int] = {}
    flat: list = []

    def walk(value):
        ref = len(flat)
        flat.append(value)
        refs[id(value)] = ref
        if isinstance(value, dict):
            kids = list(value.keys()) + list(value.values())
        elif isinstance(value, list):
            kids = list(value)
        else:
            kids = []
        for k in kids:
            walk(k)
        return ref

    walk(root)
    ref_size = 1 if len(flat) < 256 else 2

    def ref_of(value) -> int:
        return refs[id(value)]

    def pack_ref(r):
        return r.to_bytes(ref_size, "big")

    def marker(base, count):
        if count < 15:
            return bytes([base | count])
        return bytes([base | 0x0F]) + encode_int(count)

    def encode_int(n):
        return struct.pack(">BQ", 0x13, n)  # always the 8-byte form

    body = bytearray(b"bplist00")
    offsets = [0] * len(flat)
    for i, value in enumerate(flat):
        offsets[i] = len(body)
        if value is True:
            body += b"\x09"
        elif value is False:
            body += b"\x08"
        elif isinstance(value, bool):
            raise AssertionError
        elif isinstance(value, int):
            body += encode_int(value)
        elif isinstance(value, bytes):
            body += marker(0x40, len(value)) + value
        elif isinstance(value, str):
            enc = value.encode("ascii")
            body += marker(0x50, len(enc)) + enc
        elif isinstance(value, list):
            body += marker(0xA0, len(value))
            body += b"".join(pack_ref(ref_of(v)) for v in value)
        elif isinstance(value, dict):
            body += marker(0xD0, len(value))
            body += b"".join(pack_ref(ref_of(k)) for k in value)
            body += b"".join(pack_ref(ref_of(v)) for v in value.values())
        else:
            raise TypeError(f"unsupported {type(value)}")

    table_start = len(body)
    off_size = 1 if table_start < 256 else (2 if table_start < 65536 else 4)
    for off in offsets:
        body += off.to_bytes(off_size, "big")
    body += b"\x00" * 6 + bytes([off_size, ref_size])
    body += len(flat).to_bytes(8, "big")
    body += (0).to_bytes(8, "big")
    body += table_start.to_bytes(8, "big")
    return bytes(body)


if __name__ == "__main__":
    import plistlib

    sample = {"streams": [{"ct": 1, "sr": 44100, "type": 96, "isMedia": True,
                           "shk": b"\x01" * 32, "audioMode": "default"}]}
    raw = dumps_wide_ints(sample)
    back = plistlib.loads(raw)
    assert back == sample, back
    print(f"wide-int bplist {len(raw)}B round-trips through plistlib: OK")
    print(f"minimal-width equivalent is "
          f"{len(plistlib.dumps(sample, fmt=plistlib.FMT_BINARY))}B")
