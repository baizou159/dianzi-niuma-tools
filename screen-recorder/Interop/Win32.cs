using System;
using System.Runtime.InteropServices;
using System.Text;

namespace ScreenRecorder.Interop;

/// <summary>
/// 所有 Win32 P/Invoke 声明
/// </summary>
public static class Win32
{
    // ========== 窗口枚举 ==========
    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    public const int DWMWA_CLOAKED = 14;

    // ========== 显示器枚举 ==========
    [DllImport("user32.dll")]
    public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, EnumMonitorsDelegate lpfnEnum, IntPtr dwData);

    public delegate bool EnumMonitorsDelegate(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    // ========== 全局热键 ==========
    [DllImport("user32.dll")]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public const uint MOD_NOREPEAT = 0x4000;
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;

    public const int WM_HOTKEY = 0x0312;
    public const int WM_KEYDOWN = 0x0100;
    public const int WM_SYSKEYDOWN = 0x0104;

    // ========== COM 互操作 (用于 WGC) ==========
    // 注意：.NET Core/5+/8 的 P/Invoke 不支持 UnmanagedType.HString，
    // 需要手工调用 WindowsCreateString 创建 HString 后以 IntPtr 传递
    [DllImport("combase.dll", PreserveSig = false)]
    public static extern void RoGetActivationFactory(
        IntPtr activatableClassId,   // HSTRING
        ref Guid iid,
        out IntPtr factory);

    [DllImport("combase.dll", EntryPoint = "WindowsCreateString", CharSet = CharSet.Unicode, PreserveSig = false)]
    public static extern void WindowsCreateString(
        string sourceString,
        int length,
        out IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = false)]
    public static extern void WindowsDeleteString(IntPtr hstring);

    [DllImport("d3d11.dll", PreserveSig = false)]
    public static extern void CreateDirect3D11DeviceFromDXGIDevice(
        IntPtr dxgiDevice,
        out IntPtr graphicsDeviceAsIInspectable);
}

/// <summary>
/// IGraphicsCaptureItemInterop 接口 GUID
/// </summary>
[ComImport]
[Guid("369A4C81-58D2-4C0E-9BB4-84104F22E934")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IGraphicsCaptureItemInterop
{
    IntPtr CreateForWindow(IntPtr window, ref Guid iid);
    IntPtr CreateForMonitor(IntPtr monitor, ref Guid iid);
}

/// <summary>
/// IGraphicsCaptureItemStatics2 接口 GUID
/// Win11 26H2 起，GraphicsCaptureItem 的激活工厂不再实现经典 IGraphicsCaptureItemInterop，
/// 只能用此接口的 TryCreateFromWindowId / TryCreateFromDisplayId 创建捕获项。
/// 该接口派生自 IInspectable：vtable 槽位 0-2 为 IUnknown、3-5 为 IInspectable 标准方法，
/// 因此先声明 3 个占位方法对齐槽位，实际方法落在槽位 6-7。
/// </summary>
[ComImport]
[Guid("3B92ACC9-E584-5862-BF5C-9C316C6D2DBB")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IGraphicsCaptureItemStatics2
{
    // ===== IInspectable 标准方法占位（本代码从不调用，仅用于对齐 vtable 槽位 3-5）=====

    [PreserveSig]
    int GetIids(out int iidCount, out IntPtr iids);

    [PreserveSig]
    int GetRuntimeClassName(out IntPtr className);

    [PreserveSig]
    int GetTrustLevel(out int trustLevel);

    // ===== 实际方法（vtable 槽位 6-7）=====

    /// <summary>从窗口创建捕获项；WindowId 的底层值就是裸 HWND，失败返回 IntPtr.Zero</summary>
    IntPtr TryCreateFromWindowId(ulong windowId);

    /// <summary>从显示器创建捕获项；DisplayId 的底层值就是裸 HMONITOR，失败返回 IntPtr.Zero</summary>
    IntPtr TryCreateFromDisplayId(ulong displayId);
}

/// <summary>
/// IDirect3DDxgiInterfaceAccess（IID 来自微软官方 screen-capture 文档示例）
/// WinRT 的 IDirect3DSurface / IDirect3DDevice 包装对象不响应 ID3D11Texture2D 的直接 QI（E_NOINTERFACE），
/// 必须先 QI 出本接口，再调用 GetInterface 提取底层 D3D/DXGI 指针。
/// 注意：这是纯 IUnknown 派生的 COM 接口（非 IInspectable），
/// GetInterface 位于 vtable 槽位 3（紧跟 QI/AddRef/Release），无需 IInspectable 占位方法。
/// </summary>
[ComImport]
[Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[ComVisible(true)]
public interface IDirect3DdxgiInterfaceAccess
{
    /// <summary>提取底层 COM 指针；返回的指针带一个新引用，调用方负责 Release</summary>
    [PreserveSig]
    int GetInterface(ref Guid iid, out IntPtr obj);
}
