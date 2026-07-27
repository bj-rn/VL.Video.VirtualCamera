# VL.Video.VirtualCamera

A Windows 11 virtual camera for [vvvv gamma](https://vvvv.org): share any Stride
texture or Skia image as a webcam that other apps (OBS, browsers, the
Windows Camera app) can select as a video source.

The package provides a single `VirtualCamera [Video]` node. It consumes a
`VideoStream`, which means both graphics backends work out of the box through
the conversion nodes that ship with vvvv:

```
Stride:  Texture -> TextureToVideoStream [Stride.Video] -> VirtualCamera [Video]
Skia:    SKImage -> SKImageToVideoStream [Graphics.Skia.Video] -> VirtualCamera [Video]
```

## Requirements

- Windows 11 (build 22000 or newer). The underlying `MFCreateVirtualCamera` API
  does not exist on Windows 10, the node reports this on its Status pin.
- vvvv gamma 7.4 (VL.Core 2025.7.4)
- One time registration of the camera media source with administrator rights,
  see Installation.

## Installation

1. Install the package (nuget: `VL.Video.VirtualCamera`) or clone this
   repository into a folder that vvvv scans for packages.
2. Open the `virtualcam` folder inside the package.
3. Right click `register.cmd` and select "Run as administrator".

The script copies the media source DLL (`VL.Video.VCamSource.dll`) to
`%ProgramData%\vvvv\VirtualCamera` and registers it with regsvr32. The copy is
required because Windows loads the DLL into its Frame Server service, which
runs as Local Service and cannot read files inside a user profile.

To remove the camera from the system run `virtualcam\unregister.cmd` as
administrator.

## Quick start

Open the help patch `HowTo Share a texture as virtual camera` from vvvv's help
browser, connect a texture and check the Windows Camera app. The minimal patch
is:

1. Create a `TextureToVideoStream [Stride.Video]` node and connect your texture.
2. Create a `VirtualCamera [Video]` node and connect the video stream.
3. `Is Running` turns true and the camera named "vvvv Virtual Camera" appears in
   consuming apps.

## Node reference

`VirtualCamera [Video]`

| Pin | Type | Default | Description |
|---|---|---|---|
| Video Stream | VideoStream | | The frames to share, as produced by TextureToVideoStream or SKImageToVideoStream. |
| Friendly Name | String | vvvv Virtual Camera | Name of the camera as shown to consuming apps. |
| Size | Int2 | 1920, 1080 | Output resolution of the camera. Incoming frames of a different size are scaled and letterboxed with black bars. Applied on camera start. |
| Fps | Float32 | 60 | Advertised frame rate. Applied on camera start. |
| Allocator Sample Count (optional) | Int32 | 4 | Depth of the sample allocator the camera stream hands to the Windows camera pipeline. Caps how many frames the pipeline and its consumers can hold or request ahead of playback, trading latency (small values) against robustness for consumers that hold on to samples (larger values). Range 2 to 16. Applied on camera start. |
| Enabled | Boolean | True | Turns the camera on or off. While off the camera is removed from the system. |
| Is Running | Boolean | | True while the camera is up and available to other apps. |
| Status | String | | Human readable state, shows registration and startup errors with instructions. |

Changing Size, Fps or Friendly Name restarts the camera; consuming apps
reconnect automatically. Supported input pixel formats are the 8 bit BGRA and
RGBA variants, which is what the ToVideoStream nodes produce for regular 8 bit
textures and images.

## How it works

A Windows virtual camera has two halves:

1. The **control side** runs inside vvvv: the `VirtualCamera` node calls
   `MFCreateVirtualCamera` and writes every incoming frame into a shared memory
   ring buffer backed by a file under `%ProgramData%\vvvv\VirtualCamera`.
2. The **media source** is a COM DLL registered under a fixed CLSID. Windows'
   Frame Server service and every consuming app load this DLL into their own
   processes and pull frames from it. The DLL reads the newest frame from the
   shared ring buffer, converts it to the negotiated format (RGB32 or NV12) and
   hands it to the pipeline.

The ring buffer uses a per slot sequence counter (seqlock) so readers detect
torn reads without any cross process locks. A writer heartbeat tells the media
source when the vvvv process is gone, in which case it serves black frames
until the producer returns. The media source is published with NativeAOT, so it
is a single self contained native DLL that does not load the .NET runtime into
the Frame Server or consuming apps. NV12 output is produced in BT.601 limited
range, the interpretation every consumer applies to NV12 without explicit range
metadata and what hardware webcams deliver.

## Troubleshooting

All startup problems surface on the node's Status pin with instructions. The
most common ones:

- **"Media source not registered"**: run `virtualcam\register.cmd` as
  administrator.
- **"Access denied starting the virtual camera"**: the registered DLL is not
  readable by the Frame Server service. Re-run `register.cmd`, it installs the
  DLL to ProgramData with read access for Everyone.
- **"Virtual camera frame buffer is in use by another instance"**: another vvvv
  instance already runs a virtual camera. Only one camera instance is supported.
- **"Virtual camera requires Windows 11"**: the API is not available on this
  Windows version.
- **Camera shows black in the consuming app**: the patch is stopped, Enabled is
  false, or no frames arrive on the Video Stream pin. Also check that the
  upstream ToVideoStream node receives a texture.
- **Camera lingers after a vvvv crash**: the camera is created with session
  lifetime. After a crash it may stay listed (serving black) until you log off
  or start and stop the node again.

For live tracing of the media source inside the Frame Server see
`virtualcam/README.md` (ETW provider for WpfTraceSpy).

## Development

The repository follows the layout of other VL packages:

```
VL.Video.VirtualCamera.vl        minimal document that references and forwards the assembly
src/
  VL.Video.VirtualCamera.sln     solution with all three projects
  VL.Video.VirtualCamera/        the vvvv facing assembly (VirtualCamera node), builds to lib/net8.0
  VL.Video.VCamSource/           the media source COM DLL (NativeAOT, no VL dependency)
  VL.Video.VirtualCamera.Tests/  NUnit tests, see Testing
  shared/                        ring buffer protocol, compiled into both assemblies and the tests
virtualcam/                      registration scripts, the published media source DLL lands here
help/                            help patches
deployment/                      nuspec for publishing
```

Build everything (both assemblies and the tests):

```
dotnet build src\VL.Video.VirtualCamera.sln
```

Publish the media source DLL (requires the Visual Studio C++ build tools and a
Windows 11 SDK for the NativeAOT linker):

```
publish-vcamsource.cmd
```

For the dev loop, launch vvvv with the repo's parent folder as package
repository (see `.vscode/launch.json`):

```
vvvv.exe --package-repositories D:\_dev\_vl-libs -o VL.Video.VirtualCamera.vl
```

The interop follows the conventions of VL.Video in VL.StandardLibs: Win32 and
Media Foundation calls go through CsWin32 (`NativeMethods.txt`), the COM server
side of the media source uses .NET 8 source generated COM
(`GeneratedComInterface` / `GeneratedComClass`), which works under NativeAOT.

## Testing

```
dotnet test src\VL.Video.VirtualCamera.Tests
```

Two groups of tests, both run on Windows 10 or 11 without registering anything:

1. **RingBufferTests**: unit tests of the shared memory protocol, including a
   torn read hammer test for the seqlock.
2. **PackageTests**: headless compile checks via VL.TestFramework. The main
   document and every help patch are compiled against a real vvvv installation
   (default `D:\vvvv\vvvv_gamma_7.4-win-x64`, override with the `VVVV_DIR`
   environment variable). This validates the node import, all pin names and the
   help patch wiring without opening the editor.

After publishing the media source DLL there is an additional in process smoke
test that drives it exactly like the Frame Server would (DllGetClassObject,
class factory, activation, presentation descriptor), without registration and
on any Windows version:

```
dotnet run --project tools\VCamSmokeTest -c Release
```

End to end verification (camera visible in apps) requires a Windows 11 machine:
register, open the help patch, then check the feed in the Windows Camera app,
OBS and a browser. To unload the media source DLL between iterations restart
the "Windows Camera Frame Server" service.

## Credits

The media source is a port of Simon Mourier's
[VCamNetSample](https://github.com/smourier/VCamNetSample), a .NET
implementation of a Windows 11 virtual camera. Its AOT variant also showed the
way for hosting source generated COM under NativeAOT.

## License

MIT, see [LICENSE](LICENSE).
