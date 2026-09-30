import tempfile
import unittest
import zipfile
from pathlib import Path

import check_extension_package as check


VERSION = "0.0.0-ci"
DLL = f"lib/net11.0/{check.NAME}.dll"


def nuspec(*dependencies):
    elements = "".join(f'<dependency id="{package_id}" version="{version}" />' for package_id, version in dependencies)
    return (
        '<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><dependencies>'
        f'<group targetFramework="net11.0">{elements}</group></dependencies></metadata></package>'
    )


class CheckPackageTests(unittest.TestCase):
    def setUp(self):
        self._directory = tempfile.TemporaryDirectory()
        self.directory = Path(self._directory.name)
        self.artifacts = self.directory / "artifacts"
