#!/usr/bin/env python3
"""Record how libBeutlAVF.dylib was built, and check the committed copies against that record.

The dylibs are committed because only macOS can build them, and CI tests those copies without
rebuilding them. A change to the Swift sources committed without new dylibs would otherwise pass
unless a test happened to cover it. A build that runs the Swift package writes the record itself.
"""

import argparse
import hashlib
import json
import subprocess
from pathlib import Path


ROOT = Path(__file__).resolve().parent.parent
PROJECT = Path("src/Beutl.Extensions.AVFoundation")
PACKAGE = PROJECT / "native/BeutlAVF"
RUNTIMES = PROJECT / "runtimes"
RECORD = RUNTIMES / "build.json"
RIDS = ("osx-arm64", "osx-x64")
DYLIB = "libBeutlAVF.dylib"
# What BuildSwiftDylib in BeutlAVF.targets rebuilds from, besides Package.swift.
SOURCE_SUFFIXES = {".swift", ".h", ".c", ".m", ".modulemap"}
REBUILD = f"Rebuild it on macOS with `dotnet build {PROJECT}`, then commit the dylibs together with {RECORD.name}."


def sources_hash(root):
    package = root / PACKAGE
    sources = (path for path in (package / "Sources").rglob("*") if path.suffix in SOURCE_SUFFIXES and path.is_file())
    files = sorted([package / "Package.swift", *sources], key=lambda path: path.relative_to(package).as_posix())
