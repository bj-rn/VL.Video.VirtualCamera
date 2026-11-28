#nullable enable
using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VL.Video.VirtualCamera
{
    /// <summary>
    /// Copies a BGRA or RGBA source frame into the camera sized BGRA slot.
    /// BCL only and linked into the test project.
    /// </summary>
    internal static class PixelCopy
    {
        /// <summary>
        /// Copies the source frame into the camera sized destination. Fast path is a
        /// straight copy, otherwise the image is scaled with nearest neighbor
        /// sampling, letterboxed with black bars and swizzled to BGRA as needed.
        /// The output is byte identical to <see cref="CopyReference"/>.
        /// </summary>
        public static void Copy(ReadOnlySpan<byte> source, int sourceWidth, int sourceHeight,
            bool swapRedBlue, int targetWidth, int targetHeight, Span<byte> destination)
        {
            if (sourceWidth == targetWidth && sourceHeight == targetHeight)
            {
                if (swapRedBlue)
                    SwapRedBlueOpaque(source[..destination.Length], destination);
                else
                    source[..destination.Length].CopyTo(destination);
                return;
            }

            destination.Clear();

            var scale = Math.Min((double)targetWidth / sourceWidth, (double)targetHeight / sourceHeight);
            var scaledWidth = Math.Max(1, (int)Math.Round(sourceWidth * scale));
            var scaledHeight = Math.Max(1, (int)Math.Round(sourceHeight * scale));
            var offsetX = (targetWidth - scaledWidth) / 2;
            var offsetY = (targetHeight - scaledHeight) / 2;

            var source32 = MemoryMarshal.Cast<byte, uint>(source);
            var destination32 = MemoryMarshal.Cast<byte, uint>(destination);

            // The source column depends only on x. Compute it one time per call.
            int[]? rentedMap = null;
            Span<int> columnMap = scaledWidth <= 1024
                ? stackalloc int[1024]
                : (rentedMap = ArrayPool<int>.Shared.Rent(scaledWidth));
            columnMap = columnMap[..scaledWidth];

            try
            {
                for (var x = 0; x < scaledWidth; x++)
                    columnMap[x] = Math.Min((int)((long)x * sourceWidth / scaledWidth), sourceWidth - 1);

                var previousSourceY = -1;
                var previousTargetRowStart = 0;

                for (var y = 0; y < scaledHeight; y++)
                {
                    var sourceY = Math.Min((int)((long)y * sourceHeight / scaledHeight), sourceHeight - 1);
                    var targetRowStart = (offsetY + y) * targetWidth + offsetX;
                    var targetRow = destination32.Slice(targetRowStart, scaledWidth);

                    // Same source row as the row before: copy the finished row.
                    if (sourceY == previousSourceY)
                    {
                        destination32.Slice(previousTargetRowStart, scaledWidth).CopyTo(targetRow);
                        continue;
                    }

                    var sourceRow = source32.Slice(sourceY * sourceWidth, sourceWidth);
                    if (swapRedBlue)
                    {
                        for (var x = 0; x < scaledWidth; x++)
                            targetRow[x] = SwizzleRedBlue(sourceRow[columnMap[x]]) | 0xFF000000u;
                    }
                    else
                    {
                        for (var x = 0; x < scaledWidth; x++)
                            targetRow[x] = sourceRow[columnMap[x]] | 0xFF000000u;
                    }

                    previousSourceY = sourceY;
                    previousTargetRowStart = targetRowStart;
                }
            }
            finally
            {
                if (rentedMap != null)
                    ArrayPool<int>.Shared.Return(rentedMap);
            }
        }

        /// <summary>Scalar reference implementation, kept for verification.</summary>
        internal static void CopyReference(ReadOnlySpan<byte> source, int sourceWidth, int sourceHeight,
            bool swapRedBlue, int targetWidth, int targetHeight, Span<byte> destination)
        {
            if (sourceWidth == targetWidth && sourceHeight == targetHeight && !swapRedBlue)
            {
                source[..destination.Length].CopyTo(destination);
                return;
            }

            destination.Clear();

            var scale = Math.Min((double)targetWidth / sourceWidth, (double)targetHeight / sourceHeight);
            var scaledWidth = Math.Max(1, (int)Math.Round(sourceWidth * scale));
            var scaledHeight = Math.Max(1, (int)Math.Round(sourceHeight * scale));
            var offsetX = (targetWidth - scaledWidth) / 2;
            var offsetY = (targetHeight - scaledHeight) / 2;

            for (var y = 0; y < scaledHeight; y++)
            {
                var sourceY = Math.Min((int)((long)y * sourceHeight / scaledHeight), sourceHeight - 1);
                var sourceRow = source.Slice(sourceY * sourceWidth * 4, sourceWidth * 4);
                var targetRow = destination.Slice(((offsetY + y) * targetWidth + offsetX) * 4, scaledWidth * 4);
                for (var x = 0; x < scaledWidth; x++)
                {
                    var sourceX = Math.Min((int)((long)x * sourceWidth / scaledWidth), sourceWidth - 1);
                    var sourcePixel = sourceRow.Slice(sourceX * 4, 4);
                    var targetPixel = targetRow.Slice(x * 4, 4);
                    if (swapRedBlue)
                    {
                        targetPixel[0] = sourcePixel[2];
                        targetPixel[1] = sourcePixel[1];
                        targetPixel[2] = sourcePixel[0];
                    }
                    else
                    {
                        targetPixel[0] = sourcePixel[0];
                        targetPixel[1] = sourcePixel[1];
                        targetPixel[2] = sourcePixel[2];
                    }
                    targetPixel[3] = 255;
                }
            }
        }

        /// <summary>
        /// Swaps red and blue and sets alpha to 255 for buffers of the same size.
        /// Does 4 pixels per step with SSSE3.
        /// </summary>
        private static void SwapRedBlueOpaque(ReadOnlySpan<byte> source, Span<byte> destination)
        {
            var done = 0;
            if (Ssse3.IsSupported)
            {
                // Byte indices that swap byte 0 and byte 2 of each pixel.
                var mask = Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
                var opaque = Vector128.Create(0xFF000000u).AsByte();
                ref var sourceStart = ref MemoryMarshal.GetReference(source);
                ref var destinationStart = ref MemoryMarshal.GetReference(destination);
                var end = destination.Length - Vector128<byte>.Count;
                for (; done <= end; done += Vector128<byte>.Count)
                {
                    var pixels = Vector128.LoadUnsafe(ref sourceStart, (nuint)done);
                    (Ssse3.Shuffle(pixels, mask) | opaque).StoreUnsafe(ref destinationStart, (nuint)done);
                }
            }

            var sourceTail = MemoryMarshal.Cast<byte, uint>(source[done..]);
            var destinationTail = MemoryMarshal.Cast<byte, uint>(destination[done..]);
            for (var i = 0; i < destinationTail.Length; i++)
                destinationTail[i] = SwizzleRedBlue(sourceTail[i]) | 0xFF000000u;
        }

        /// <summary>Swaps byte 0 and byte 2 of a little endian pixel.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint SwizzleRedBlue(uint pixel) =>
            (pixel & 0xFF00FF00u) | ((pixel & 0x00FF0000u) >> 16) | ((pixel & 0x000000FFu) << 16);
    }
}
#nullable restore
