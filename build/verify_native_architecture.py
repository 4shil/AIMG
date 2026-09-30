#!/usr/bin/env python3
"""Fail when a RID-specific publish carries a native binary the target cannot load.

A library chosen for the build host instead of the target, as a RID-neutral project reference
does, keeps working on the host. Checking the published files is what catches it before a
cross-architecture release (e.g. linux-arm64 built on x64) ships it.
"""

import argparse
import struct
from pathlib import Path


ELF_MACHINES = {62: "x64", 183: "arm64"}
PE_MACHINES = {0x8664: "x64", 0xAA64: "arm64", 0x014C: "x86"}
MACHO_CPUS = {0x01000007: "x64", 0x0100000C: "arm64"}
FORMATS = {"linux": "ELF", "win": "PE", "osx": "Mach-O"}


def read(data, layout, offset):
    if offset < 0 or offset + struct.calcsize(layout) > len(data):
        raise ValueError("truncated header")
    return struct.unpack_from(layout, data, offset)


def identify(data):
    """Returns (format, architectures) of a native binary, or None for any other file."""
    if data[:4] == b"\x7fELF":
        order = "<" if data[5] == 1 else ">"
        machine = read(data, order + "H", 18)[0]
        return "ELF", {ELF_MACHINES.get(machine, f"e_machine {machine}")}
    if data[:2] == b"MZ":
        header = read(data, "<I", 0x3C)[0]
        if data[header:header + 4] != b"PE\0\0":
            return None
        machine = read(data, "<H", header + 4)[0]
        optional = header + 24
        wide = read(data, "<H", optional)[0] == 0x20B
        count = read(data, "<I", optional + (108 if wide else 92))[0]
