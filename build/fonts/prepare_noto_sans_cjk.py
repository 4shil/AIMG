"""Limit the pinned variable Noto Sans CJK fonts to the weights Beutl uses, with Regular as their default.

Requires fontTools 4.60.1. Upstream starts at Thin, which is the weight that a font stack without support for the axis
draws. No glyph, character or OpenType feature changes.
"""

import argparse
import hashlib
from pathlib import Path

from fontTools.ttLib import TTFont
from fontTools.varLib import instancer

