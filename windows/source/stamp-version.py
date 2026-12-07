"""Stamp the recovered Windows host while retaining its assembly identity."""
import re
import struct
import sys
from pathlib import Path

payload, output = map(Path, sys.argv[1:])
output.mkdir(parents=True, exist_ok=True)
old_version, new_version = b"1.7.5", b"0.0.1"
old_fixed = struct.pack("<IIIIII", 0xFEEF04BD, 0x10000, 0x10007, 0x50000, 0x10007, 0x50000)
new_fixed = struct.pack("<IIIIII", 0xFEEF04BD, 0x10000, 0x00000, 0x10000, 0x00000, 0x10000)
old_text = (old_version.decode() + ".0\0").encode("utf-16le")
new_text = (new_version.decode() + ".0\0").encode("utf-16le")

for name in ("Yingyu.exe", "Yingyu.dll", "Yingyu.Core.dll"):
    original = (payload / name).read_bytes()
    if original.count(old_fixed) != 1 or original.count(old_text) != 2:
        raise ValueError(f"Unexpected version resources in {name}")
    stamped = original.replace(old_fixed, new_fixed).replace(old_text, new_text)
    if name.endswith(".dll"):
        stamped, count = re.subn(
            rb"\x01\x00(?:\x071\.7\.5\.0|\x051\.7\.5)\x00\x00",
            lambda match: match[0].replace(old_version, new_version),
            stamped,
        )
        if count != 2:
            raise ValueError(f"Unexpected version attributes in {name}")
    if len(stamped) != len(original):
        raise ValueError(f"Preserve the recovered host's binary layout: {name}")
    (output / name).write_bytes(stamped)
