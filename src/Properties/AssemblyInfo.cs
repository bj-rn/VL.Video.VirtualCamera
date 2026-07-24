using VL.Core.Import;

// Only the VirtualCamera class is exposed as a node, everything else in this
// assembly is an implementation detail of the shared frame buffer or the
// Media Foundation interop.
[assembly: ImportType(typeof(VL.Video.VirtualCamera.VirtualCamera), Category = "Video")]
