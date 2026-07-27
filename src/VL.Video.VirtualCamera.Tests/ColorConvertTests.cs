using System.Diagnostics;
using NUnit.Framework;

namespace VL.Video.VirtualCamera.Tests;

/// <summary>
/// Tests for the managed BGRA to NV12 conversion (BT.601 limited range). The
/// SIMD accelerated path must produce byte identical output to the scalar
/// reference implementation.
/// </summary>
[TestFixture]
public class ColorConvertTests
{
    private static byte[] SolidBgra(int width, int height, byte r, byte g, byte b)
    {
        var bgra = new byte[width * height * 4];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = b;
            bgra[i + 1] = g;
            bgra[i + 2] = r;
            bgra[i + 3] = 255;
        }
        return bgra;
    }

    private static (byte[] yPlane, byte[] uvPlane) Convert(byte[] bgra, int width, int height)
    {
        var yPlane = new byte[width * height];
        var uvPlane = new byte[width * height / 2];
        VCamColorConvert.ConvertBgraToNv12(bgra, width, height, yPlane, width, uvPlane, width);
        return (yPlane, uvPlane);
    }

    [TestCase(0, 0, 0, 16, 128, 128, 0, TestName = "Black")]
    [TestCase(255, 255, 255, 235, 128, 128, 0, TestName = "White")]
    [TestCase(255, 0, 0, 82, 90, 240, 2, TestName = "Red")]
    [TestCase(0, 255, 0, 145, 54, 34, 2, TestName = "Green")]
    [TestCase(0, 0, 255, 41, 240, 110, 2, TestName = "Blue")]
    public void SolidColors_MapToBt601LimitedRange(int r, int g, int b,
        int expectedY, int expectedU, int expectedV, int tolerance)
    {
        var (yPlane, uvPlane) = Convert(SolidBgra(16, 16, (byte)r, (byte)g, (byte)b), 16, 16);
        Assert.That(yPlane, Has.All.InRange(expectedY - tolerance, expectedY + tolerance));
        for (var i = 0; i < uvPlane.Length; i += 2)
        {
            Assert.That((int)uvPlane[i], Is.InRange(expectedU - tolerance, expectedU + tolerance), "U");
            Assert.That((int)uvPlane[i + 1], Is.InRange(expectedV - tolerance, expectedV + tolerance), "V");
        }
    }

    [Test]
    public void PaddedPitch_WritesAtOffsets_LeavesPaddingUntouched()
    {
        const int width = 32, height = 8, pitch = width + 16;
        var bgra = SolidBgra(width, height, 255, 255, 255);
        var yPlane = new byte[pitch * height];
        var uvPlane = new byte[pitch * (height / 2)];
        yPlane.AsSpan().Fill(0xAB);
        uvPlane.AsSpan().Fill(0xAB);

        VCamColorConvert.ConvertBgraToNv12(bgra, width, height, yPlane, pitch, uvPlane, pitch);

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
                Assert.That(yPlane[y * pitch + x], Is.EqualTo(235));
            for (var x = width; x < pitch && y < height - 1; x++)
                Assert.That(yPlane[y * pitch + x], Is.EqualTo(0xAB), "luma padding untouched");
        }
        for (var y = 0; y < height / 2; y++)
        {
            for (var x = 0; x < width; x++)
                Assert.That(uvPlane[y * pitch + x], Is.EqualTo(128));
            for (var x = width; x < pitch && y < height / 2 - 1; x++)
                Assert.That(uvPlane[y * pitch + x], Is.EqualTo(0xAB), "chroma padding untouched");
        }
    }

    [Test]
    public void ChromaBlock_AveragesThePixels()
    {
        // A 2x2 block of two red and two blue pixels averages to the midpoint of
        // the red and blue chroma coordinates
        const int width = 2, height = 2;
        var bgra = new byte[width * height * 4];
        // (0,0) red, (1,0) blue, (0,1) red, (1,1) blue
        bgra[2] = 255;
        bgra[4] = 255;
        bgra[width * 4 + 2] = 255;
        bgra[width * 4 + 4] = 255;

        var (_, uvPlane) = Convert(bgra, width, height);
        // Red U 90, blue U 240 -> ~165; red V 240, blue V 110 -> ~175
        Assert.That((int)uvPlane[0], Is.InRange(163, 167), "averaged U");
        Assert.That((int)uvPlane[1], Is.InRange(173, 177), "averaged V");
    }

    [Test]
    public void TightOverload_EqualsPitchedOverload()
    {
        const int width = 34, height = 18;
        var bgra = RandomBgra(width, height, seed: 1);

        var nv12 = new byte[width * height * 3 / 2];
        VCamColorConvert.ConvertBgraToNv12(bgra, width, height, nv12);

        var (yPlane, uvPlane) = Convert(bgra, width, height);
        Assert.That(nv12[..(width * height)], Is.EqualTo(yPlane));
        Assert.That(nv12[(width * height)..], Is.EqualTo(uvPlane));
    }

    [TestCase(15, 16)]
    [TestCase(16, 15)]
    [TestCase(0, 16)]
    public void OddOrInvalidSizes_Throw(int width, int height)
    {
        var bgra = new byte[Math.Max(width * height * 4, 4)];
        var nv12 = new byte[Math.Max(width * height * 2, 4)];
        Assert.Throws<ArgumentException>(() =>
            VCamColorConvert.ConvertBgraToNv12(bgra, width, height, nv12));
    }

    private static byte[] RandomBgra(int width, int height, int seed)
    {
        var bgra = new byte[width * height * 4];
        new Random(seed).NextBytes(bgra);
        return bgra;
    }

    [TestCase(64, 48)]
    [TestCase(34, 18, TestName = "SimdEquality_WidthNotMultipleOfEight")]
    [TestCase(8, 2)]
    [TestCase(1920, 1080)]
    public void SimdPath_EqualsScalarReference(int width, int height)
    {
        var bgra = RandomBgra(width, height, seed: width * 31 + height);
        const int padding = 16;
        var pitch = width + padding;

        var actualY = new byte[pitch * height];
        var actualUv = new byte[pitch * (height / 2)];
        VCamColorConvert.ConvertBgraToNv12(bgra, width, height, actualY, pitch, actualUv, pitch);

        var expectedY = new byte[pitch * height];
        var expectedUv = new byte[pitch * (height / 2)];
        VCamColorConvert.ConvertReference(bgra, width, height, expectedY, pitch, expectedUv, pitch);

        Assert.That(actualY, Is.EqualTo(expectedY), "luma");
        Assert.That(actualUv, Is.EqualTo(expectedUv), "chroma");
    }

    /// <summary>
    /// Loose canary against catastrophic regressions; the real number lands in the
    /// test log. 4K at 60 fps budgets 16 ms per frame.
    /// </summary>
    [Test]
    public void PerformanceCanary_4K()
    {
#if DEBUG
        Assert.Ignore("Performance is only meaningful in Release builds.");
#endif
        const int width = 3840, height = 2160;
        var bgra = RandomBgra(width, height, seed: 4);
        var nv12 = new byte[width * height * 3 / 2];

        // Warm up
        VCamColorConvert.ConvertBgraToNv12(bgra, width, height, nv12);

        const int iterations = 10;
        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < iterations; i++)
            VCamColorConvert.ConvertBgraToNv12(bgra, width, height, nv12);
        stopwatch.Stop();

        var perFrame = stopwatch.Elapsed.TotalMilliseconds / iterations;
        TestContext.Out.WriteLine($"4K BGRA to NV12: {perFrame:F2} ms per frame");
        Assert.That(perFrame, Is.LessThan(50), "well above any sane conversion time, catches catastrophic regressions only");
    }
}
