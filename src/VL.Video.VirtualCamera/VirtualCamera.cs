#nullable enable
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Runtime.InteropServices;
using CommunityToolkit.HighPerformance.Buffers;
using Stride.Core.Mathematics;
using VL.Core.Import;
using VL.Lib.Basics.Imaging;
using VL.Lib.Basics.Resources;
using VL.Lib.Basics.Video;
using VL.Video.VirtualCamera.MF;

using Windows.Win32.Foundation;
using Windows.Win32.System.Registry;

using static Windows.Win32.PInvoke;

namespace VL.Video.VirtualCamera
{
    /// <summary>
    /// Shares a video stream as a Windows virtual camera so other apps (OBS,
    /// browsers, the Windows Camera app) can use it as a webcam. Feed it with
    /// TextureToVideoStream (Stride) or SKImageToVideoStream (Skia). Requires
    /// Windows 11 and a one time registration of the camera media source, see the
    /// register.cmd script in the virtualcam folder of this package.
    /// </summary>
    [ProcessNode]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public sealed class VirtualCamera : IDisposable
    {
        private const string StatusStopped = "Stopped";
        private const string StatusRunning = "Running";
        private const long StartRetryIntervalMilliseconds = 5000;
        private const long SectionAttachIntervalMilliseconds = 250;
        private const int E_ACCESSDENIED = unchecked((int)0x80070005);
        private const int ERROR_SHARING_VIOLATION = unchecked((int)0x80070020);
        private const int ERROR_USER_MAPPED_FILE = unchecked((int)0x800704C8);

        private readonly SerialDisposable videoStreamSubscription = new();

        private VideoStream? videoStream;
        private string friendlyName = VCamProtocol.DefaultFriendlyName;
        private Int2 size = new(VCamProtocol.DefaultWidth, VCamProtocol.DefaultHeight);
        private float fps = VCamProtocol.DefaultFpsNumerator;
        private int allocatorSampleCount = VCamProtocol.DefaultAllocatorSampleCount;
        private bool enabled;

        private VCamRingBufferWriter? writer;
        private VirtualCameraHost? camera;
        private IDisposable? mfHandle;
        private readonly object handoffGate = new();
        private (TaskCompletionSource<Unit> tcs, IResourceHandle<VideoFrame> handle)? pendingFrame;
        private AutoResetEvent? frameAvailable;
        private ManualResetEvent? workerStop;
        private Thread? sendThread;
        private MemoryOwner<byte>? copyBuffer;

        private bool running;
        private readonly StartRetryTimer startRetry = new(StartRetryIntervalMilliseconds);
        private volatile string statusText = StatusStopped;

        private readonly ProducerStats producerStats = new();
        private long lastDiagnosticsReport = Environment.TickCount64;
        private string diagnosticsText = "";

        /// <summary>
        /// Updates the virtual camera. Changing the friendly name, size or frame rate
        /// restarts the camera, consuming apps reconnect automatically.
        /// </summary>
        /// <param name="isRunning">True while the virtual camera is up and available to other apps.</param>
        /// <param name="status">Human readable state of the camera, shows registration and startup errors.</param>
        /// <param name="videoStream">The frames to share, as produced by TextureToVideoStream or SKImageToVideoStream.</param>
        /// <param name="friendlyName">Name of the camera as shown to consuming apps.</param>
        /// <param name="size">Output resolution of the camera in pixels. Incoming frames of a different size are scaled and letterboxed. Applied on camera start.</param>
        /// <param name="fps">Advertised frame rate of the camera. Applied on camera start.</param>
        /// <param name="allocatorSampleCount">Depth of the sample allocator the camera stream
        /// hands to the Windows camera pipeline: the number of reusable video sample buffers
        /// that exist for this camera. It caps how many frames the pipeline and its consumers
        /// can hold or request ahead of playback at any moment, so it directly trades latency
        /// against robustness. Small values (2 to 4) keep the end to end latency low because
        /// the pipeline cannot buffer more than that many frames ahead; larger values give
        /// slack for consumers that hold on to samples for longer, for example apps that
        /// process frames asynchronously. If a consumer shows a low or stuttering frame rate
        /// while other apps are fine, its requests may be dropped because all samples are in
        /// flight; raise this value step by step (the ETW trace of the media source logs
        /// dropped requests). Valid range 2 to 16, default 4. Applied when the camera starts,
        /// changing it restarts the camera.</param>
        /// <param name="enabled">Turns the virtual camera on or off. While off the camera is removed from the system.</param>
        /// <param name="diagnostics">Producer side performance counters, refreshed about
        /// once per second: frames arriving from the video stream (in), frames written
        /// into the shared frame section (written), frames replaced by newer ones or
        /// dropped while waiting for the section (dropped), time the pushing thread
        /// spent inside the handoff (block avg/max, high values mean the camera slows
        /// the render loop down), duration of the section writes (write avg/max, plain
        /// memory copies that point at memory pressure when high) and whether source
        /// frames were contiguous (c) or needed a flattening copy (f).</param>
        public void Update(
            out bool isRunning,
            out string status,
            [Pin(Visibility = VL.Model.PinVisibility.Optional)] out string diagnostics,
            VideoStream? videoStream,
            [DefaultValue(VCamProtocol.DefaultFriendlyName)] string friendlyName,
            [DefaultValue(typeof(Int2), "1920, 1080")] Int2 size,
            float fps = 60f,
            [Pin(Visibility = VL.Model.PinVisibility.Optional)] int allocatorSampleCount = VCamProtocol.DefaultAllocatorSampleCount,
            bool enabled = true)
        {
            if (string.IsNullOrWhiteSpace(friendlyName))
                friendlyName = VCamProtocol.DefaultFriendlyName;
            size.X = Math.Clamp(size.X & ~1, 2, VCamProtocol.MaxDimension);
            size.Y = Math.Clamp(size.Y & ~1, 2, VCamProtocol.MaxDimension);
            allocatorSampleCount = Math.Clamp(allocatorSampleCount,
                VCamProtocol.MinAllocatorSampleCount, VCamProtocol.MaxAllocatorSampleCount);

            if (friendlyName != this.friendlyName || size != this.size || fps != this.fps ||
                allocatorSampleCount != this.allocatorSampleCount)
            {
                this.friendlyName = friendlyName;
                this.size = size;
                this.fps = fps;
                this.allocatorSampleCount = allocatorSampleCount;
                TearDown();
            }

            if (enabled != this.enabled)
            {
                this.enabled = enabled;
                if (!enabled)
                {
                    TearDown();
                    statusText = StatusStopped;
                }
            }

            if (this.enabled && !running && startRetry.ShouldAttempt(Environment.TickCount64))
            {
                TryStart();
            }

            if (!ReferenceEquals(videoStream, this.videoStream))
            {
                this.videoStream = videoStream;
                videoStreamSubscription.Disposable = videoStream?.Frames
                    .SelectMany(f => SendAsync(f))
                    .Subscribe(
                        onNext: _ => { },
                        onError: e => statusText = $"Video stream error: {e.Message}");
            }

            // Keep the media source showing the last frame while this process is alive,
            // also when the video stream currently delivers no new frames
            writer?.Heartbeat();

            var now = Environment.TickCount64;
            var elapsed = now - lastDiagnosticsReport;
            if (elapsed >= 1000)
            {
                lastDiagnosticsReport = now;
                diagnosticsText = producerStats.ConsumeReport(elapsed / 1000.0);
            }

            isRunning = running;
            status = statusText;
            diagnostics = diagnosticsText;
        }

        private void TryStart()
        {
            startRetry.MarkAttempt(Environment.TickCount64);

            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                statusText = "Virtual camera requires Windows 11.";
                return;
            }

            if (!TryGetRegisteredServerPath(out var serverPath))
            {
                statusText = "Media source not registered. Run virtualcam\\register.cmd as administrator.";
                return;
            }
            if (!File.Exists(serverPath))
            {
                statusText = $"Registered media source DLL not found at {serverPath}. Re-run virtualcam\\register.cmd as administrator.";
                return;
            }

            try
            {
                // The header must be complete before the camera starts, the media
                // source reads size and frame rate from it on activation
                var (fpsNumerator, fpsDenominator) = ToRational(fps);
                writer = VCamRingBufferWriter.Create(size.X, size.Y, fpsNumerator, fpsDenominator,
                    allocatorSampleCount: allocatorSampleCount);
            }
            catch (IOException e) when (e.HResult == ERROR_USER_MAPPED_FILE)
            {
                // Only possible once, on the upgrade from protocol version 1: readers
                // of the old (larger) file still hold mappings that block shrinking
                // it. They release once they notice the stale heartbeat, the regular
                // retry then succeeds. Version 2 files are never resized.
                statusText = "Waiting for apps to release the previous frame buffer, retrying...";
                return;
            }
            catch (IOException e) when (e.HResult == ERROR_SHARING_VIOLATION)
            {
                statusText = "Virtual camera frame buffer is in use by another instance.";
                return;
            }
            catch (Exception e)
            {
                statusText = $"Failed to create the frame buffer: {e.Message}";
                return;
            }

            try
            {
                mfHandle = MediaFoundation.Use();
                camera = VirtualCameraHost.Create(friendlyName);
            }
            // Marshal maps E_ACCESSDENIED to UnauthorizedAccessException, so match on
            // the HResult rather than the exception type
            catch (Exception e) when (e.HResult == E_ACCESSDENIED)
            {
                CleanUpAfterFailedStart();
                statusText = "Access denied starting the virtual camera. The media source DLL must be readable by the Frame Server service, re-run virtualcam\\register.cmd (it installs to ProgramData).";
                return;
            }
            catch (Exception e)
            {
                CleanUpAfterFailedStart();
                statusText = $"Failed to start the virtual camera: {e.Message}";
                return;
            }

            DrainPendingFrame();
            frameAvailable = new AutoResetEvent(false);
            workerStop = new ManualResetEvent(false);
            sendThread = new Thread(() => RunSendLoop(writer!))
            {
                IsBackground = true,
                Name = "VirtualCamera ring writer",
            };
            sendThread.Start();
            running = true;
            statusText = StatusRunning;
        }

