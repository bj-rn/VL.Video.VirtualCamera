#nullable enable
using System;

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
        /// </summary>
        public static void Copy(ReadOnlySpan<byte> source, int sourceWidth, int sourceHeight,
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
    }
}
#nullable restore
