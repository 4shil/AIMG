import fnmatch
import unittest

from check_third_party_notices import notice_patterns, runtime_packages


class ThirdPartyNoticesTests(unittest.TestCase):
    def test_follows_project_and_transitive_edges_to_shipped_files(self):
        packages = {
