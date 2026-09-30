import shutil
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import check_doc_translations as check


class CommittedDocumentsTests(unittest.TestCase):
    def test_translations_match_the_ui_languages(self):
        self.assertEqual(check.verify(check.ROOT), [])


class VerifyTests(unittest.TestCase):
    def setUp(self):
        self._directory = tempfile.TemporaryDirectory()
        self.root = Path(self._directory.name)
        extras = mock.patch.dict(check.EXTRA_DOCUMENTS, {"tr": ("README.md",)}, clear=True)
        extras.start()
        self.addCleanup(extras.stop)
        self.write(
            check.LOCALIZE_SERVICE,
