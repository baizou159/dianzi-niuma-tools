using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;
using Vortice.Direct3D11;
using Vortice.DXGI;
using ScreenRecorder.Interop;
using D3D11 = Vortice.Direct3D11;

namespace ScreenRecorder.Services;

/// <summary>
/// WGC 捕获会话封装
/// 负责帧池管理、staging 纹理回读、60Hz 帧循环
/// </summary>
public class WgcCaptureSession : IDisposable
{
    private readonly IDirect3DDevice _direct3DDevice;
    private readonly ID3D11Device _d3d11Device;
    private readonly ID3D11DeviceContext _d3d11Context;
    private GraphicsCaptureItem _item;
    private Direct3D11CaptureFramePool _framePool;
    private GraphicsCaptureSession _session;

    private int _width;
    private int _height;
    private readonly int _frameRate;
    private byte[] _lastFrameData;
    private ID3D11Texture2D _stagingTexture;

    private Thread _frameThread;
    private CancellationTokenSource _cts;
    private volatile bool _isPaused;
    private volatile bool _isRunning;
    private int _arrivedFrames; // 诊断：帧到达计数
    private int _sizeChangedCount; // 尺寸变化计数（防抖：连续 N 次才认为真的变了）
    private int _stableWidth;
    private int _stableHeight;

    // WGC 帧到达事件
    private readonly object _frameLock = new();
    private bool _frameReady;
    private Direct3D11CaptureFrame _pendingFrame;

    /// <summary>帧数据回调（在帧线程中调用）</summary>
    public Action<byte[]> OnFrame;

    /// <summary>源尺寸变化时触发（需要停止录制）</summary>
    public event Action SourceSizeChanged;

    /// <summary>
    /// 构造捕获会话
    /// </summary>
    /// <param name="hwndOrMonitor">窗口句柄或显示器句柄</param>
    /// <param name="isMonitor">true=显示器, false=窗口</param>
    /// <param name="frameRate">目标帧率</param>
    public WgcCaptureSession(IntPtr hwndOrMonitor, bool isMonitor, int frameRate)
    {
        _frameRate = frameRate;

        // 创建 D3D11 设备
        _d3d11Device = WgcInterop.CreateD3D11Device();
        _d3d11Context = _d3d11Device.ImmediateContext;

        // 桥接为 WinRT 设备
        _direct3DDevice = WgcInterop.CreateDirect3DDevice(_d3d11Device);

        // 创建 GraphicsCaptureItem
        _item = isMonitor
            ? WgcInterop.CreateForMonitor(hwndOrMonitor)
            : WgcInterop.CreateForWindow(hwndOrMonitor);

        _width = (int)_item.Size.Width;
        _height = (int)_item.Size.Height;
        _stableWidth = _width;
        _stableHeight = _height;
        _sizeChangedCount = 0;
        _lastFrameData = new byte[_width * _height * 4];
        _stagingTexture = CreateStagingTexture(_width, _height);
    }

    public int Width => _width;
    public int Height => _height;

    /// <summary>
    /// 启动捕获
    /// </summary>
    public void Start()
    {
        // 注意：Create 要求调用线程拥有 WinRT DispatcherQueue（WPF 线程没有，会阻塞挂死），
        // WPF/Win32 宿主必须用 CreateFreeThreaded —— 帧事件改在线程池线程触发
        Console.WriteLine("[WGC] 创建 FramePool (FreeThreaded)...");
        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _direct3DDevice,
            Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            _item.Size);

        Console.WriteLine("[WGC] FramePool 就绪，注册帧回调...");
        _framePool.FrameArrived += OnFrameArrived;
        _session = _framePool.CreateCaptureSession(_item);
        Console.WriteLine("[WGC] CaptureSession 就绪，StartCapture...");
        _session.StartCapture();
        Console.WriteLine("[WGC] StartCapture 已返回");

        // 启动帧写入线程
        _cts = new CancellationTokenSource();
        _isRunning = true;
        _frameThread = new Thread(FrameLoop)
        {
            Name = "WGC-FrameWriter",
            IsBackground = true
        };
        _frameThread.Start();
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        lock (_frameLock)
        {
            if (_pendingFrame != null)
            {
                // 丢弃旧帧
                _pendingFrame.Dispose();
            }
            _pendingFrame = sender.TryGetNextFrame();
            _frameReady = true;
            Monitor.Pulse(_frameLock);
        }

