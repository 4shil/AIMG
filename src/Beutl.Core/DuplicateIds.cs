using Beutl.Logging;
using Beutl.Utilities;
using Microsoft.Extensions.Logging;

namespace Beutl;

// Ids are unique per project. A duplicate is counted on load, save and close and logged once, but is
// not given a new Id: references resolve within their scene first (#2885).
internal static class DuplicateIds
{
    // The count last logged for each project file.
    private static readonly Dictionary<string, int> s_reported = new(StringComparer.Ordinal);
    private static ILogger? s_logger;

    private static ILogger Logger => Log.GetLoggerOnceConfigured(ref s_logger, typeof(DuplicateIds));

    // The objects whose Id an object before them in the walk already has, and up to five of their types.
    public static (int Count, Type[] Types) Count(object root)
    {
        var ids = new HashSet<Guid>();
        var types = new List<Type>();
        int count = 0;
        foreach (object obj in ChildObjects.Walk(root))
