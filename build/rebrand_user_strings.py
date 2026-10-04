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
    "beutl-live",
    "Beutl 1.x",
    "docs.beutl.beditor.net",
    "beutl.beditor.net",
    "github.com/b-editor/beutl",
]

VALUE_RE = re.compile(r"(<value>)(.*?)(</value>)", re.DOTALL)


def rebrand_value(text: str) -> str:
    placeholders: dict[str, str] = {}
    protected = text
    for index, phrase in enumerate(KEEP):
        token = f"@@KEEP{index}@@"
        if phrase in protected:
            placeholders[token] = phrase
            protected = protected.replace(phrase, token)
    protected = protected.replace("Beutl's", "AIMG's").replace("Beutl", "AIMG")
    for token, phrase in placeholders.items():
        protected = protected.replace(token, phrase)
    return protected


