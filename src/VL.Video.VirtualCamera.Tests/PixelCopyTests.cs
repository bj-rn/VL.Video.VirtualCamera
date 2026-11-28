using System.Diagnostics;
using NUnit.Framework;

namespace VL.Video.VirtualCamera.Tests;

/// <summary>
/// Tests for the copy of a BGRA or RGBA source frame into the camera sized BGRA
/// slot. The expected bytes are written by hand, four bytes per pixel.
/// </summary>
[TestFixture]
public class PixelCopyTests
{
    /// <summary>
    /// Runs the copy into a destination that is filled with 0xAB first, so that
    /// the tests can see which bytes the copy writes.
    /// </summary>
    private static byte[] Copy(byte[] source, int sourceWidth, int sourceHeight,
        bool swapRedBlue, int targetWidth, int targetHeight)
    {
        var destination = new byte[targetWidth * targetHeight * 4];
        destination.AsSpan().Fill(0xAB);
        PixelCopy.Copy(source, sourceWidth, sourceHeight, swapRedBlue,
            targetWidth, targetHeight, destination);
        return destination;
    }

    [Test]
    public void Bgra_SameSize_CopiesTheSourceAndKeepsAlpha()
    {
        byte[] source =
        {
            1, 2, 3, 4,      5, 6, 7, 8,
            9, 10, 11, 0,    12, 13, 14, 255,
        };

        var actual = Copy(source, 2, 2, swapRedBlue: false, 2, 2);

        byte[] expected =
        {
            1, 2, 3, 4,      5, 6, 7, 8,
            9, 10, 11, 0,    12, 13, 14, 255,
        };
        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public void Rgba_SameSize_SwapsRedAndBlueAndSetsAlpha()
    {
        byte[] source =
        {
            10, 20, 30, 40,    50, 60, 70, 255,
            80, 90, 100, 0,    110, 120, 130, 128,
        };

        var actual = Copy(source, 2, 2, swapRedBlue: true, 2, 2);

        byte[] expected =
        {
            30, 20, 10, 255,    70, 60, 50, 255,
            100, 90, 80, 255,   130, 120, 110, 255,
        };
        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public void ScaleUp_EachSourcePixelFillsABlock()
    {
        // Pixels A, B in the first row and C, D in the second row
        byte[] source =
        {
            1, 2, 3, 9,      4, 5, 6, 9,
            7, 8, 9, 9,      10, 11, 12, 9,
        };

        var actual = Copy(source, 2, 2, swapRedBlue: false, 4, 4);

        byte[] expected =
        {
            1, 2, 3, 255,  1, 2, 3, 255,  4, 5, 6, 255,  4, 5, 6, 255,
            1, 2, 3, 255,  1, 2, 3, 255,  4, 5, 6, 255,  4, 5, 6, 255,
            7, 8, 9, 255,  7, 8, 9, 255,  10, 11, 12, 255,  10, 11, 12, 255,
            7, 8, 9, 255,  7, 8, 9, 255,  10, 11, 12, 255,  10, 11, 12, 255,
        };
        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public void ScaleDown_SelectsTheEvenSourcePixels()
    {
        // Pixel i has the bytes (i, 16 + i, 32 + i, 0), i = y * 4 + x
        var source = new byte[4 * 4 * 4];
        for (var i = 0; i < 16; i++)
        {
            source[i * 4] = (byte)i;
            source[i * 4 + 1] = (byte)(16 + i);
            source[i * 4 + 2] = (byte)(32 + i);
            source[i * 4 + 3] = 0;
        }

        var actual = Copy(source, 4, 4, swapRedBlue: false, 2, 2);

        // Source pixels (0, 0), (2, 0), (0, 2) and (2, 2), that is i = 0, 2, 8, 10
        byte[] expected =
        {
            0, 16, 32, 255,    2, 18, 34, 255,
            8, 24, 40, 255,    10, 26, 42, 255,
        };
        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public void TallSourceInWideTarget_AddsBarsLeftAndRight()
    {
        byte[] source =
        {
            1, 2, 3, 4,      5, 6, 7, 8,
            9, 10, 11, 12,   13, 14, 15, 16,
        };

        var actual = Copy(source, 2, 2, swapRedBlue: true, 4, 2);

        byte[] expected =
        {
            0, 0, 0, 0,  3, 2, 1, 255,    7, 6, 5, 255,     0, 0, 0, 0,
            0, 0, 0, 0,  11, 10, 9, 255,  15, 14, 13, 255,  0, 0, 0, 0,
        };
        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public void WideSourceInTallTarget_AddsBarsTopAndBottom()
    {
        byte[] source =
        {
            1, 2, 3, 4,      5, 6, 7, 8,
            9, 10, 11, 12,   13, 14, 15, 16,
        };

        var actual = Copy(source, 2, 2, swapRedBlue: true, 2, 4);

        byte[] expected =
        {
            0, 0, 0, 0,       0, 0, 0, 0,
            3, 2, 1, 255,     7, 6, 5, 255,
            11, 10, 9, 255,   15, 14, 13, 255,
            0, 0, 0, 0,       0, 0, 0, 0,
        };
        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public void OnePixelSource_SameSize_CopiesThePixel()
    {
        byte[] source = { 1, 2, 3, 4 };

        var actual = Copy(source, 1, 1, swapRedBlue: false, 1, 1);

        Assert.That(actual, Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
    }

    [Test]
    public void OnePixelSource_ScaledUp_FillsTheTarget()
    {
        byte[] source = { 10, 20, 30, 40 };

        var actual = Copy(source, 1, 1, swapRedBlue: true, 3, 3);

        byte[] expected =
        {
            30, 20, 10, 255,  30, 20, 10, 255,  30, 20, 10, 255,
            30, 20, 10, 255,  30, 20, 10, 255,  30, 20, 10, 255,
            30, 20, 10, 255,  30, 20, 10, 255,  30, 20, 10, 255,
        };
        Assert.That(actual, Is.EqualTo(expected));
    }

    // Source width, source height, target width, target height
    private static readonly object[] SizeCases =
    {
        new object[] { 4, 4, 4, 4 },          // same size, multiple of 16 bytes
        new object[] { 7, 3, 7, 3 },          // same size, scalar loop after the vector loop
        new object[] { 1, 1, 1, 1 },          // same size, one pixel
        new object[] { 3, 2, 9, 6 },          // scale up
        new object[] { 16, 12, 5, 4 },        // scale down
        new object[] { 4, 8, 10, 8 },         // bars left and right
        new object[] { 8, 4, 8, 10 },         // bars top and bottom
        new object[] { 5, 7, 13, 11 },        // odd sizes, odd space for the bars
        new object[] { 3, 5, 8, 9 },          // odd space for the bars
        new object[] { 640, 360, 1920, 1080 }, // scaled width above 1024
        new object[] { 1, 1, 6, 5 },          // one pixel source
        new object[] { 9, 6, 1, 1 },          // one pixel target
    };

    [TestCaseSource(nameof(SizeCases))]
    public void Copy_EqualsReference(int sourceWidth, int sourceHeight, int targetWidth, int targetHeight)
    {
        var source = new byte[sourceWidth * sourceHeight * 4];
        new Random(1234).NextBytes(source);

        foreach (var swapRedBlue in new[] { false, true })
        {
            var expected = new byte[targetWidth * targetHeight * 4];
            var actual = new byte[expected.Length];
            expected.AsSpan().Fill(0xAB);
            actual.AsSpan().Fill(0xAB);

            PixelCopy.CopyReference(source, sourceWidth, sourceHeight, swapRedBlue,
                targetWidth, targetHeight, expected);
            PixelCopy.Copy(source, sourceWidth, sourceHeight, swapRedBlue,
                targetWidth, targetHeight, actual);

            Assert.That(actual, Is.EqualTo(expected), $"swapRedBlue: {swapRedBlue}");
        }
    }

    /// <summary>Prints the time per 1920x1080 frame of Copy and CopyReference.</summary>
    [Test, Explicit("Timing only")]
    public void Timing_1080p()
    {
        Measure("RGBA 1920x1080 same size", 1920, 1080);
        Measure("RGBA 1280x720 to 1920x1080", 1280, 720);
    }

    private static void Measure(string name, int sourceWidth, int sourceHeight)
    {
        const int targetWidth = 1920, targetHeight = 1080, iterations = 20;
        var source = new byte[sourceWidth * sourceHeight * 4];
        new Random(5).NextBytes(source);
        var destination = new byte[targetWidth * targetHeight * 4];

        double Run(Action action)
        {
            action();
            var stopwatch = Stopwatch.StartNew();
            for (var i = 0; i < iterations; i++)
                action();
            return stopwatch.Elapsed.TotalMilliseconds / iterations;
        }

        var fast = Run(() => PixelCopy.Copy(source, sourceWidth, sourceHeight, true,
            targetWidth, targetHeight, destination));
        var reference = Run(() => PixelCopy.CopyReference(source, sourceWidth, sourceHeight, true,
            targetWidth, targetHeight, destination));
        TestContext.Out.WriteLine($"{name}: Copy {fast:F3} ms, CopyReference {reference:F3} ms per frame");
    }
}