        if (Interlocked.Increment(ref _arrivedFrames) == 1)
            Console.WriteLine("[WGC] 第一帧已到达");
    }

    /// <summary>
    /// 帧写入循环 - 60Hz 精确计时
    /// </summary>
    private void FrameLoop()
    {
        var sw = Stopwatch.StartNew();
        long frameIntervalTicks = Stopwatch.Frequency / _frameRate;
        long nextFrameTime = sw.ElapsedTicks;

        while (_isRunning)
        {
            // 等待下一帧时间
            long now = sw.ElapsedTicks;
            long wait = nextFrameTime - now;

            if (wait > 0)
            {
                // 先用 Sleep 等大部分时间
                if (wait > Stopwatch.Frequency / 1000 * 2)
                    Thread.Sleep(1);

                // 精确自旋等待
                while (sw.ElapsedTicks < nextFrameTime)
                {
                    Thread.SpinWait(10);
                }
            }

            nextFrameTime += frameIntervalTicks;

            if (_isPaused)
                continue;

            // 获取最新帧
            Direct3D11CaptureFrame frame = null;
            lock (_frameLock)
            {
                if (!_frameReady)
                {
                    // 没有新帧，重复写最后一帧
                }
                else
                {
                    frame = _pendingFrame;
                    _pendingFrame = null;
                    _frameReady = false;
                }
            }

            if (frame != null)
            {
                try
                {
                    ProcessFrame(frame);
                }
                finally
                {
                    frame.Dispose();
                }
            }
            else
            {
                // 重复写最后一帧
                OnFrame?.Invoke(_lastFrameData);
            }
        }
    }

    /// <summary>
    /// 处理新帧：回读到 CPU，写入管道
    /// </summary>
    private void ProcessFrame(Direct3D11CaptureFrame frame)
    {
        try
        {
            int frameW = (int)frame.ContentSize.Width;
            int frameH = (int)frame.ContentSize.Height;

            // 尺寸变化防抖：连续 5 帧都不同才认为真的变了（跳过窗口动画/边框抖动）
            if (frameW != _stableWidth || frameH != _stableHeight)
            {
                _sizeChangedCount++;
                if (_sizeChangedCount >= 5)
                {
                    Console.WriteLine($"[WGC] 目标尺寸持续变化: {_stableWidth}x{_stableHeight} -> {frameW}x{frameH}，重建 staging 纹理");
                    _stableWidth = frameW;
                    _stableHeight = frameH;
                    _width = frameW;
                    _height = frameH;
                    try { _stagingTexture?.Dispose(); } catch { }
                    _stagingTexture = CreateStagingTexture(_width, _height);
                    _lastFrameData = new byte[_width * _height * 4];
                    _sizeChangedCount = 0;
                }
                return; // 不处理当前帧，等稳定后再处理
            }
            else
            {
                if (_sizeChangedCount > 0) _sizeChangedCount = 0;
            }

            // 获取帧的 D3D11 纹理
            var surface = frame.Surface;
            // WinRT 的 surface 包装对象不响应 ID3D11Texture2D 的直接 QI（返回 E_NOINTERFACE）；
            // 官方互操作路径（微软 screen-capture 文档）：
            // 先从投影对象取原生指针 → QI 出 IDirect3DDxgiInterfaceAccess → GetInterface 提取底层纹理
            IntPtr surfacePtr = ((WinRT.IWinRTObject)surface).NativeObject.ThisPtr;
            Guid iidAccess = typeof(IDirect3DdxgiInterfaceAccess).GUID;
            int hrA = Marshal.QueryInterface(surfacePtr, ref iidAccess, out IntPtr pAccess);
            if (hrA != 0 || pAccess == IntPtr.Zero)
                throw new InvalidOperationException($"QI IDirect3DDxgiInterfaceAccess 失败: hr=0x{hrA:X8}");
            var access = (IDirect3DdxgiInterfaceAccess)Marshal.GetObjectForIUnknown(pAccess);
            Marshal.Release(pAccess); // RCW 已接管引用，释放 QI 返回的原始引用

            Guid iidTex2D = typeof(D3D11.ID3D11Texture2D).GUID;
            int hrT = access.GetInterface(ref iidTex2D, out IntPtr texPtr);
            if (hrT != 0 || texPtr == IntPtr.Zero)
                throw new InvalidOperationException($"GetInterface(ID3D11Texture2D) 失败: hr=0x{hrT:X8}");
            // Vortice 的 IntPtr 构造接管引用（不 AddRef），Dispose 时 Release
            using var srcTexture = new D3D11.ID3D11Texture2D(texPtr);

            // 复制到 staging 纹理
            _d3d11Context.CopyResource(_stagingTexture, srcTexture);

            // Map 读取像素数据
            var map = _d3d11Context.Map(_stagingTexture, 0, D3D11.MapMode.Read, D3D11.MapFlags.None);
            try
            {
                int rowBytes = _width * 4;
                if ((long)map.RowPitch == rowBytes)
                {
                    // 行间距正好，直接复制
                    unsafe
                    {
                        Marshal.Copy((IntPtr)map.DataPointer, _lastFrameData, 0, _lastFrameData.Length);
                    }
                }
                else
                {
                    // 行间距不等于 width*4，逐行复制
                    int pitch = (int)map.RowPitch;
                    unsafe
                    {
                        IntPtr src = (IntPtr)map.DataPointer;
                        for (int y = 0; y < _height; y++)
                        {
                            Marshal.Copy(src + y * pitch, _lastFrameData, y * rowBytes, rowBytes);
                        }
                    }
                }
            }
            finally
            {
                _d3d11Context.Unmap(_stagingTexture, 0);
            }

            // 写入管道
            OnFrame?.Invoke(_lastFrameData);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[WGC] ProcessFrame error: {ex}");
        }
    }

    private ID3D11Texture2D CreateStagingTexture(int w, int h)
    {
        var desc = new Texture2DDescription
        {
            Width = w,
            Height = h,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
            SampleDescription = new SampleDescription(1, 0)
        };
        return _d3d11Device.CreateTexture2D(desc);
    }

    /// <summary>暂停</summary>
    public void Pause() => _isPaused = true;

    /// <summary>恢复</summary>
    public void Resume() => _isPaused = false;

    /// <summary>
    /// 停止捕获
    /// </summary>
    public void Stop()
    {
        _isRunning = false;

        _session?.Dispose();
        _framePool?.Dispose();

        if (_cts != null)
        {
            _cts.Cancel();
            _cts.Dispose();
            _cts = null;
        }

        try { _frameThread?.Join(3000); } catch { }
    }

    public void Dispose()
    {
        Stop();
        _stagingTexture?.Dispose();
        _d3d11Context?.Dispose();
        _d3d11Device?.Dispose();
    }
}
