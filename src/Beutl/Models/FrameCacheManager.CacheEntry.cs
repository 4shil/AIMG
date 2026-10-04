using System.Buffers;
using System.Diagnostics.CodeAnalysis;

using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Source;

using SkiaSharp;

namespace Beutl.Models;

public partial class FrameCacheManager
{
    private static unsafe void CopyRows(byte* src, int srcStride, byte* dst, int dstStride, int rowBytes, int rows)
    {
        if (srcStride == dstStride)
        {
            long length = (long)rowBytes * rows;
            Buffer.MemoryCopy(src, dst, length, length);
            return;
        }

        for (int y = 0; y < rows; y++)
        {
            Buffer.MemoryCopy(src + (long)y * srcStride, dst + (long)y * dstStride, rowBytes, rowBytes);
        }
    }

    private sealed class CachePayload(byte[] data, int dataLength, int width, int height, bool isYuv)
    {
        private int _refCount = 1;

        public byte[] Data { get; } = data;
        public int DataLength { get; } = dataLength;
        public int Width { get; } = width;
        public int Height { get; } = height;
        public bool IsYuv { get; } = isYuv;

        public bool TryAddRef()
        {
            int current = Volatile.Read(ref _refCount);
            while (current > 0)
            {
                int observed = Interlocked.CompareExchange(ref _refCount, current + 1, current);
                if (observed == current)
                    return true;
                current = observed;
            }

            return false;
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0 && Data.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(Data);
            }
        }

        public unsafe Bitmap DecodeBitmap()
        {
            var bitmap = Bitmap.CreateUninitialized(Width, Height, BitmapColorType.Bgra8888, BitmapAlphaType.Premul);
            try
            {
                if (!IsYuv)
                {
                    fixed (byte* srcBase = Data)
                    {
                        CopyRows(srcBase, Width * 4, (byte*)bitmap.Data, bitmap.RowBytes, Width * 4, Height);
                    }
                }
                else
                {
                    fixed (byte* yuvPtr = Data)
                    {
                        YuvConversion.I420ToBgra(yuvPtr, (byte*)bitmap.Data, bitmap.RowBytes, Width, Height);
