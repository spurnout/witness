using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using GoatShot.App.Models;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Forms = System.Windows.Forms;

namespace GoatShot.App.Services;

public sealed class WindowsGraphicsCaptureFrameSource : IDisposable
{
    private static readonly FeatureLevel[] PreferredFeatureLevels =
    [
        FeatureLevel.Level_11_1,
        FeatureLevel.Level_11_0,
        FeatureLevel.Level_10_1,
        FeatureLevel.Level_10_0
    ];

    private readonly CaptureBounds _itemBounds;
    private readonly CaptureBounds _bounds;
    private readonly CaptureKind _kind;
    private readonly CaptureSource _source;
    private readonly string _sourceName;
    private readonly D3D11DeviceContext _d3d;
    private readonly IntPtr _winrtDevicePtr;
    private readonly Direct3D11CaptureFramePool _framePool;
    private readonly GraphicsCaptureSession _session;
    private readonly AutoResetEvent _frameReady = new(false);
    private readonly object _frameGate = new();
    private Direct3D11CaptureFrame? _pendingFrame;
    private ID3D11Texture2D? _staging;
    private ID3D11Texture2D? _scaleTexture;
    private ID3D11ShaderResourceView? _scaleView;
    private int _divisor = 1;
    private int _visibleWidth;
    private int _visibleHeight;
    private bool _disposed;

    private WindowsGraphicsCaptureFrameSource(
        CaptureBounds itemBounds,
        CaptureBounds bounds,
        CaptureKind kind,
        CaptureSource source,
        string sourceName,
        D3D11DeviceContext d3d,
        IntPtr winrtDevicePtr,
        Direct3D11CaptureFramePool framePool,
        GraphicsCaptureSession session)
    {
        _itemBounds = itemBounds;
        _bounds = bounds;
        _kind = kind;
        _source = source;
        _sourceName = sourceName;
        _d3d = d3d;
        _winrtDevicePtr = winrtDevicePtr;
        _framePool = framePool;
        _session = session;
    }

    public CaptureBounds Bounds => _bounds;
    public string MonitorName => _sourceName;
    public string SourceName => _sourceName;
    internal bool ReusedLastSurface { get; private set; }

    internal void ConfigureMp4Size(NormalizedRecordingSettings settings)
    {
        if (settings.FramesPerSecond >= 60)
            RequestFrequentUpdates(_session);

        var (width, height) = RecordingService.ResolveFrameSize(_bounds.Width, _bounds.Height, settings);
        if (width * 2 == _bounds.Width && height * 2 == _bounds.Height &&
            (_d3d.Device.CheckFormatSupport(Format.B8G8R8A8_UNorm) & FormatSupport.MipAutogen) != 0)
        {
            _divisor = 2;
        }
    }

    // The app also targets Windows 10. Query the optional Windows 11 24H2
    // IGraphicsCaptureSession5 interface without raising the minimum SDK.
    private static unsafe void RequestFrequentUpdates(GraphicsCaptureSession session)
    {
        var iid = new Guid("67c0ea62-1f85-5061-925a-239be0ac09cb");
        if ((object)session is not WinRT.IWinRTObject projected ||
            Marshal.QueryInterface(projected.NativeObject.ThisPtr, in iid, out var session5) < 0)
            return;
        try
        {
            // IInspectable (6 slots), get_MinUpdateInterval, put_MinUpdateInterval.
            // If unsupported, leave the session's default cadence intact.
            var methods = *(IntPtr**)session5;
            var setInterval = (delegate* unmanaged[Stdcall]<IntPtr, long, int>)methods[7];
            _ = setInterval(session5, 0);
        }
        finally { Marshal.Release(session5); }
    }

    public static bool SupportsTarget(RecordingCaptureTarget? target)
    {
        target = (target ?? RecordingCaptureTarget.ActiveMonitor()).Normalize();
        return target.Kind switch
        {
            RecordingCaptureTargetKind.ActiveMonitor or RecordingCaptureTargetKind.ActiveWindow => true,
            RecordingCaptureTargetKind.Region or RecordingCaptureTargetKind.FixedRegion => target.Bounds is not null,
            _ => false
        };
    }

