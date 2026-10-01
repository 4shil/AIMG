using System.Text;

namespace Beutl;

/// <summary>Compares file paths after resolving their existing filesystem identity.</summary>
/// <remarks>
/// Existing components are rewritten to their on-disk spelling and symbolic links are followed.
/// Dot segments are applied after resolving any preceding symbolic link. Nonexistent suffixes
/// retain their lexical spelling. Results describe a point-in-time lookup and do not lock the
/// inspected entries against concurrent replacement. If several non-exact case/normalization
/// candidates are visible, the supplied spelling is retained rather than guessing which distinct
/// entry the filesystem resolved.
/// </remarks>
public static partial class FilePathComparison
{
    private const int MaxSymbolicLinkHops = 64;

    /// <summary>Determines whether two paths have the same canonical spelling.</summary>
    public static bool AreSameCanonicalPath(string left, string right)
        => AreSameCanonicalPath(CreateResolutionContext(), left, right);

    // Shares a caller's resolution context, so repeated comparisons can reuse its listing cache.
    internal static bool AreSameCanonicalPath(ResolutionContext context, string left, string right)
    {
        ValidatePath(left, nameof(left));
        ValidatePath(right, nameof(right));

        return string.Equals(
            context.ResolveCanonicalPath(left),
            context.ResolveCanonicalPath(right),
            StringComparison.Ordinal);
    }

    /// <summary>Determines whether a path is the root itself or one of its descendants.</summary>
    public static bool IsSameOrDescendant(string root, string path)
    {
        ValidatePath(root, nameof(root));
        ValidatePath(path, nameof(path));

        ResolutionContext context = CreateResolutionContext();
        string canonicalRoot = Path.TrimEndingDirectorySeparator(
            context.ResolveCanonicalPath(root));
        string canonicalPath = Path.TrimEndingDirectorySeparator(
            context.ResolveCanonicalPath(path));
        return IsSameOrDescendantCanonicalPath(canonicalRoot, canonicalPath);
    }

    // Inputs must be canonical paths with trailing directory separators trimmed.
    internal static bool IsSameOrDescendantCanonicalPath(string canonicalRoot, string canonicalPath)
    {
        if (string.Equals(canonicalRoot, canonicalPath, StringComparison.Ordinal))
        {
            return true;
        }

        string prefix = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
            ? canonicalRoot
            : canonicalRoot + Path.DirectorySeparatorChar;
        return canonicalPath.StartsWith(prefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// Tries to determine whether two single-component child paths identify the same canonical path.
    /// </summary>
    /// <remarks>
    /// The method returns <see langword="false"/> when case- or normalization-variant children are
    /// both absent or when their filesystem metadata cannot be inspected. A successful result is
    /// only a snapshot; callers that mutate either path still need an operation-specific ownership
    /// mechanism.
    /// </remarks>
    public static bool TryAreSameChildPath(
        string parentPath,
        string leftName,
        string rightName,
        out bool areSame)
        => TryAreSameChildPath(
            CreateResolutionContext(),
            parentPath,
            leftName,
            rightName,
            out areSame);

    internal static bool TryAreSameChildPath(
        ResolutionContext context,
        string parentPath,
        string leftName,
        string rightName,
        out bool areSame)
    {
        ValidatePath(parentPath, nameof(parentPath));
        ValidateChildName(leftName, nameof(leftName));
        ValidateChildName(rightName, nameof(rightName));

        areSame = false;
        if (string.Equals(leftName, rightName, StringComparison.Ordinal))
        {
            areSame = true;
            return true;
        }

        string leftPath = Path.Combine(parentPath, leftName);
        string rightPath = Path.Combine(parentPath, rightName);
        bool leftExists = Path.Exists(leftPath);
        bool rightExists = Path.Exists(rightPath);
        if (!leftExists || !rightExists)
        {
            return leftExists != rightExists;
        }

        try
        {
            // Distinct non-link sibling names cannot converge through their common parent.
            // Keep the full lookup for case/normalization aliases and Windows short names.
            if (!OperatingSystem.IsWindows()
                && !string.Equals(leftName.Normalize(NormalizationForm.FormC), rightName.Normalize(NormalizationForm.FormC), StringComparison.OrdinalIgnoreCase)
                && TryGetLinkTarget(leftPath) is null
                && TryGetLinkTarget(rightPath) is null)
            {
                return true;
            }
            areSame = AreSameCanonicalPath(context, leftPath, rightPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or ArgumentException
                                   or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Resolves symbolic links and the on-disk spelling of each existing path component.
    /// </summary>
    /// <remarks>Any nonexistent suffix is retained exactly as supplied.</remarks>
    public static string ResolveCanonicalPath(string path)
    {
        return CreateResolutionContext().ResolveCanonicalPath(path);
    }

    internal static ResolutionContext CreateResolutionContext()
    {
        return new ResolutionContext();
    }
