import json
import tempfile
import unittest
from pathlib import Path

import avf_build_record as record


class VerifyTests(unittest.TestCase):
    def setUp(self):
        self._directory = tempfile.TemporaryDirectory()
        self.root = Path(self._directory.name)
        self.package = self.root / record.PACKAGE
        self.write(self.package / "Package.swift", "// package\n")
        self.write(self.package / "Sources/BeutlAVF/Reader.swift", "// reader\n")
        self.write(self.package / "Sources/CBeutlAVFTypes/include/BeutlAVFTypes.h", "// header\n")
        self.write(self.package / "Sources/CBeutlAVFTypes/include/module.modulemap", "// map\n")
        self.write(self.package / "Sources/CBeutlAVFTypes/BeutlAVFTypes.c", "// shim\n")
        self.write(self.package / "Sources/CBeutlAVFShim/BeutlAVFShim.m", "// shim\n")
        self.write(self.package / "Tests/BeutlAVFTests/ReaderTests.swift", "// test\n")
        for rid in record.RIDS:
            self.write(record.dylib_path(self.root, rid), "binary")
        record.write_record(self.root, "Apple Swift version 6.4")

    def tearDown(self):
        self._directory.cleanup()

    @staticmethod
    def write(path, text):
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(text.encode())

    def test_a_fresh_record_holds_and_says_what_it_recorded(self):
        written = json.loads((self.root / record.RECORD).read_text())

