using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace GlintBox.RemoteHost.Capture;

public sealed class WgcCaptureSource : IDisposable
{
    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IidGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IidDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IidD3D11Texture2D = typeof(ID3D11Texture2D).GUID;

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(IntPtr window, ref Guid iid, out IntPtr result);

        [PreserveSig]
        int CreateForMonitor(IntPtr monitor, ref Guid iid, out IntPtr result);
    }

    [ComImport]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig]
        int GetInterface(ref Guid iid, out IntPtr p);
    }

    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice", SetLastError = false)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    private readonly object _lock = new();
    private readonly object _emitLock = new();
    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private IDirect3DDevice? _winrtDevice;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;
    private ID3D11Texture2D? _stagingTexture;
    private int _stagingWidth;
    private int _stagingHeight;
    private byte[]? _frameBuffer;
    private byte[]? _emitBuffer;

    private SizeInt32 _lastSize;
    private long _lastFrameHash;
    private long _lastSentTicks;
    private long _lastChangeTicks;
    private long _activeInputUntilTicks;
    private bool _forceNextFrame;
    private int _maxFps = 30;
    private bool _disposed;

    public int MaxFps
    {
        get => _maxFps;
        set => _maxFps = Math.Clamp(value, 1, 60);
    }

    public event Action<byte[], int, int, long>? FrameCaptured;
    public event Action? TargetClosed;

    public void Start(DisplayTargetEnumerator.ResolvedTarget target)
    {
        lock (_lock)
        {
            StopInternal();
            EnsureD3DDevice();

            _item = CreateCaptureItem(target);
            _item.Closed += OnItemClosed;
            _lastSize = _item.Size;
            _lastFrameHash = 0;
            _lastSentTicks = 0;
            _lastChangeTicks = Environment.TickCount64;
            _forceNextFrame = true;

            _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                _winrtDevice!,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                _lastSize);
            _framePool.FrameArrived += OnFrameArrived;

            _session = _framePool.CreateCaptureSession(_item);
            try { _session.IsCursorCaptureEnabled = true; } catch { }
            try { _session.IsBorderRequired = false; } catch { }
            _session.StartCapture();
        }
    }

    public void RequestImmediateFrame()
    {
        _forceNextFrame = true;
    }

    public void NotifyUserInput()
    {
        Volatile.Write(ref _activeInputUntilTicks, Environment.TickCount64 + 800L);
    }

    public void Stop()
    {
        lock (_lock)
        {
            StopInternal();
        }
    }

    private void StopInternal()
    {
        if (_item is not null)
        {
            _item.Closed -= OnItemClosed;
            _item = null;
        }
        if (_session is not null)
        {
            try { _session.Dispose(); } catch { }
            _session = null;
        }
        if (_framePool is not null)
        {
            _framePool.FrameArrived -= OnFrameArrived;
            try { _framePool.Dispose(); } catch { }
            _framePool = null;
        }
        if (_stagingTexture is not null)
        {
            try { _stagingTexture.Dispose(); } catch { }
            _stagingTexture = null;
            _stagingWidth = 0;
            _stagingHeight = 0;
        }
    }

    private void OnItemClosed(GraphicsCaptureItem sender, object args)
    {
        try
        {
            Stop();
            TargetClosed?.Invoke();
        }
        catch
        {
        }
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        byte[]? copyOut = null;
        int w = 0, h = 0;
        long timestampMs = Environment.TickCount64;

        try
        {
            lock (_lock)
            {
                if (_disposed || _framePool is null || _d3dDevice is null || _d3dContext is null) return;

                using var frame = sender.TryGetNextFrame();
                if (frame is null) return;

                var contentSize = frame.ContentSize;
                if (contentSize.Width <= 0 || contentSize.Height <= 0) return;

                if (contentSize.Width != _lastSize.Width || contentSize.Height != _lastSize.Height)
                {
                    _lastSize = contentSize;
                    _framePool.Recreate(
                        _winrtDevice!,
                        DirectXPixelFormat.B8G8R8A8UIntNormalized,
                        2,
                        _lastSize);
                    _forceNextFrame = true;
                }

                // Throttle to MaxFps before touching GPU staging
                var minIntervalMs = Math.Max(14L, 1000L / Math.Max(1, _maxFps));
                if (!_forceNextFrame && timestampMs - _lastSentTicks < minIntervalMs)
                {
                    return;
                }

                using var tex = ExtractTextureFromSurface(frame.Surface);
                if (tex is null) return;

                var desc = tex.Description;
                w = (int)desc.Width;
                h = (int)desc.Height;
                if (w <= 0 || h <= 0) return;

                EnsureStagingTexture(w, h);
                _d3dContext.CopyResource(_stagingTexture!, tex);

                var hr = _d3dContext.Map(_stagingTexture!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mapped);
                if (hr.Failure) return;

                try
                {
                    var rowBytes = w * 4;
                    var totalBytes = rowBytes * h;
                    if (_frameBuffer is null || _frameBuffer.Length != totalBytes)
                    {
                        _frameBuffer = new byte[totalBytes];
                    }

                    unsafe
                    {
                        var srcBase = (byte*)mapped.DataPointer;
                        var pitch = (int)mapped.RowPitch;
                        fixed (byte* dstBase = _frameBuffer)
                        {
                            for (var row = 0; row < h; row++)
                            {
                                Buffer.MemoryCopy(srcBase + (long)row * pitch, dstBase + (long)row * rowBytes, rowBytes, rowBytes);
                            }
                        }
                    }
                }
                finally
                {
                    _d3dContext.Unmap(_stagingTexture!, 0);
                }

                var hash = ComputeFastFrameHash(_frameBuffer!, w, h);
                var changed = hash != _lastFrameHash;
                if (changed)
                {
                    _lastFrameHash = hash;
                    _lastChangeTicks = timestampMs;
                }

                // Avoid aggressive idle skipping right after user input; settle to ~2fps when truly static.
                var inActiveWindow = timestampMs < Volatile.Read(ref _activeInputUntilTicks) || (timestampMs - _lastChangeTicks < 600);
                if (!_forceNextFrame && !changed && !inActiveWindow)
                {
                    if (timestampMs - _lastSentTicks < 500)
                    {
                        return;
                    }
                }

                _forceNextFrame = false;
                _lastSentTicks = timestampMs;
                lock (_emitLock)
                {
                    if (_emitBuffer is null || _emitBuffer.Length != _frameBuffer!.Length)
                    {
                        _emitBuffer = new byte[_frameBuffer!.Length];
                    }
                    Buffer.BlockCopy(_frameBuffer!, 0, _emitBuffer, 0, _frameBuffer!.Length);
                    copyOut = _emitBuffer;
                }
            }

            if (copyOut is not null)
            {
                lock (_emitLock)
                {
                    FrameCaptured?.Invoke(copyOut, w, h, timestampMs);
                }
            }
        }
        catch
        {
        }
    }

    private void EnsureD3DDevice()
    {
        if (_d3dDevice is not null && _winrtDevice is not null) return;

        FeatureLevel[] levels = { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 };
        var res = D3D11.D3D11CreateDevice(
            (IDXGIAdapter?)null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            levels,
            out _d3dDevice,
            out _,
            out _d3dContext);

        if (res.Failure || _d3dDevice is null || _d3dContext is null)
        {
            // Fallback to WARP software rasterizer on headless/nested VM
            res = D3D11.D3D11CreateDevice(
                (IDXGIAdapter?)null,
                DriverType.Warp,
                DeviceCreationFlags.BgraSupport,
                levels,
                out _d3dDevice,
                out _,
                out _d3dContext);
            res.CheckError();
        }

        using var dxgiDevice = _d3dDevice!.QueryInterface<IDXGIDevice>();
        var hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var graphicsDevicePtr);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            _winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(graphicsDevicePtr);
        }
        finally
        {
            Marshal.Release(graphicsDevicePtr);
        }
    }

    private void EnsureStagingTexture(int w, int h)
    {
        if (_stagingTexture is not null && _stagingWidth == w && _stagingHeight == h) return;
        _stagingTexture?.Dispose();
        var desc = new Texture2DDescription(
            Format.B8G8R8A8_UNorm,
            (uint)w,
            (uint)h,
            1,
            1,
            BindFlags.None,
            ResourceUsage.Staging,
            CpuAccessFlags.Read,
            1,
            0,
            ResourceOptionFlags.None);
        _stagingTexture = _d3dDevice!.CreateTexture2D(desc);
        _stagingWidth = w;
        _stagingHeight = h;
    }

    private static GraphicsCaptureItem CreateCaptureItem(DisplayTargetEnumerator.ResolvedTarget target)
    {
        var interopFactory = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        var iid = IidGraphicsCaptureItem;
        IntPtr itemPtr;
        int hr;
        if (target.WindowHandle != IntPtr.Zero)
        {
            hr = interopFactory.CreateForWindow(target.WindowHandle, ref iid, out itemPtr);
        }
        else
        {
            hr = interopFactory.CreateForMonitor(target.MonitorHandle, ref iid, out itemPtr);
        }
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            return MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemPtr);
        }
        finally
        {
            Marshal.Release(itemPtr);
        }
    }

    private static ID3D11Texture2D? ExtractTextureFromSurface(IDirect3DSurface surface)
    {
        var access = surface.As<IDirect3DDxgiInterfaceAccess>();
        var iid = IidD3D11Texture2D;
        var hr = access.GetInterface(ref iid, out var ptr);
        if (hr < 0 || ptr == IntPtr.Zero) return null;
        return new ID3D11Texture2D(ptr);
    }

    private static unsafe long ComputeFastFrameHash(byte[] bgra, int width, int height)
    {
        unchecked
        {
            ulong hash = 14695981039346656037UL;
            var stride = width * 4;
            var rowStep = Math.Max(1, height / 64);
            var colStep = Math.Max(4, (width / 64) * 4);
            fixed (byte* p = bgra)
            {
                for (var y = 0; y < height; y += rowStep)
                {
                    var rowPtr = p + (long)y * stride;
                    for (var x = 0; x + 3 < stride; x += colStep)
                    {
                        hash ^= *(uint*)(rowPtr + x);
                        hash *= 1099511628211UL;
                    }
                }
            }
            return (long)hash;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            StopInternal();
            _winrtDevice = null;
            _d3dContext?.Dispose();
            _d3dContext = null;
            _d3dDevice?.Dispose();
            _d3dDevice = null;
        }
    }
}
