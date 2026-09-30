import contextlib
import io
from pathlib import Path
import struct
import tempfile
import unittest

import verify_native_architecture as check


def elf(machine):
    return b"\x7fELF\x02\x01\x01".ljust(18, b"\0") + struct.pack("<H", machine) + bytes(44)


def pe(machine, managed=False):
    data = bytearray(0x200)
    data[:2] = b"MZ"
    struct.pack_into("<I", data, 0x3C, 0x80)
    data[0x80:0x84] = b"PE\0\0"
    struct.pack_into("<H", data, 0x84, machine)
    optional = 0x80 + 24
    struct.pack_into("<HI", data, optional, 0x20B, 0)
    struct.pack_into("<I", data, optional + 108, 16)
    if managed:
        struct.pack_into("<I", data, optional + 112 + 14 * 8, 0x2008)
    return bytes(data)


def macho(*cpus):
    if len(cpus) == 1:
        return struct.pack("<II", 0xFEEDFACF, cpus[0]) + bytes(24)
    return struct.pack(">II", 0xCAFEBABE, len(cpus)) + b"".join(struct.pack(">IIIII", cpu, 0, 0, 0, 0) for cpu in cpus)


