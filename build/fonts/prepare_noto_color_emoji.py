"""Repackage the pinned Noto bitmap font as sbix for Skia on all supported OSes.

Requires fontTools 4.60.1. No PNG data, glyph IDs, advances or GSUB rules change.
"""

import argparse
from array import array
import hashlib
from pathlib import Path

from fontTools.ttLib import TTFont, newTable
from fontTools.ttLib.tables._g_l_y_f import Glyph, GlyphCoordinates
from fontTools.ttLib.tables.sbixGlyph import Glyph as BitmapGlyph
from fontTools.ttLib.tables.sbixStrike import Strike
from fontTools.ttLib.tables.ttProgram import Program


SOURCE_SHA256 = "15671215ab769fdc7162a045d56fd7d7e477c51b04e6b3c761d914d8fdd6cc44"


def prepare(source: Path, destination: Path) -> None:
    if hashlib.sha256(source.read_bytes()).hexdigest() != SOURCE_SHA256:
        raise ValueError("Expected Noto Emoji e20cbc2bbec1926686be9f9bee7d1d2cfa1fea0e")

    font = TTFont(source, recalcTimestamp=False)
    glyph_order = font.getGlyphOrder()
    sbix = newTable("sbix")
    sbix.version = 1
    sbix.flags = 1
    sbix.strikes = {}
    outlines = {name: Glyph() for name in glyph_order}
