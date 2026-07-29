// Smoke test: drives the AOT published media source DLL the same way the
// Windows Frame Server would, without registration or a virtual camera:
// LoadLibrary -> DllGetClassObject -> IClassFactory.CreateInstance(IMFActivate)
// -> IMFActivate.ActivateObject(IMFMediaSourceEx) -> a few source calls.
//
// Two modes for the frame section (protocol version 2):
// - Default: the source tries to create the Global section during activation,
//   which an unprivileged process is denied; activation must stay clean and the
//   source simply stays detached (it would keep retrying the open).
// - VCAM_SECTION_LOCAL=1: the section moves to the session local namespace, so
//   THIS process is allowed to create it. The test then plays the vvvv node:
//   config file before activation, attach to the section the source created,
//   publish a frame and read it back through a consumer mapping.
using System.Runtime.InteropServices;
using VL.Video.VirtualCamera;

internal static unsafe class Program
{
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadLibraryW(string path);
    [DllImport("kernel32", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern nint GetProcAddress(nint module, string name);
    [DllImport("mfplat", ExactSpelling = true)]
    private static extern int MFStartup(uint version, uint flags);

    private static void Check(int hr, string what)
    {
        Console.WriteLine($"{what}: 0x{hr:X8}");
        if (hr != 0) Environment.Exit(1);
    }

    private static int Call(nint pUnk, int slot, nint a, nint b, nint c)
        => ((delegate* unmanaged<nint, nint, nint, nint, int>)(*(nint**)pUnk)[slot])(pUnk, a, b, c);
    private static int Call2(nint pUnk, int slot, nint a, nint b)
        => ((delegate* unmanaged<nint, nint, nint, int>)(*(nint**)pUnk)[slot])(pUnk, a, b);
    private static void Release(nint pUnk)
        => ((delegate* unmanaged<nint, uint>)(*(nint**)pUnk)[2])(pUnk);

    private static int Main(string[] args)
    {
        const uint MF_VERSION = 0x00020070;
        Check(MFStartup(MF_VERSION, 0), "MFStartup");

        // In local section mode play the vvvv node first: the media source only
        // wants the section when a live writer configuration exists at activation
        var localSectionMode = Environment.GetEnvironmentVariable(
            VCamProtocol.LocalSectionEnvironmentVariable) == "1";
        VCamRingBufferWriter? writer = null;
        if (localSectionMode)
        {
            try
            {
                writer = VCamRingBufferWriter.Create(
                    VCamProtocol.DefaultWidth, VCamProtocol.DefaultHeight,
                    VCamProtocol.DefaultFpsNumerator, VCamProtocol.DefaultFpsDenominator);
            }
            catch (IOException e)
            {
                Console.WriteLine($"cannot create the configuration file (0x{e.HResult:X8}), is a virtual camera running?");
                return 1;
            }
            Console.WriteLine($"local section mode, expecting section: {writer.SectionName}");
        }

        // Default expects to be run from the repo root:
        //   dotnet run --project tools\VCamSmokeTest -c Release
        var dllPath = args.Length > 0 ? args[0]
            : Path.GetFullPath(Path.Combine("virtualcam", "VL.Video.VCamSource.dll"));
        Console.WriteLine($"dll: {dllPath}");
        var module = LoadLibraryW(dllPath);
        Console.WriteLine($"LoadLibrary: {(module != 0 ? "ok" : $"FAILED ({Marshal.GetLastWin32Error()})")}");
        if (module == 0) return 1;

        var getClassObject = (delegate* unmanaged<Guid*, Guid*, nint*, int>)GetProcAddress(module, "DllGetClassObject");
        if (getClassObject is null) { Console.WriteLine("GetProcAddress FAILED"); return 1; }

        var clsid = new Guid("3522155e-17e0-4fd6-bf40-98a9dc8e53d1");
        var iidClassFactory = new Guid("00000001-0000-0000-C000-000000000046");
        var iidActivate = new Guid("7FEE9E9A-4A89-47A6-899C-B6A53A70FB67");
        var iidMediaSourceEx = new Guid("3C9B2EB9-86D5-4514-A394-F56664F9F0D8");
        var iidAttributes = new Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3");

        nint factory = 0;
        Check(getClassObject(&clsid, &iidClassFactory, &factory), "DllGetClassObject(IClassFactory)");

        // IClassFactory vtable: 0 QI, 1 AddRef, 2 Release, 3 CreateInstance, 4 LockServer
        nint activate = 0;
        Check(Call(factory, 3, 0, (nint)(&iidActivate), (nint)(&activate)), "IClassFactory.CreateInstance(IMFActivate)");

        // IMFActivate vtable: IUnknown 0..2, IMFAttributes 3..32, ActivateObject 33
        nint source = 0;
        Check(Call2(activate, 33, (nint)(&iidMediaSourceEx), (nint)(&source)), "IMFActivate.ActivateObject(IMFMediaSourceEx)");

        // QI the source for IMFAttributes (multi interface CCW check)
        nint sourceAttributes = 0;
        Check(Call2(source, 0, (nint)(&iidAttributes), (nint)(&sourceAttributes)), "MediaSource.QueryInterface(IMFAttributes)");
        Release(sourceAttributes);

        // IMFMediaSourceEx vtable: IUnknown 0..2, MEG 3..6, GetCharacteristics 7,
        // CreatePresentationDescriptor 8
        uint characteristics = 0;
        Check(((delegate* unmanaged<nint, uint*, int>)(*(nint**)source)[7])(source, &characteristics), "GetCharacteristics");
        Console.WriteLine($"  characteristics: 0x{characteristics:X} (expect 0x1 = MFMEDIASOURCE_IS_LIVE)");

        nint presentationDescriptor = 0;
        Check(((delegate* unmanaged<nint, nint*, int>)(*(nint**)source)[8])(source, &presentationDescriptor), "CreatePresentationDescriptor");

        // IMFPresentationDescriptor: IUnknown 0..2, IMFAttributes 3..32,
        // GetStreamDescriptorCount 33
        uint streamCount = 0;
        Check(((delegate* unmanaged<nint, uint*, int>)(*(nint**)presentationDescriptor)[33])(presentationDescriptor, &streamCount), "GetStreamDescriptorCount");
        Console.WriteLine($"  streams: {streamCount} (expect 1)");

        // The section was created while the source activated; round trip a frame
        if (localSectionMode && !VerifyLocalSection(writer!))
            return 1;

        // IMFMediaSource: Start 9, Stop 10, Pause 11, Shutdown 12
        var pauseResult = ((delegate* unmanaged<nint, int>)(*(nint**)source)[11])(source);
        Console.WriteLine($"MediaSource.Pause: 0x{pauseResult:X8} (expect 0xC00D3E82 = MF_E_INVALID_STATE_TRANSITION)");
        Check(((delegate* unmanaged<nint, int>)(*(nint**)source)[12])(source), "MediaSource.Shutdown");

        Release(presentationDescriptor);
        Release(source);
        Release(activate);
        Release(factory);
        writer?.Dispose();

        Console.WriteLine("SMOKE TEST PASSED");
        return 0;
    }

    /// <summary>
    /// Plays the vvvv node against the section the media source created during
    /// activation: attach as the writer, publish one frame and read it back
    /// through a separate consumer mapping.
    /// </summary>
    private static bool VerifyLocalSection(VCamRingBufferWriter writer)
    {
        var attached = writer.TryAttachSection();
        Console.WriteLine($"writer.TryAttachSection: {(attached ? "ok" : "FAILED (source did not create the section)")}");
        if (!attached)
            return false;

        writer.BeginWriteSlot().Fill(0x5A);
        writer.EndWriteSlot();

        using var consumer = VCamFrameSection.TryOpen(writer.SectionName,
            writer.Width, writer.Height, writable: false);
        if (consumer is null)
        {
            Console.WriteLine("consumer open of the section FAILED");
            return false;
        }
        var frame = new byte[consumer.SlotSizeInBytes];
        if (!consumer.TryReadLatest(frame, out var frameCounter) || frame[0] != 0x5A)
        {
            Console.WriteLine("consumer read of the published frame FAILED");
            return false;
        }
        Console.WriteLine($"section round trip: ok (frame {frameCounter}, generation {consumer.WriterGeneration})");
        return true;
    }
}
