using NUnit.Framework;
using VL.TestFramework;

namespace VL.Video.VirtualCamera.Tests;

/// <summary>
/// Headless compile checks via VL.TestFramework: the main document and every help
/// patch must compile without errors.
/// PreCompilePackages MUST stay true: without it the VL compiler never loads the
/// runtime assemblies of referenced packages and computing imported pin defaults
/// can crash, see the equivalent note in VL.Stride.BepuPhysics.
/// </summary>
[TestFixture]
public class PackageTests
{
    private TestEnvironment? _env;

    private static string RepoRoot => Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", ".."));
    private static string PackageDir => RepoRoot;

    // The vvvv installation this library targets; override with the VVVV_DIR environment variable.
    private static string VvvvDir =>
        Environment.GetEnvironmentVariable("VVVV_DIR") ?? @"D:\vvvv\vvvv_gamma_8.0-0439";

    [OneTimeSetUp]
    public void Setup()
    {
        // Per VL.TestFramework docs: entryAssembly is the path to vvvv.exe,
        // vvvv's own standard libraries are then included automatically.
        // Search paths act like vvvv's --package-repositories directories.
        var searchPaths = new List<string>
        {
            Path.GetDirectoryName(RepoRoot)!, // D:\_dev\_vl-libs (contains this package)
        };

        _env = TestEnvironmentLoader.Load(Path.Combine(VvvvDir, "vvvv.exe"), searchPaths, preCompilePackages: true);
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        _env?.Dispose();
        _env = null;
    }

    // Load the main document first. After a help patch loads it as a package,
    // VL.TestFramework 8.0 cannot load it as a plain document.
    [Test, Order(1)]
    public async Task MainDocumentCompiles()
    {
        await _env!.LoadAndTestAsync(Path.Combine(PackageDir, "VL.Video.VirtualCamera.vl"));
    }

    [TestCaseSource(nameof(HelpPatches)), Order(2)]
    public async Task HelpPatchCompiles(string path)
    {
        await _env!.LoadAndTestAsync(path);
    }

    public static IEnumerable<string> HelpPatches()
    {
        var helpDir = Path.Combine(PackageDir, "help");
        if (!Directory.Exists(helpDir))
            yield break;
        foreach (var file in Directory.EnumerateFiles(helpDir, "*.vl", SearchOption.AllDirectories))
            yield return file;
    }
}
