"""Replace user-facing Beutl product names in localization values.

Internal identifiers, URLs, MCP server names, and upstream service names stay.
"""

from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
LANG = ROOT / "src" / "Beutl.Language"

KEEP = [
    "Beutl Hosted Git",
    "Beutl Web",
    "Beutl storage",
    "Beutl account",
    "Beutl repositories",
    "Beutl repository",
    "Beutl Repositories",
    "Sign in to Beutl",
    "beutl-agent",
