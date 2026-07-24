# Virtual camera registration

The virtual camera consists of two parts: the `VirtualCamera` node running inside
vvvv and a media source COM DLL (`VL.Video.VCamSource.dll`) that Windows loads
into its Frame Server service and into every app that uses the camera. The DLL
must be registered once per machine.

## Requirements

- Windows 11 (the `MFCreateVirtualCamera` API does not exist on Windows 10)
- Administrator rights for registration

## Register

1. Right click `register.cmd` and select "Run as administrator".
2. The script copies the DLL to `%ProgramData%\vvvv\VirtualCamera`, grants read
   access to Everyone and registers it with regsvr32.

The copy to ProgramData is required: the Frame Server runs as Local Service and
cannot read files inside your user profile. A DLL registered from a user folder
makes the camera fail to start with Access Denied.

## Unregister

Run `unregister.cmd` as administrator.

## Troubleshooting

- "Media source not registered" on the node's Status pin: run `register.cmd` as
  administrator.
- "Access denied starting the virtual camera": the registered DLL is not
  readable by the Frame Server. Re-run `register.cmd` so the DLL lands in
  ProgramData with the correct permissions.
- Camera shows black: the vvvv patch is not running, not enabled, or no frames
  arrive on the Video Stream pin. The camera serves black frames whenever the
  producing process is gone.
- Live tracing: the media source writes ETW string events under the provider
  GUID `dbf3c3f5-dde5-49ae-8823-f494bb338d28`. View them with WpfTraceSpy
  (https://github.com/smourier/TraceSpy) using an ETW provider with that GUID.
  To unload the DLL between tests restart the "Windows Camera Frame Server"
  service.