    public static WindowsGraphicsCaptureFrameSource Start(RecordingCaptureTarget target, CancellationToken cancellationToken)
    {
        target = target.Normalize();
        return target.Kind switch
        {
            RecordingCaptureTargetKind.ActiveWindow when target.RequiredWindowHandle != 0 =>
                StartWindow(target.RequiredWindowHandle, cancellationToken),
            RecordingCaptureTargetKind.ActiveWindow => StartActiveWindow(cancellationToken),
            RecordingCaptureTargetKind.Region or RecordingCaptureTargetKind.FixedRegion when target.Bounds is not null =>
                StartSingleMonitorBounds(target, cancellationToken),
            RecordingCaptureTargetKind.Region or RecordingCaptureTargetKind.FixedRegion =>
                throw new ArgumentException($"{target.Kind} recording requires explicit bounds for Windows.Graphics.Capture frame capture.", nameof(target)),
            _ => StartActiveMonitor(null, cancellationToken)
        };
    }

    public static WindowsGraphicsCaptureFrameSource StartActiveMonitor(string? monitorName, CancellationToken cancellationToken)
    {
        EnsureSupportedDesktopSession("monitor frame capture");
        cancellationToken.ThrowIfCancellationRequested();
        var screen = ResolveScreen(monitorName);
        var bounds = new CaptureBounds
        {
            X = screen.Bounds.X,
            Y = screen.Bounds.Y,
            Width = screen.Bounds.Width,
            Height = screen.Bounds.Height
        };
        var captureItem = CreateCaptureItemForScreen(screen);
        return StartCore(
            captureItem,
            bounds,
            bounds,
            CaptureKind.ActiveMonitor,
            new CaptureSource { MonitorName = screen.DeviceName },
            screen.DeviceName,
            cancellationToken);
    }

    private static WindowsGraphicsCaptureFrameSource StartActiveWindow(CancellationToken cancellationToken)
    {
        EnsureSupportedDesktopSession("active-window frame capture");
        cancellationToken.ThrowIfCancellationRequested();
        var handle = GetForegroundWindow();
        return StartWindow(handle, cancellationToken);
    }

    public static WindowsGraphicsCaptureFrameSource StartWindow(
        IntPtr handle,
        CancellationToken cancellationToken)
    {
        EnsureSupportedDesktopSession("chosen-window frame capture");
        cancellationToken.ThrowIfCancellationRequested();
        if (handle == IntPtr.Zero || !IsWindowVisible(handle) || !GetWindowRect(handle, out var rect))
        {
            throw new InvalidOperationException("Windows.Graphics.Capture could not resolve the chosen window for recording.");
        }

        var captureItem = CreateCaptureItemForWindow(handle);
        var bounds = new CaptureBounds
        {
            X = rect.Left,
            Y = rect.Top,
            Width = Math.Max(1, captureItem.Size.Width),
            Height = Math.Max(1, captureItem.Size.Height)
        };
        var source = GetSourceContext(handle);
        var sourceName = string.IsNullOrWhiteSpace(source.WindowTitle)
            ? "active window"
            : $"active window \"{Truncate(source.WindowTitle, 80)}\"";
        return StartCore(
            captureItem,
            bounds,
            bounds,
            CaptureKind.ActiveWindow,
            source,
            sourceName,
            cancellationToken);
    }

    private static WindowsGraphicsCaptureFrameSource StartSingleMonitorBounds(
        RecordingCaptureTarget target,
        CancellationToken cancellationToken)
    {
        EnsureSupportedDesktopSession($"{target.FrameCaptureKind} frame capture");
        cancellationToken.ThrowIfCancellationRequested();
        var bounds = NormalizeBounds(target.Bounds ?? throw new ArgumentException("Bounds are required.", nameof(target)));
        var screen = Forms.Screen.AllScreens.FirstOrDefault(candidate => Contains(BoundsFromScreen(candidate), bounds));
        if (screen is null)
        {
            throw new NotSupportedException($"Windows.Graphics.Capture recording for {target.DisplayName} requires bounds that fit within one monitor; falling back to GDI frames for {bounds.Display}.");
        }

        var itemBounds = BoundsFromScreen(screen);
        var captureItem = CreateCaptureItemForScreen(screen);
        return StartCore(
            captureItem,
            itemBounds,
            bounds,
            target.FrameCaptureKind,
            new CaptureSource { MonitorName = screen.DeviceName },
            $"{target.DisplayName} via {screen.DeviceName}",
            cancellationToken);
    }

