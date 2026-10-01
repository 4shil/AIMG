using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace Beutl;

public static partial class FilePathComparison
{
    private static readonly UTF8Encoding s_strictFileNameUtf8 = new(false, true);

    private static unsafe string? TryGetMacExistingEntry(string parent, string component, string candidate)
    {
        // Preserve the strict resolver's directory-read requirement. getattrlist alone also
        // succeeds through traverse-only parents; those must retain the existing fallback rules.
        nint directory = OpenMacDirectory(parent);
        if (directory == 0)
        {
            return null;
        }

        try
        {
            var attributes = new MacAttributeList { BitmapCount = 5, CommonAttributes = 1 }; // ATTR_CMN_NAME
            const int BufferSize = 4096;
            byte* buffer = stackalloc byte[BufferSize];
            // FSOPT_NOFOLLOW preserves the final symlink's own name. The main resolver still
            // follows it before interpreting subsequent dot segments.
            if (GetMacAttributes(candidate, ref attributes, buffer, BufferSize, 1) != 0)
            {
                return null;
            }

            string? name = DecodeMacEntryName(new ReadOnlySpan<byte>(buffer, BufferSize));
            if (name is null
                || !string.Equals(name.Normalize(NormalizationForm.FormC),
