#nullable enable
using System;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VL.Video.VirtualCamera
{
    /// <summary>
    /// Converts top down BGRA frames to NV12 (Y plane followed by an interleaved
    /// UV plane at half vertical resolution) using Microsoft's documented integer
    /// approximation of BT.601.
    ///
    /// The output uses the limited (studio) range: Y in 16..235, U and V in
    /// 16..240. This is deliberate: NV12 without explicit range metadata is
    /// interpreted as limited range by every consumer, it is what hardware webcams
    /// and the CColorConvertDMO this class replaces produce, and full range output
    /// would render with crushed blacks and clipped whites unless
    /// MF_MT_VIDEO_NOMINAL_RANGE is both set and honored, which is inconsistent
    /// across the Frame Server transcode paths and the DirectShow bridge. Flagged
    /// full range output could become an opt-in follow-up.
    ///
    /// The Y plane uses an SSE2/SSSE3 accelerated path when available (win-x64,
    /// effectively always) with a scalar fallback producing bit identical results;
    /// chroma runs scalar on a quarter of the pixels. 4K frames convert in a few
    /// milliseconds, comfortably inside a 60 fps budget.
    /// </summary>
    internal static class VCamColorConvert
    {
        /// <summary>
        /// Converts a tightly packed BGRA frame into pitched NV12 planes.
        /// </summary>
        /// <param name="bgra">Source pixels, 4 bytes per pixel (B G R A), rows of
        /// exactly width pixels, top down.</param>
        /// <param name="width">Frame width, positive and even.</param>
        /// <param name="height">Frame height, positive and even.</param>
        /// <param name="yPlane">Destination luma plane, height rows of yPitch bytes.</param>
        /// <param name="yPitch">Luma row pitch in bytes, at least width.</param>
        /// <param name="uvPlane">Destination interleaved chroma plane, height / 2
        /// rows of uvPitch bytes (U at even offsets, V at odd offsets).</param>
        /// <param name="uvPitch">Chroma row pitch in bytes, at least width.</param>
        public static void ConvertBgraToNv12(ReadOnlySpan<byte> bgra, int width, int height,
            Span<byte> yPlane, int yPitch, Span<byte> uvPlane, int uvPitch)
        {
            Validate(bgra, width, height, yPlane, yPitch, uvPlane, uvPitch);
            if (Ssse3.IsSupported)
            {
                ConvertLumaSimd(bgra, width, height, yPlane, yPitch);
                ConvertChromaSimd(bgra, width, height, uvPlane, uvPitch);
            }
            else
            {
                ConvertLumaScalar(bgra, width, height, yPlane, yPitch);
                ConvertChromaScalar(bgra, width, height, uvPlane, uvPitch);
            }
        }

        /// <summary>
        /// Converts into a tightly packed NV12 buffer (pitch equals width):
        /// width * height luma bytes followed by width * height / 2 chroma bytes.
        /// </summary>
        public static void ConvertBgraToNv12(ReadOnlySpan<byte> bgra, int width, int height, Span<byte> nv12)
        {
            if (nv12.Length < width * height * 3 / 2)
                throw new ArgumentException("NV12 destination is too small.", nameof(nv12));
            ConvertBgraToNv12(bgra, width, height,
                nv12[..(width * height)], width,
                nv12.Slice(width * height, width * height / 2), width);
        }

        /// <summary>Scalar reference implementation, kept for verification.</summary>
        internal static void ConvertReference(ReadOnlySpan<byte> bgra, int width, int height,
            Span<byte> yPlane, int yPitch, Span<byte> uvPlane, int uvPitch)
        {
            Validate(bgra, width, height, yPlane, yPitch, uvPlane, uvPitch);
            ConvertLumaScalar(bgra, width, height, yPlane, yPitch);
            ConvertChromaScalar(bgra, width, height, uvPlane, uvPitch);
        }

        private static void Validate(ReadOnlySpan<byte> bgra, int width, int height,
            Span<byte> yPlane, int yPitch, Span<byte> uvPlane, int uvPitch)
        {
            if (width <= 0 || (width & 1) != 0)
                throw new ArgumentException("Width must be positive and even.", nameof(width));
            if (height <= 0 || (height & 1) != 0)
                throw new ArgumentException("Height must be positive and even.", nameof(height));
            if (bgra.Length < width * height * 4)
                throw new ArgumentException("BGRA source is too small.", nameof(bgra));
            if (yPitch < width)
                throw new ArgumentException("Luma pitch is smaller than the width.", nameof(yPitch));
            if (uvPitch < width)
                throw new ArgumentException("Chroma pitch is smaller than the width.", nameof(uvPitch));
            if (yPlane.Length < (long)yPitch * (height - 1) + width)
                throw new ArgumentException("Luma destination is too small.", nameof(yPlane));
            if (uvPlane.Length < (long)uvPitch * (height / 2 - 1) + width)
                throw new ArgumentException("Chroma destination is too small.", nameof(uvPlane));
        }

        // Y = ((66 R + 129 G + 25 B + 128) >> 8) + 16, never leaves 16..235 for
        // 8 bit input, so no clamping is required
        private static void ConvertLumaScalar(ReadOnlySpan<byte> bgra, int width, int height,
            Span<byte> yPlane, int yPitch)
        {
            for (var y = 0; y < height; y++)
            {
                var source = bgra.Slice(y * width * 4, width * 4);
                var destination = yPlane.Slice(y * yPitch, width);
                for (var x = 0; x < width; x++)
                {
                    int b = source[x * 4], g = source[x * 4 + 1], r = source[x * 4 + 2];
                    destination[x] = (byte)(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
                }
            }
        }

        // Same math as ConvertLumaScalar, eight pixels per iteration: widen BGRA
        // bytes to signed 16 bit lanes, multiply add adjacent pairs against
        // [25 B, 129 G] and [66 R, 0 A], horizontally add the two partial sums per
        // pixel, then bias, shift and pack back to bytes
        private static void ConvertLumaSimd(ReadOnlySpan<byte> bgra, int width, int height,
            Span<byte> yPlane, int yPitch)
        {
            var coefficients = Vector128.Create((short)25, 129, 66, 0, 25, 129, 66, 0);
            var bias = Vector128.Create(128);
            var offset = Vector128.Create((short)16);
            var zero = Vector128<byte>.Zero;

            var simdWidth = width & ~7;

            unsafe
            {
                fixed (byte* sourceBase = bgra)
                fixed (byte* destinationBase = yPlane)
                {
                    for (var y = 0; y < height; y++)
                    {
                        var source = sourceBase + (long)y * width * 4;
                        var destination = destinationBase + (long)y * yPitch;

                        for (var x = 0; x < simdWidth; x += 8)
                        {
                            var pixels0 = Sse2.LoadVector128(source + x * 4);        // pixels 0..3
                            var pixels1 = Sse2.LoadVector128(source + x * 4 + 16);   // pixels 4..7

                            var lo0 = Sse2.UnpackLow(pixels0, zero).AsInt16();
                            var hi0 = Sse2.UnpackHigh(pixels0, zero).AsInt16();
                            var lo1 = Sse2.UnpackLow(pixels1, zero).AsInt16();
                            var hi1 = Sse2.UnpackHigh(pixels1, zero).AsInt16();

                            // pmaddwd: per pixel two partial sums (25B + 129G, 66R)
                            var partial0 = Sse2.MultiplyAddAdjacent(lo0, coefficients);
                            var partial1 = Sse2.MultiplyAddAdjacent(hi0, coefficients);
                            var partial2 = Sse2.MultiplyAddAdjacent(lo1, coefficients);
                            var partial3 = Sse2.MultiplyAddAdjacent(hi1, coefficients);

                            // phaddd: [y0, y1, y2, y3] and [y4, y5, y6, y7]
                            var sums0 = Ssse3.HorizontalAdd(partial0, partial1);
                            var sums1 = Ssse3.HorizontalAdd(partial2, partial3);

                            sums0 = Sse2.ShiftRightArithmetic(Sse2.Add(sums0, bias), 8);
                            sums1 = Sse2.ShiftRightArithmetic(Sse2.Add(sums1, bias), 8);

                            var packed = Sse2.PackSignedSaturate(sums0, sums1);
                            packed = Sse2.Add(packed, offset);
                            var bytes = Sse2.PackUnsignedSaturate(packed, packed);

                            Sse2.StoreScalar((long*)(destination + x), bytes.AsInt64());
                        }

                        for (var x = simdWidth; x < width; x++)
                        {
                            int b = source[x * 4], g = source[x * 4 + 1], r = source[x * 4 + 2];
                            destination[x] = (byte)(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
                        }
                    }
                }
            }
        }

        // Same math as ConvertChromaScalar, two 2x2 blocks (four source pixels of
        // width) per iteration: add the two rows in unsigned 16 bit lanes, fold the
        // two pixels of each block with a lane shift, combine two blocks into one
        // vector and evaluate the U and V dot products with multiply add adjacent
        // plus one horizontal add
        private static void ConvertChromaSimd(ReadOnlySpan<byte> bgra, int width, int height,
            Span<byte> uvPlane, int uvPitch)
        {
            // Per block sums arrive as lanes [B, G, R, A]; pmaddwd pairs them as
            // (B, G) and (R, A)
            var uCoefficients = Vector128.Create((short)112, -74, -38, 0, 112, -74, -38, 0);
            var vCoefficients = Vector128.Create((short)-18, -94, 112, 0, -18, -94, 112, 0);
            var bias = Vector128.Create(512);
            var offset = Vector128.Create(128);
            var zero = Vector128<byte>.Zero;

            var simdWidth = width & ~3;

            unsafe
            {
                fixed (byte* sourceBase = bgra)
                fixed (byte* destinationBase = uvPlane)
                {
                    for (var y = 0; y < height; y += 2)
                    {
                        var row0 = sourceBase + (long)y * width * 4;
                        var row1 = row0 + width * 4;
                        var destination = destinationBase + (long)(y / 2) * uvPitch;

                        for (var x = 0; x < simdWidth; x += 4)
                        {
                            var top = Sse2.LoadVector128(row0 + x * 4);      // pixels x..x+3, row y
                            var bottom = Sse2.LoadVector128(row1 + x * 4);   // pixels x..x+3, row y+1

                            // Vertical sums per channel, unsigned 16 bit (max 510)
                            var vertLo = Sse2.Add(Sse2.UnpackLow(top, zero).AsUInt16(),
                                Sse2.UnpackLow(bottom, zero).AsUInt16());    // pixels x, x+1
                            var vertHi = Sse2.Add(Sse2.UnpackHigh(top, zero).AsUInt16(),
                                Sse2.UnpackHigh(bottom, zero).AsUInt16());   // pixels x+2, x+3

                            // Fold the two pixels of each block: lower four lanes
                            // become the block channel sums (max 1020)
                            var block0 = Sse2.Add(vertLo, Sse2.ShiftRightLogical128BitLane(vertLo, 8));
                            var block1 = Sse2.Add(vertHi, Sse2.ShiftRightLogical128BitLane(vertHi, 8));

                            // [B0 G0 R0 A0 B1 G1 R1 A1]
                            var blocks = Sse2.UnpackLow(block0.AsUInt64(), block1.AsUInt64()).AsInt16();

                            // [U0' U1' ...] and [V0' V1' ...] partial pairs
                            var uPartial = Sse2.MultiplyAddAdjacent(blocks, uCoefficients);
                            var vPartial = Sse2.MultiplyAddAdjacent(blocks, vCoefficients);

                            // [U0 U1 V0 V1]
                            var sums = Ssse3.HorizontalAdd(uPartial, vPartial);
                            sums = Sse2.Add(Sse2.ShiftRightArithmetic(Sse2.Add(sums, bias), 10), offset);

                            // Reorder to [U0 V0 U1 V1] and pack to bytes
                            var interleaved = Sse2.Shuffle(sums, 0b11_01_10_00);
                            var packed16 = Sse2.PackSignedSaturate(interleaved, interleaved);
                            var packed8 = Sse2.PackUnsignedSaturate(packed16, packed16);

                            *(uint*)(destination + x) = packed8.AsUInt32().GetElement(0);
                        }

                        for (var x = simdWidth; x < width; x += 2)
                        {
                            var i0 = x * 4;
                            var i1 = i0 + 4;
                            var bs = row0[i0] + row0[i1] + row1[i0] + row1[i1];
                            var gs = row0[i0 + 1] + row0[i1 + 1] + row1[i0 + 1] + row1[i1 + 1];
                            var rs = row0[i0 + 2] + row0[i1 + 2] + row1[i0 + 2] + row1[i1 + 2];
                            destination[x] = (byte)(((-38 * rs - 74 * gs + 112 * bs + 512) >> 10) + 128);
                            destination[x + 1] = (byte)(((112 * rs - 94 * gs - 18 * bs + 512) >> 10) + 128);
                        }
                    }
                }
            }
        }

        // Per 2x2 block on channel sums (0..1020), folding the average into the
        // shift to avoid double rounding:
        // U = ((-38 Rs - 74 Gs + 112 Bs + 512) >> 10) + 128
        // V = ((112 Rs - 94 Gs - 18 Bs + 512) >> 10) + 128
        // Results never leave 16..240 for 8 bit input, no clamping required
        private static void ConvertChromaScalar(ReadOnlySpan<byte> bgra, int width, int height,
            Span<byte> uvPlane, int uvPitch)
        {
            for (var y = 0; y < height; y += 2)
            {
                var row0 = bgra.Slice(y * width * 4, width * 4);
                var row1 = bgra.Slice((y + 1) * width * 4, width * 4);
                var destination = uvPlane.Slice(y / 2 * uvPitch, width);
                for (var x = 0; x < width; x += 2)
                {
                    var i0 = x * 4;
                    var i1 = i0 + 4;
                    var bs = row0[i0] + row0[i1] + row1[i0] + row1[i1];
                    var gs = row0[i0 + 1] + row0[i1 + 1] + row1[i0 + 1] + row1[i1 + 1];
                    var rs = row0[i0 + 2] + row0[i1 + 2] + row1[i0 + 2] + row1[i1 + 2];
                    destination[x] = (byte)(((-38 * rs - 74 * gs + 112 * bs + 512) >> 10) + 128);
                    destination[x + 1] = (byte)(((112 * rs - 94 * gs - 18 * bs + 512) >> 10) + 128);
                }
            }
        }
    }
}
#nullable restore