    private static WindowsGraphicsCaptureFrameSource StartCore(
        GraphicsCaptureItem captureItem,
        CaptureBounds itemBounds,
        CaptureBounds bounds,
        CaptureKind kind,
        CaptureSource source,
        string sourceName,
        CancellationToken cancellationToken)
    {
        var d3d = CreateD3D11Device();
        IntPtr winrtDevicePtr = IntPtr.Zero;
        Direct3D11CaptureFramePool? framePool = null;
        GraphicsCaptureSession? session = null;

        try
        {
            using var dxgiDevice = d3d.Device.QueryInterface<IDXGIDevice>();
            var wrapResult = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out winrtDevicePtr);
            if (wrapResult < 0)
            {
                Marshal.ThrowExceptionForHR(wrapResult);
            }

            var winrtDevice = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(winrtDevicePtr);
            framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                captureItem.Size);
            session = framePool.CreateCaptureSession(captureItem);
            session.IsCursorCaptureEnabled = false;

            var frameSource = new WindowsGraphicsCaptureFrameSource(
                itemBounds,
                bounds,
                kind,
                source,
                sourceName,
                d3d,
                winrtDevicePtr,
                framePool,
                session);
            d3d = null!;
            winrtDevicePtr = IntPtr.Zero;
            framePool = null;
            session = null;
            frameSource._framePool.FrameArrived += frameSource.OnFrameArrived;
            cancellationToken.ThrowIfCancellationRequested();
            frameSource._session.StartCapture();
            return frameSource;
        }
        finally
        {
            session?.Dispose();
            framePool?.Dispose();
            if (winrtDevicePtr != IntPtr.Zero)
            {
                Marshal.Release(winrtDevicePtr);
            }

            d3d?.Dispose();
        }
    }

    public CapturedBitmap CaptureFrame(bool includeCursor, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var buffer = CreateBuffer();
        try
        {
            CaptureInto(buffer.Bitmap, includeCursor, timeout, cancellationToken);
            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    internal CapturedBitmap CreateBuffer() => new(
        new Bitmap(_bounds.Width / _divisor, _bounds.Height / _divisor, PixelFormat.Format32bppArgb),
        _kind, CopyBounds(_bounds), CopySource(_source));

    internal void CaptureInto(Bitmap outputFrame, bool includeCursor, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        using (var frame = TakeNextFrame(timeout, cancellationToken))
        {
            ReusedLastSurface = frame is null;
            if (frame is not null)
            {
                using var texture = TextureFromSurface(frame.Surface);
                StageRegion(texture, frame.ContentSize.Width, frame.ContentSize.Height);
            }
        }

        if (_staging is null)
            throw new TimeoutException("Windows.Graphics.Capture did not deliver an initial recording frame.");

        ReadStagedFrame(outputFrame);

        if (includeCursor)
        {
            DrawCursorIfInside(outputFrame, _bounds);
        }
    }

    private void StageRegion(ID3D11Texture2D texture, int contentWidth, int contentHeight)
    {
        var description = texture.Description;
        // Keep a single, region-sized staging surface. A static desktop can reuse its
        // pixels without copying a full monitor or caching a second GDI bitmap.
        if (_staging is null)
        {
            var staging = description;
            staging.Width = (uint)(_bounds.Width / _divisor);
            staging.Height = (uint)(_bounds.Height / _divisor);
            staging.BindFlags = BindFlags.None;
            staging.CPUAccessFlags = CpuAccessFlags.Read;
            staging.Usage = ResourceUsage.Staging;
            staging.MiscFlags = ResourceOptionFlags.None;
            _staging = _d3d.Device.CreateTexture2D(staging);
            if (_divisor == 2)
            {
                // A two-level mip chain filters the selected region on the GPU.
                // Only the smaller level crosses the GPU/CPU boundary.
                var scale = description;
                scale.Width = (uint)_bounds.Width;
                scale.Height = (uint)_bounds.Height;
                scale.MipLevels = 2;
                scale.Usage = ResourceUsage.Default;
                scale.CPUAccessFlags = CpuAccessFlags.None;
                scale.BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget;
                scale.MiscFlags = ResourceOptionFlags.GenerateMips;
                _scaleTexture = _d3d.Device.CreateTexture2D(scale);
                _scaleView = _d3d.Device.CreateShaderResourceView(_scaleTexture);
            }
        }

        var x = _bounds.X - _itemBounds.X;
        var y = _bounds.Y - _itemBounds.Y;
        _visibleWidth = Math.Clamp(Math.Min(contentWidth, (int)description.Width) - x, 0, _bounds.Width);
        _visibleHeight = Math.Clamp(Math.Min(contentHeight, (int)description.Height) - y, 0, _bounds.Height);
        if (_visibleWidth > 0 && _visibleHeight > 0)
        {
            var box = new Vortice.Mathematics.Box(x, y, 0, x + _visibleWidth, y + _visibleHeight, 1);
            _d3d.Context.CopySubresourceRegion(_scaleTexture ?? _staging, 0, 0, 0, 0, texture, 0, box);
            if (_scaleTexture is not null)
            {
                _d3d.Context.GenerateMips(_scaleView!);
                _d3d.Context.CopySubresourceRegion(_staging, 0, 0, 0, 0, _scaleTexture, 1, null);
            }
        }
        _visibleWidth /= _divisor;
        _visibleHeight /= _divisor;
    }

    private void ReadStagedFrame(Bitmap bitmap)
    {
        // Window captures can shrink. Never expose stale pixels outside the new content.
        if (_visibleWidth != bitmap.Width || _visibleHeight != bitmap.Height)
        {
            using var graphics = Graphics.FromImage(bitmap);
            graphics.Clear(Color.Black);
        }
        if (_visibleWidth == 0 || _visibleHeight == 0)
            return;

        var result = _d3d.Context.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mapped);
        if (result.Failure)
            throw new InvalidOperationException($"Windows.Graphics.Capture staging texture map failed: {result}.");
        try
        {
            var bits = bitmap.LockBits(new Rectangle(0, 0, _visibleWidth, _visibleHeight),
                ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                RecordingFramePixels.CopyOpaque(mapped.DataPointer, checked((int)mapped.RowPitch),
                    bits.Scan0, bits.Stride, _visibleWidth, _visibleHeight);
            }
            finally { bitmap.UnlockBits(bits); }
        }
        finally { _d3d.Context.Unmap(_staging!, 0); }
    }

    private Direct3D11CaptureFrame? TakeNextFrame(TimeSpan timeout, CancellationToken cancellationToken)
    {
        lock (_frameGate)
        {
            if (_pendingFrame is not null)
            {
                _frameReady.Reset();
                var existing = _pendingFrame;
                _pendingFrame = null;
                return existing;
            }
        }

        if (timeout == TimeSpan.Zero) return null;
        var wait = WaitHandle.WaitAny([_frameReady, cancellationToken.WaitHandle], timeout);
        cancellationToken.ThrowIfCancellationRequested();
        if (wait == WaitHandle.WaitTimeout)
        {
            return null;
        }

        lock (_frameGate)
        {
            _frameReady.Reset();
            var frame = _pendingFrame;
            _pendingFrame = null;
            return frame;
        }
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        lock (_frameGate)
        {
            if (_disposed) return;
            var next = sender.TryGetNextFrame();
            if (next is null) return;
            _pendingFrame?.Dispose();
            _pendingFrame = next;
            _frameReady.Set();
        }
    }

    private static Forms.Screen ResolveScreen(string? monitorName)
    {
        if (!string.IsNullOrWhiteSpace(monitorName))
        {
            var match = Forms.Screen.AllScreens.FirstOrDefault(screen =>
                screen.DeviceName.Equals(monitorName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }

            throw new InvalidOperationException($"No Windows screen matched monitor {monitorName}.");
        }

        return Forms.Screen.FromPoint(Forms.Cursor.Position);
    }

    private static void EnsureSupportedDesktopSession(string operation)
    {
        if (!Environment.UserInteractive || !Forms.SystemInformation.UserInteractive)
        {
            throw new NotSupportedException($"Windows.Graphics.Capture {operation} requires a Windows desktop session.");
        }

        if (!GraphicsCaptureSession.IsSupported())
        {
            throw new NotSupportedException("Windows.Graphics.Capture is not supported on this Windows session.");
        }
    }

    private static CaptureBounds BoundsFromScreen(Forms.Screen screen)
    {
        return new CaptureBounds
        {
            X = screen.Bounds.X,
            Y = screen.Bounds.Y,
            Width = screen.Bounds.Width,
            Height = screen.Bounds.Height
        };
    }

    private static CaptureBounds NormalizeBounds(CaptureBounds bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bounds), "Capture bounds must have positive width and height.");
        }

        return new CaptureBounds
        {
            X = bounds.X,
            Y = bounds.Y,
            Width = bounds.Width,
            Height = bounds.Height
        };
    }

    private static bool Contains(CaptureBounds outer, CaptureBounds inner)
    {
        return inner.X >= outer.X &&
            inner.Y >= outer.Y &&
            inner.X + inner.Width <= outer.X + outer.Width &&
            inner.Y + inner.Height <= outer.Y + outer.Height;
    }

    private static CaptureBounds CopyBounds(CaptureBounds bounds)
    {
        return new CaptureBounds
        {
            X = bounds.X,
            Y = bounds.Y,
            Width = bounds.Width,
            Height = bounds.Height
        };
    }

    private static CaptureSource CopySource(CaptureSource source)
    {
        return new CaptureSource
        {
            MonitorName = source.MonitorName,
            WindowTitle = source.WindowTitle,
            ProcessName = source.ProcessName
        };
    }

    private static CaptureSource GetSourceContext(IntPtr handle)
    {
        var source = new CaptureSource
        {
            WindowTitle = GetWindowTitle(handle)
        };

        try
        {
            _ = GetWindowThreadProcessId(handle, out var processId);
            if (processId != 0)
            {
                using var process = System.Diagnostics.Process.GetProcessById((int)processId);
                source.ProcessName = process.ProcessName;
            }
        }
        catch
        {
            source.ProcessName = null;
        }

        return source;
    }

    private static string? GetWindowTitle(IntPtr handle)
    {
        var length = GetWindowTextLength(handle);
        if (length <= 0)
        {
            return null;
        }

        var buffer = new System.Text.StringBuilder(length + 1);
        return GetWindowText(handle, buffer, buffer.Capacity) > 0
            ? buffer.ToString()
            : null;
    }

    private static string Truncate(string text, int maxLength)
    {
        text = text.Trim();
        return text.Length <= maxLength
            ? text
            : text[..Math.Max(0, maxLength - 3)] + "...";
    }

    private static GraphicsCaptureItem CreateCaptureItemForScreen(Forms.Screen screen)
    {
        var monitor = MonitorFromPoint(
            new NativePoint(screen.Bounds.X + Math.Max(1, screen.Bounds.Width / 2), screen.Bounds.Y + Math.Max(1, screen.Bounds.Height / 2)),
            MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
        {
            throw new InvalidOperationException($"Windows could not resolve monitor handle for {screen.DeviceName}.");
        }

        var factory = WinRT.ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factory.ThisPtr);
        var iid = GraphicsCaptureItemInterfaceId;
        var hr = interop.CreateForMonitor(monitor, ref iid, out var itemPtr);
        if (hr < 0)
        {
            Marshal.ThrowExceptionForHR(hr);
        }

        try
        {
            return WinRT.MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPtr);
        }
        finally
        {
            if (itemPtr != IntPtr.Zero)
            {
                Marshal.Release(itemPtr);
            }
        }
    }

    private static GraphicsCaptureItem CreateCaptureItemForWindow(IntPtr handle)
    {
        var factory = WinRT.ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factory.ThisPtr);
        var iid = GraphicsCaptureItemInterfaceId;
        var hr = interop.CreateForWindow(handle, ref iid, out var itemPtr);
        if (hr < 0)
        {
            Marshal.ThrowExceptionForHR(hr);
        }

        try
        {
            return WinRT.MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPtr);
        }
        finally
        {
            if (itemPtr != IntPtr.Zero)
            {
                Marshal.Release(itemPtr);
            }
        }
    }

    private static D3D11DeviceContext CreateD3D11Device()
    {
        var result = Vortice.Direct3D11.D3D11.D3D11CreateDevice(
            IntPtr.Zero,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            PreferredFeatureLevels,
            out var device,
            out var featureLevel,
            out var context);
        if (result.Failure || device is null || context is null)
        {
            device?.Dispose();
            context?.Dispose();
            throw new InvalidOperationException($"Direct3D11 device creation for Windows.Graphics.Capture failed: {result}.");
        }

        return new D3D11DeviceContext(device, context, featureLevel);
    }

    private static ID3D11Texture2D TextureFromSurface(IDirect3DSurface surface)
    {
        var surfacePtr = WinRT.MarshalInterface<IDirect3DSurface>.FromManaged(surface);
        try
        {
            var access = (IDirect3DDxgiInterfaceAccess)Marshal.GetObjectForIUnknown(surfacePtr);
            var iid = typeof(ID3D11Texture2D).GUID;
            access.GetInterface(ref iid, out var texturePtr);
            return new ID3D11Texture2D(texturePtr);
        }
        finally
        {
            WinRT.MarshalInterface<IDirect3DSurface>.DisposeAbi(surfacePtr);
        }
    }


    private static void DrawCursorIfInside(Bitmap bitmap, CaptureBounds bounds)
    {
        var cursorInfo = new CursorInfo
        {
            CbSize = Marshal.SizeOf<CursorInfo>()
        };

        if (!GetCursorInfo(out cursorInfo) || cursorInfo.Flags != CursorShowing)
        {
            return;
        }

        var x = cursorInfo.PtScreenPos.X - bounds.X;
        var y = cursorInfo.PtScreenPos.Y - bounds.Y;
        if (x < 0 || y < 0 || x >= bounds.Width || y >= bounds.Height)
        {
            return;
        }

        using var graphics = Graphics.FromImage(bitmap);
        var hdc = graphics.GetHdc();
        try
        {
            DrawIconEx(hdc, x * bitmap.Width / bounds.Width, y * bitmap.Height / bounds.Height,
                cursorInfo.HCursor, 0, 0, 0, IntPtr.Zero, DiNormal);
        }
        finally
        {
            graphics.ReleaseHdc(hdc);
        }
    }

    public void Dispose()
    {
        lock (_frameGate)
        {
            if (_disposed) return;
            _disposed = true;
            _pendingFrame?.Dispose();
            _pendingFrame = null;
        }
        _framePool.FrameArrived -= OnFrameArrived;
        _session.Dispose();
        _framePool.Dispose();
        _scaleView?.Dispose();
        _scaleTexture?.Dispose();
        _staging?.Dispose();

        _frameReady.Dispose();
        if (_winrtDevicePtr != IntPtr.Zero)
        {
            Marshal.Release(_winrtDevicePtr);
        }

        _d3d.Dispose();
    }

    private sealed record D3D11DeviceContext(
        ID3D11Device Device,
        ID3D11DeviceContext Context,
        FeatureLevel FeatureLevel) : IDisposable
    {
        public void Dispose()
        {
            Context.Dispose();
            Device.Dispose();
        }
    }

    private static readonly Guid GraphicsCaptureItemInterfaceId = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    private const uint MonitorDefaultToNearest = 0x00000002;
    private const int CursorShowing = 0x00000001;
    private const int DiNormal = 0x0003;

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint pt, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(out CursorInfo pci);

    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(
        IntPtr hdc,
        int xLeft,
        int yTop,
        IntPtr hIcon,
        int cxWidth,
        int cyHeight,
        int istepIfAniCur,
        IntPtr hbrFlickerFreeDraw,
        int diFlags);

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(IntPtr window, [In] ref Guid iid, out IntPtr result);

        [PreserveSig]
        int CreateForMonitor(IntPtr monitor, [In] ref Guid iid, out IntPtr result);
    }

    [ComImport]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        void GetInterface([In] ref Guid iid, out IntPtr p);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativePoint(int x, int y)
    {
        public readonly int X = x;
        public readonly int Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativeRect
    {
        public readonly int Left;
        public readonly int Top;
        public readonly int Right;
        public readonly int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int CbSize;
        public int Flags;
        public IntPtr HCursor;
        public NativePoint PtScreenPos;
    }
}
