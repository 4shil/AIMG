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

    for locator, bitmaps in zip(font["CBLC"].strikes, font["CBDT"].strikeData, strict=True):
        ppem = locator.bitmapSizeTable.ppemY
        if locator.bitmapSizeTable.ppemX != ppem:
            raise ValueError("An sbix strike must have square pixels")
        strike = Strike(ppem=ppem, resolution=72)
        scale = font["head"].unitsPerEm / ppem
        for name, bitmap in bitmaps.items():
            if bitmap.__class__.__name__ != "cbdt_bitmap_format_17":
                raise ValueError("Expected PNG glyphs with small bitmap metrics")
            metrics = bitmap.metrics
            x = metrics.BearingX
            y = metrics.BearingY - metrics.height
            strike.glyphs[name] = BitmapGlyph(
                glyphName=name,
                # With contours, sbix offsets are relative to the glyph bounding box's
                # lower-left corner, where the bitmap is already positioned below.
                originOffsetX=0,
                originOffsetY=0,
                graphicType="png ",
                imageData=bitmap.imageData,
            )

            # CoreText needs outline bounds for bitmap-only glyph metrics. Two single-point
            # contours carry those bounds without adding any visible outline or filled area.
            glyph = Glyph()
            glyph.numberOfContours = 2
            glyph.coordinates = GlyphCoordinates([
                (round(x * scale), round(y * scale)),
                (round((x + metrics.width) * scale), round((y + metrics.height) * scale)),
            ])
