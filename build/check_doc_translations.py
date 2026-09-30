"""Checks that the translated README, CONTRIBUTING and CODE_OF_CONDUCT match the UI languages.

The English documents live at the repository root. Each other language the editor's UI
offers (LocalizeService.s_supported) has its copies under docs/i18n/<culture>/, and every
copy starts with the same language switcher line, which this script can also write.
Contributed translations into languages the UI lacks are listed in EXTRA_DOCUMENTS.

Usage: check_doc_translations.py [--fix-switchers]
"""

import os
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
LOCALIZE_SERVICE = Path("src/Beutl.Language/LocalizeService.cs")
I18N = Path("docs/i18n")
DOCUMENTS = ("README.md", "CONTRIBUTING.md", "CODE_OF_CONDUCT.md")
DEFAULT_CULTURE = "en-US"

# Shown in the switcher, in each language's own name. A culture added to the UI needs an entry.
NATIVE_NAMES = {
    "en-US": "English",
    "ja-JP": "日本語",
    "zh-CN": "简体中文",
    "ko-KR": "한국어",
    "es": "Español",
    "de": "Deutsch",
    "fr": "Français",
    "it": "Italiano",
    "pl": "Polski",
    "pt-BR": "Português (Brasil)",
    "ru": "Русский",
    "tr": "Türkçe",
    "vi": "Tiếng Việt",
}

# Languages the UI does not offer, kept for the documents listed: contributed translations.
EXTRA_DOCUMENTS = {}


def ui_cultures(root):
    source = (root / LOCALIZE_SERVICE).read_text(encoding="utf-8-sig")