        private void CleanUpAfterFailedStart()
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                camera?.Dispose();
            camera = null;
            mfHandle?.Dispose();
            mfHandle = null;
            writer?.Dispose();
            writer = null;
        }

        private void TearDown()
        {
            if (sendThread is not null)
            {
                workerStop?.Set();
                if (!sendThread.Join(TimeSpan.FromSeconds(2)))
                    statusText = "Ring writer thread did not stop in time.";
                sendThread = null;
            }
            DrainPendingFrame();
            frameAvailable?.Dispose();
            frameAvailable = null;
            workerStop?.Dispose();
            workerStop = null;

            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
                camera?.Dispose();
            camera = null;
            mfHandle?.Dispose();
            mfHandle = null;
            // The configuration file stays on disk. The media source detects the
            // missing heartbeat, shows black and releases its mappings; the frame
            // section survives while consumers hold it and the next writer
            // sanitizes it on attach
            writer?.Dispose();
            writer = null;

            running = false;
            startRetry.Reset();
        }

        /// <summary>
        /// Hands a frame to the writer worker without ever blocking the pushing
        /// thread (the upstream ToVideoStream node pushes on the render thread, so
        /// any blocking here would slow the whole app down). Latest wins: when the
        /// worker has not picked up the previous frame yet, that frame is dropped
        /// and replaced by the newer one.
        /// </summary>
        private Task<Unit> SendAsync(IResourceProvider<VideoFrame> provider)
        {
            producerStats.OnReceived();
            var stop = workerStop;
            var available = frameAvailable;
            if (stop is null || available is null)
                return Task.FromResult(Unit.Default);

            var handle = provider?.GetHandle();
            if (handle?.Resource is null)
            {
                handle?.Dispose();
                return Task.FromResult(Unit.Default);
            }

            var started = Stopwatch.GetTimestamp();
            var tcs = new TaskCompletionSource<Unit>();
            lock (handoffGate)
            {
                if (pendingFrame is { } stale)
                {
                    stale.handle.Dispose();
                    stale.tcs.SetResult(default);
                    producerStats.OnDropped();
                }
                pendingFrame = (tcs, handle);
            }
            try
            {
                available.Set();
            }
            catch (ObjectDisposedException)
            {
                // Teardown raced us; the pending frame is drained there or on the
                // next start
            }
            producerStats.OnHandoff(ElapsedMilliseconds(started));
            return tcs.Task;
        }

        private static double ElapsedMilliseconds(long startedTimestamp)
            => (Stopwatch.GetTimestamp() - startedTimestamp) * 1000.0 / Stopwatch.Frequency;

        private void DrainPendingFrame()
        {
            lock (handoffGate)
            {
                if (pendingFrame is { } stale)
                {
                    stale.handle.Dispose();
                    stale.tcs.SetResult(default);
                    pendingFrame = null;
                }
            }
        }

        private void RunSendLoop(VCamRingBufferWriter writer)
        {
            var handles = new WaitHandle[] { workerStop!, frameAvailable! };
            long lastSectionAttempt = 0;
            while (WaitHandle.WaitAny(handles) == 1)
            {
                (TaskCompletionSource<Unit> tcs, IResourceHandle<VideoFrame> handle)? item;
                lock (handoffGate)
                {
                    item = pendingFrame;
                    pendingFrame = null;
                }
                if (item is null)
                    continue;

                var (tcs, handle) = item.Value;
                try
                {
                    // The frame section is created by the media source when the
                    // camera pipeline activates it, moments after Start. Until the
                    // attach succeeds frames are dropped (counted), never blocked on
                    if (!writer.SectionAttached)
                    {
                        var now = Environment.TickCount64;
                        if (now - lastSectionAttempt >= SectionAttachIntervalMilliseconds)
                        {
                            lastSectionAttempt = now;
                            if (writer.TryAttachSection())
                                statusText = StatusRunning;
                        }
                        if (!writer.SectionAttached)
                        {
                            producerStats.OnDropped();
                            statusText = "Waiting for the camera service to create the frame section, retrying...";
                            continue;
                        }
                    }

                    var frame = handle.Resource;
                    if (frame is not null)
                        WriteFrame(frame, writer);
                }
                catch (Exception e)
                {
                    statusText = $"Failed to write a frame: {e.Message}";
                }
                finally
                {
                    handle.Dispose();
                    tcs.SetResult(default);
                }
            }
        }

        private void WriteFrame(VideoFrame frame, VCamRingBufferWriter writer)
        {
            bool swapRedBlue;
            switch (frame.PixelFormat)
            {
                case PixelFormat.B8G8R8A8:
                case PixelFormat.B8G8R8X8:
                    swapRedBlue = false;
                    break;
                case PixelFormat.R8G8B8A8:
                case PixelFormat.R8G8B8X8:
                    swapRedBlue = true;
                    break;
                default:
                    statusText = $"Unsupported pixel format {frame.PixelFormat}, expected an 8 bit BGRA or RGBA frame.";
                    return;
            }

            var started = Stopwatch.GetTimestamp();
            var contiguousSource = frame.TryGetMemory(out var memory);
            if (!contiguousSource)
            {
                // Not contiguous (row pitch) or not CPU backed, flatten into a reusable buffer
                var length = frame.LengthInBytes;
                if (copyBuffer is null || copyBuffer.Length < length)
                {
                    copyBuffer?.Dispose();
                    copyBuffer = MemoryOwner<byte>.Allocate(length);
                }
                // Synchronous wait is fine, this runs on the dedicated writer thread
                frame.CopyToAsync(copyBuffer.Memory).GetAwaiter().GetResult();
                memory = copyBuffer.Memory[..length];
            }

            WriteToSlot(memory, frame.Width, frame.Height, swapRedBlue, writer);
            producerStats.OnWritten(ElapsedMilliseconds(started), contiguousSource);
            statusText = StatusRunning;
        }

        // Separate synchronous method because spans cannot cross awaits
        private static void WriteToSlot(ReadOnlyMemory<byte> memory, int width, int height,
            bool swapRedBlue, VCamRingBufferWriter writer)
        {
            var destination = writer.BeginWriteSlot();
            try
            {
                CopyPixels(memory.Span, width, height, swapRedBlue,
                    writer.Width, writer.Height, destination);
            }
            finally
            {
                writer.EndWriteSlot();
            }
        }

        /// <summary>
        /// Copies the source frame into the camera sized destination. Fast path is a
        /// straight copy, otherwise the image is scaled with nearest neighbor
        /// sampling, letterboxed with black bars and swizzled to BGRA as needed.
        /// </summary>
        private static void CopyPixels(ReadOnlySpan<byte> source, int sourceWidth, int sourceHeight,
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

        private static (int numerator, int denominator) ToRational(float fps)
        {
            if (fps <= 0)
                return (VCamProtocol.DefaultFpsNumerator, VCamProtocol.DefaultFpsDenominator);

            var numerator = (int)Math.Round(fps * 1000);
            var denominator = 1000;
            var divisor = (int)System.Numerics.BigInteger.GreatestCommonDivisor(numerator, denominator);
            return (numerator / divisor, denominator / divisor);
        }

        /// <summary>
        /// Reads the InprocServer32 path of the registered media source CLSID from
        /// HKLM, returns false when the CLSID is not registered.
        /// </summary>
        [System.Runtime.Versioning.SupportedOSPlatform("windows6.0.6000")]
        private static unsafe bool TryGetRegisteredServerPath(out string serverPath)
        {
            serverPath = string.Empty;
            var subKey = $"SOFTWARE\\Classes\\CLSID\\{{{VCamProtocol.SourceClsid}}}\\InprocServer32";
            fixed (char* subKeyPointer = subKey)
            {
                uint byteCount = 0;
                var error = RegGetValue(HKEY.HKEY_LOCAL_MACHINE, subKeyPointer, default(PCWSTR),
                    REG_ROUTINE_FLAGS.RRF_RT_REG_SZ, null, null, &byteCount);
                if (error != WIN32_ERROR.ERROR_SUCCESS || byteCount <= sizeof(char))
                    return false;

                var buffer = new char[byteCount / sizeof(char)];
                fixed (char* bufferPointer = buffer)
                {
                    error = RegGetValue(HKEY.HKEY_LOCAL_MACHINE, subKeyPointer, default(PCWSTR),
                        REG_ROUTINE_FLAGS.RRF_RT_REG_SZ, null, bufferPointer, &byteCount);
                    if (error != WIN32_ERROR.ERROR_SUCCESS)
                        return false;
                    serverPath = new string(bufferPointer);
                    return serverPath.Length > 0;
                }
            }
        }

        public void Dispose()
        {
            videoStreamSubscription.Dispose();
            TearDown();
            copyBuffer?.Dispose();
            copyBuffer = null;
        }
    }
}
#nullable restore
