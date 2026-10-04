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
    block = re.search(r"s_supported\s*=\s*\[(.*?)\];", source, re.S)
    if block is None:
        raise ValueError(f"{LOCALIZE_SERVICE}: s_supported not found")
    return re.findall(r'"([^"]+)"', block.group(1))


def document_path(culture, document):
    if culture == DEFAULT_CULTURE:
        return Path(document)
    return I18N / culture / document


def document_cultures(cultures, document):
    return list(cultures) + [c for c, documents in EXTRA_DOCUMENTS.items() if document in documents]


def switcher(cultures, culture, document):
    here = document_path(culture, document).parent
    entries = []
    for other in document_cultures(cultures, document):
        name = NATIVE_NAMES[other]
        if other == culture:
            entries.append(f"__{name}__")
        else:
            target = os.path.relpath(document_path(other, document), here).replace(os.sep, "/")
            entries.append(f"[{name}]({target})")
    return " / ".join(entries)


def verify(root):
    problems = []
    cultures = ui_cultures(root)
    for culture in cultures:
        if culture not in NATIVE_NAMES:
            problems.append(f"{culture}: add its native name to NATIVE_NAMES in {Path(__file__).name}")
    if problems:
        return problems

    translated = [c for c in cultures if c != DEFAULT_CULTURE] + list(EXTRA_DOCUMENTS)
    i18n = root / I18N
    present = sorted(p.name for p in i18n.iterdir() if p.is_dir()) if i18n.is_dir() else []
    for extra in sorted(set(present) - set(translated)):
        problems.append(f"{I18N / extra}: not a UI language ({LOCALIZE_SERVICE})")

    for document in DOCUMENTS:
