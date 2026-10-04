using System.Collections.Immutable;

using Beutl.Editor.Models;

namespace Beutl.Models;

public partial class FrameCacheManager
{
    // |□■■■■□□□■□■■■□|
    // CalculateBlocks() -> [(1, 4), (8, 1), (10, 3)]
    public ImmutableArray<CacheBlock> CalculateBlocks()
    {
        return CalculateBlocks(int.MinValue, int.MaxValue);
    }

    public ImmutableArray<CacheBlock> CalculateBlocks(int start, int end)
    {
        lock (_lock)
            return CalculateBlocksCore(start, end);
    }

    // Under _lock.
    private ImmutableArray<CacheBlock> CalculateBlocksCore(int start, int end)
    {
        var list = new List<CacheBlock>();
        int blockStart = -1;
        int expect = 0;
