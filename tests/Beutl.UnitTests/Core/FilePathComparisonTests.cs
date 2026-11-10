using System.Runtime.Versioning;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Core;

[TestFixture]
public class FilePathComparisonTests
{
    [Test]
    [UnsupportedOSPlatform("windows")]
    public void DistinctNonLinkChildren_DoNotRequireParentEnumeration()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("Unix directory permissions are required.");
        string parent = CreateTemporaryDirectory();
        File.WriteAllText(Path.Combine(parent, "clip"), "a");
        File.WriteAllText(Path.Combine(parent, ".beutl"), "b");
        UnixFileMode original = File.GetUnixFileMode(parent);
        try
        {
            File.SetUnixFileMode(parent, UnixFileMode.UserExecute);
            Assert.That(FilePathComparison.TryAreSameChildPath(parent, "clip", ".beutl", out bool same), Is.True);
            Assert.That(same, Is.False);
        }
        finally
        {
            File.SetUnixFileMode(parent, original);
            Directory.Delete(parent, true);
        }
    }

    [Test]
    public void Canonical_identity_accepts_whitespace_only_posix_components()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Windows does not preserve whitespace-only path components.");
        }

        string temporaryRoot = CreateTemporaryDirectory();
        string whitespacePath = Path.Combine(temporaryRoot, " ");
        Directory.CreateDirectory(whitespacePath);
        try
        {
            string expectedPath = Path.Combine(FilePathComparison.ResolveCanonicalPath(temporaryRoot), " ");
            Assert.Multiple(() =>
            {
                Assert.That(
                    FilePathComparison.ResolveCanonicalPath(whitespacePath),
                    Is.EqualTo(expectedPath));
                Assert.That(
                    FilePathComparison.TryAreSameChildPath(
                        temporaryRoot,
                        " ",
                        " ",
                        out bool areSame),
                    Is.True);
                Assert.That(areSame, Is.True);
            });
        }
        finally
        {
            Directory.Delete(temporaryRoot, recursive: true);
        }
    }

    [Test]
    public void Canonical_identity_follows_the_actual_volume_casing_rules()
    {
        string temporaryRoot = CreateTemporaryDirectory();
        string storedPath = Path.Combine(temporaryRoot, "Templates");
        string alternatePath = Path.Combine(temporaryRoot, "templates");
        Directory.CreateDirectory(storedPath);
        try
        {
            bool volumeResolvesAlternateCasing = Directory.Exists(alternatePath);

            Assert.That(
                FilePathComparison.AreSameCanonicalPath(storedPath, alternatePath),
                Is.EqualTo(volumeResolvesAlternateCasing));

            if (!volumeResolvesAlternateCasing)
            {
                Directory.CreateDirectory(alternatePath);
                Assert.That(
                    FilePathComparison.AreSameCanonicalPath(storedPath, alternatePath),
                    Is.False);
            }
        }
        finally
        {
            Directory.Delete(temporaryRoot, recursive: true);
        }
    }

    [Test]
    public void Canonical_identity_follows_the_actual_volume_unicode_normalization_rules()
    {
        string temporaryRoot = CreateTemporaryDirectory();
        string composedPath = Path.Combine(temporaryRoot, "caf\u00e9");
        string decomposedPath = Path.Combine(temporaryRoot, "cafe\u0301");
        Directory.CreateDirectory(composedPath);
        try
        {
            bool volumeResolvesAlternateNormalization = Directory.Exists(decomposedPath);

            Assert.That(
                FilePathComparison.AreSameCanonicalPath(composedPath, decomposedPath),
                Is.EqualTo(volumeResolvesAlternateNormalization));

            if (!volumeResolvesAlternateNormalization)
            {
                Directory.CreateDirectory(decomposedPath);
                Assert.That(
                    FilePathComparison.AreSameCanonicalPath(composedPath, decomposedPath),
                    Is.False);
            }
        }
        finally
        {
            Directory.Delete(temporaryRoot, recursive: true);
        }
    }

    [Test]
    public void Canonical_entry_selection_accepts_one_equivalent_spelling_and_prefers_exact()
    {
        string parent = Path.Combine(Path.GetTempPath(), "synthetic-parent");
        string candidate = Path.Combine(parent, "\u00c9");
        string rawIgnoreCase = Path.Combine(parent, "\u00e9");
        string normalizedOrdinal = Path.Combine(parent, "E\u0301");
        string normalizedIgnoreCase = Path.Combine(parent, "e\u0301");

        Assert.Multiple(() =>
        {
            Assert.That(
                FilePathComparison.SelectCanonicalExistingEntry(
                    "\u00c9",
                    candidate,
                    [normalizedIgnoreCase]),
                Is.EqualTo(normalizedIgnoreCase));
            Assert.That(
                FilePathComparison.SelectCanonicalExistingEntry(
                    "\u00c9",
                    candidate,
                    [normalizedOrdinal]),
                Is.EqualTo(normalizedOrdinal));
            Assert.That(
                FilePathComparison.SelectCanonicalExistingEntry(
                    "\u00c9",
                    candidate,
                    [rawIgnoreCase]),
                Is.EqualTo(rawIgnoreCase));
            Assert.That(
                FilePathComparison.SelectCanonicalExistingEntry(
                    "\u00c9",
                    candidate,
                    [rawIgnoreCase, candidate]),
                Is.EqualTo(candidate));
        });
    }

    [Test]
    public void Canonical_entry_selection_fails_closed_across_equivalence_categories()
    {
        string parent = Path.Combine(Path.GetTempPath(), "synthetic-parent");
        string candidate = Path.Combine(parent, "\u00c9");

        string selected = FilePathComparison.SelectCanonicalExistingEntry(
            "\u00c9",
            candidate,
            [
                Path.Combine(parent, "\u00e9"),
                Path.Combine(parent, "E\u0301"),
            ]);

        Assert.That(selected, Is.EqualTo(candidate));
    }

    [Test]
    public void Canonical_entry_selection_fails_closed_when_the_best_rank_is_ambiguous()
    {
        string parent = Path.Combine(Path.GetTempPath(), "synthetic-parent");
        string candidate = Path.Combine(parent, "CAF\u00c9");

        string selected = FilePathComparison.SelectCanonicalExistingEntry(
            "CAF\u00c9",
            candidate,
            [
                Path.Combine(parent, "caf\u00e9"),
                Path.Combine(parent, "Caf\u00e9"),
                Path.Combine(parent, "CAFE\u0301"),
            ]);

        Assert.That(selected, Is.EqualTo(candidate));
    }

    [Test]
    public void Canonical_entry_selection_tolerates_a_listing_that_repeats_a_name()
    {
        string parent = Path.Combine(Path.GetTempPath(), "synthetic-parent");
        string entry = Path.Combine(parent, "Templates");
        var entries = new FilePathComparison.ResolutionContext.DirectoryEntries([entry, entry]);

        Assert.Multiple(() =>
        {
            Assert.That(entries.Select("Templates", entry), Is.EqualTo(entry));
            Assert.That(
                entries.Select("templates", Path.Combine(parent, "templates")),
                Is.EqualTo(entry));
        });
    }

    [Test]
    public void Containment_includes_the_root_and_rejects_a_sibling()
    {
        string temporaryRoot = CreateTemporaryDirectory();
        string child = Path.Combine(temporaryRoot, "nested", "item.json");
        string sibling = temporaryRoot + "-sibling";
        Directory.CreateDirectory(Path.GetDirectoryName(child)!);
        Directory.CreateDirectory(sibling);
        File.WriteAllText(child, "content");
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(
                    FilePathComparison.IsSameOrDescendant(temporaryRoot, temporaryRoot),
                    Is.True);
                Assert.That(
                    FilePathComparison.IsSameOrDescendant(temporaryRoot, child),
                    Is.True);
                Assert.That(
                    FilePathComparison.IsSameOrDescendant(temporaryRoot, sibling),
                    Is.False);
            });
        }
        finally
        {
            Directory.Delete(temporaryRoot, recursive: true);
            Directory.Delete(sibling, recursive: true);
        }
    }

    [Test]
    public void Child_path_comparison_reports_the_actual_volume_result()
    {
        string temporaryRoot = CreateTemporaryDirectory();
        const string storedName = "Metadata";
        const string alternateName = "mETADATA";
        Directory.CreateDirectory(Path.Combine(temporaryRoot, storedName));
        try
        {
            bool volumeResolvesAlternateCasing =
                Directory.Exists(Path.Combine(temporaryRoot, alternateName));

            Assert.That(
                FilePathComparison.TryAreSameChildPath(
                    temporaryRoot,
                    storedName,
                    alternateName,
                    out bool areSame),
                Is.True);
            Assert.That(areSame, Is.EqualTo(volumeResolvesAlternateCasing));

            if (!volumeResolvesAlternateCasing)
            {
                Directory.CreateDirectory(Path.Combine(temporaryRoot, alternateName));
                Assert.That(
                    FilePathComparison.TryAreSameChildPath(
                        temporaryRoot,
                        storedName,
                        alternateName,
                        out areSame),
                    Is.True);
                Assert.That(areSame, Is.False);
            }
        }
        finally
        {
            Directory.Delete(temporaryRoot, recursive: true);
        }
    }

    [Test]
    public void Child_path_comparison_reports_the_actual_volume_unicode_normalization_result()
    {
        string temporaryRoot = CreateTemporaryDirectory();
        const string composedName = "caf\u00e9";
        const string decomposedName = "cafe\u0301";
        Directory.CreateDirectory(Path.Combine(temporaryRoot, composedName));
        try
        {
            bool volumeResolvesAlternateNormalization =
                Directory.Exists(Path.Combine(temporaryRoot, decomposedName));

            Assert.That(
                FilePathComparison.TryAreSameChildPath(
                    temporaryRoot,
                    composedName,
                    decomposedName,
                    out bool areSame),
                Is.True);
            Assert.That(areSame, Is.EqualTo(volumeResolvesAlternateNormalization));

            if (!volumeResolvesAlternateNormalization)
            {
                Directory.CreateDirectory(Path.Combine(temporaryRoot, decomposedName));
                Assert.That(
                    FilePathComparison.TryAreSameChildPath(
                        temporaryRoot,
                        composedName,
                        decomposedName,
                        out areSame),
                    Is.True);
                Assert.That(areSame, Is.False);
            }
        }
        finally
        {
            Directory.Delete(temporaryRoot, recursive: true);
        }
    }

    [TestCase(".")]
    [TestCase("..")]
    [TestCase("nested/item")]
    public void Child_path_comparison_rejects_non_child_names(string invalidName)
    {
        Assert.Throws<ArgumentException>(() =>
            FilePathComparison.TryAreSameChildPath(
                Path.GetTempPath(),
                invalidName,
                "item",
                out _));
    }

    [Test]
    public void Canonical_identity_resolves_symbolic_link_aliases()
    {
        string temporaryRoot = CreateTemporaryDirectory();
        string target = Path.Combine(temporaryRoot, "target");
        string alias = Path.Combine(temporaryRoot, "alias");
        Directory.CreateDirectory(target);
        try
        {
            SymbolicLinks.CreateOrIgnore(alias, target, directory: true);

            Assert.That(FilePathComparison.AreSameCanonicalPath(target, alias), Is.True);
        }
        finally
        {
            Directory.Delete(temporaryRoot, recursive: true);
        }
    }

    [Test]
    public void Child_path_comparison_resolves_differently_named_symbolic_links()
    {
        string temporaryRoot = CreateTemporaryDirectory();
        string target = Path.Combine(temporaryRoot, ".git");
        string alias = Path.Combine(temporaryRoot, "metadata");
        Directory.CreateDirectory(target);
        try
        {
            SymbolicLinks.CreateOrIgnore(alias, target, directory: true);

            Assert.That(
                FilePathComparison.TryAreSameChildPath(
                    temporaryRoot,
                    "metadata",
                    ".git",
                    out bool areSame),
                Is.True);
            Assert.That(areSame, Is.True);
        }
        finally
        {
            Directory.Delete(temporaryRoot, recursive: true);
        }
    }

    [Test]
    public void Canonical_identity_applies_parent_segments_after_resolving_symbolic_links()
    {
        string temporaryRoot = CreateTemporaryDirectory();
        string lexicalParent = Path.Combine(temporaryRoot, "lexical");
        string targetParent = Path.Combine(temporaryRoot, "outside");
        string targetLeaf = Path.Combine(temporaryRoot, "outside", "leaf");
        string alias = Path.Combine(lexicalParent, "alias");
        Directory.CreateDirectory(lexicalParent);
        Directory.CreateDirectory(targetLeaf);
        try
        {
            SymbolicLinks.CreateOrIgnore(alias, targetLeaf, directory: true);

            Assert.That(
                FilePathComparison.AreSameCanonicalPath(
                    Path.Combine(alias, ".."),
                    Path.Combine(targetLeaf, "..")),
                Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(
                    FilePathComparison.ResolveCanonicalPath(Path.Combine(alias, "..")),
                    Is.EqualTo(FilePathComparison.ResolveCanonicalPath(targetParent)));
                Assert.That(
                    FilePathComparison.IsSameOrDescendant(
                        targetParent,
                        Path.Combine(alias, "..")),
                    Is.True);
                Assert.That(
                    FilePathComparison.IsSameOrDescendant(
                        lexicalParent,
                        Path.Combine(alias, "..")),
                    Is.False);
            });
        }
        finally
        {
            Directory.Delete(temporaryRoot, recursive: true);
        }
    }

    [Test]
    public void ResolveCanonicalPath_BrokenSymlink_FollowsLinkTargetOutsideRoot()
    {
        string root = CreateWorkDirectoryRoot();
        try
        {
            string linkPath = Path.Combine(root, "escape");
            string missingTarget = Path.Combine(CanonicalTempPath(), "pb-target-" + Guid.NewGuid().ToString("N"));
            SymbolicLinks.CreateOrIgnore(linkPath, missingTarget);

            string resolved = FilePathComparison.ResolveCanonicalPath(linkPath);

            Assert.That(
                resolved.StartsWith(root, PathBoundary.Comparison),
                Is.False,
                $"A broken symlink must resolve to its target, not its in-root path. Got: {resolved}");
            Assert.That(resolved, Is.EqualTo(Path.GetFullPath(missingTarget)));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public void ResolveCanonicalPath_BrokenSymlinkWithRelativeTarget_ResolvesAgainstLinkDirectory()
    {
        string root = CreateWorkDirectoryRoot();
        try
        {
            string linkDir = Path.Combine(root, "sub");
            Directory.CreateDirectory(linkDir);
            string linkPath = Path.Combine(linkDir, "escape");
            // A broken link's relative target resolves against the link's own directory, not the process CWD.
            string relativeTarget = Path.Combine("..", "pb-rel-missing-" + Guid.NewGuid().ToString("N"));
            SymbolicLinks.CreateOrIgnore(linkPath, relativeTarget);

            string resolved = FilePathComparison.ResolveCanonicalPath(linkPath);

            Assert.That(resolved, Is.EqualTo(Path.GetFullPath(Path.Combine(linkDir, relativeTarget))));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public void ResolveCanonicalPath_PlainMissingPath_ReappendsRemainderUnderRoot()
    {
        string root = CreateWorkDirectoryRoot();
        try
        {
            string missing = Path.Combine(root, "a", "b", "c.txt");

            string resolved = FilePathComparison.ResolveCanonicalPath(missing);

            Assert.That(resolved, Is.EqualTo(Path.GetFullPath(missing)));
