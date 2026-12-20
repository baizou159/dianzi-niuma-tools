using System;
using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;
using Vortice.Direct3D11;
using Vortice.DXGI;
using D3D = Vortice.Direct3D;
using D3D11 = Vortice.Direct3D11;

namespace ScreenRecorder.Interop;

/// <summary>
/// Windows.Graphics.Capture 互操作辅助类
/// 负责：D3D11 设备创建、WinRT 设备桥接、GraphicsCaptureItem 创建
/// </summary>
internal static class WgcInterop
{
    // IGraphicsCaptureItem 接口 GUID（所有创建接口返回的接口 ID）
    private static readonly Guid GraphicsCaptureItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    // 经典 IGraphicsCaptureItemInterop 接口 GUID（Win10 ~ 早期 Win11 的创建路径）
    private static readonly Guid ItemInteropIid = new("369A4C81-58D2-4C0E-9BB4-84104F22E934");

    // IGraphicsCaptureItemStatics2 接口 GUID（Win11 26H2+：工厂不再实现经典 interop，
    // 只能用 TryCreateFromWindowId / TryCreateFromDisplayId 创建捕获项）
    private static readonly Guid ItemStatics2Iid = new("3B92ACC9-E584-5862-BF5C-9C316C6D2DBB");

    // IID_IUnknown：先以最基础身份拿到激活工厂指针，再按需 QueryInterface
    private static readonly Guid IUnknownIid = new("00000000-0000-0000-C000-000000000046");

    /// <summary>
    /// 创建一个支持 BGRA 的 D3D11 设备
    /// </summary>
    public static ID3D11Device CreateD3D11Device()
    {
        return D3D11.D3D11.D3D11CreateDevice(
            D3D.DriverType.Hardware,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport);
    }

    /// <summary>
    /// 将 D3D11 设备桥接为 WinRT IDirect3DDevice
    /// </summary>
    public static IDirect3DDevice CreateDirect3DDevice(ID3D11Device d3d11Device)
    {
        using var dxgiDevice = d3d11Device.QueryInterface<IDXGIDevice>();
        Win32.CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out IntPtr inspectablePtr);
        try
        {
            // 用 CsWinRT 的 marshaler 把 ABI 指针包装成 WinRT 投影对象
            //（不能走经典 RCW：Marshal.GetObjectForIUnknown + 强转，插槽布局会错位）
            return WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(inspectablePtr);
        }
        finally
        {
            Marshal.Release(inspectablePtr);
        }
    }

    /// <summary>
    /// 从窗口句柄创建 GraphicsCaptureItem
    /// </summary>
    public static GraphicsCaptureItem CreateForWindow(IntPtr hwnd)
    {
        IntPtr factory = GetActivationFactory();
        try
        {
            return CreateItem(factory, hwnd, isMonitor: false);
        }
        finally
        {
            Marshal.Release(factory);
        }
    }

    /// <summary>
    /// 从显示器句柄创建 GraphicsCaptureItem
    /// </summary>
    public static GraphicsCaptureItem CreateForMonitor(IntPtr hmonitor)
    {
        IntPtr factory = GetActivationFactory();
        try
        {
            return CreateItem(factory, hmonitor, isMonitor: true);
        }
        finally
        {
            Marshal.Release(factory);
        }
    }

    /// <summary>
    /// 创建捕获项，按系统支持情况自动选择路径：
    ///   路径 1：经典 IGraphicsCaptureItemInterop（Win10 ~ 早期 Win11）
    ///   路径 2：IGraphicsCaptureItemStatics2（Win11 26H2 起，工厂不再暴露经典 interop）
    /// </summary>
    private static GraphicsCaptureItem CreateItem(IntPtr factory, IntPtr handle, bool isMonitor)
    {
        // 路径 1：经典 interop
        Guid iid = ItemInteropIid;
        if (Marshal.QueryInterface(factory, ref iid, out IntPtr pInterop) == 0)
        {
            try
            {
                var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(pInterop);
                iid = GraphicsCaptureItemIid;
                IntPtr itemPtr = isMonitor
                    ? interop.CreateForMonitor(handle, ref iid)
                    : interop.CreateForWindow(handle, ref iid);
                return WrapItem(itemPtr);
            }
            finally
            {
                Marshal.Release(pInterop);
            }
        }

        // 路径 2：Statics2（WindowId / DisplayId 的底层 UInt64 值就是裸 HWND / HMONITOR）
        iid = ItemStatics2Iid;
        if (Marshal.QueryInterface(factory, ref iid, out IntPtr pStatics2) == 0)
        {
            try
            {
                var statics2 = (IGraphicsCaptureItemStatics2)Marshal.GetObjectForIUnknown(pStatics2);
                IntPtr itemPtr = isMonitor
                    ? statics2.TryCreateFromDisplayId((ulong)(long)handle)
                    : statics2.TryCreateFromWindowId((ulong)(long)handle);

                // TryCreate 系列失败时返回 NULL 而不报 HRESULT，必须显式判空
                if (itemPtr == IntPtr.Zero)
                {
                    throw new InvalidOperationException(isMonitor
                        ? $"无法为该显示器创建屏幕捕获项（HMONITOR={handle}）。请检查 Windows「设置 → 隐私和安全性」中屏幕捕获是否被禁用。"
                        : $"无法为该窗口创建屏幕捕获项（HWND={handle}）。该窗口可能已关闭或受系统保护。");
                }
                return WrapItem(itemPtr);
            }
            finally
            {
                Marshal.Release(pStatics2);
            }
        }

        throw new NotSupportedException(
            "当前系统的 GraphicsCaptureItem 激活工厂既不支持经典 interop，也不支持 Statics2，无法创建屏幕捕获项。");
    }

    private static GraphicsCaptureItem WrapItem(IntPtr itemPtr)
    {
        try
        {
            // CsWinRT 投影类自带 FromAbi，把 IGraphicsCaptureItem ABI 指针包装成运行时类
            return GraphicsCaptureItem.FromAbi(itemPtr);
        }
        finally
        {
            Marshal.Release(itemPtr);
        }
    }

    /// <summary>
    /// 获取 GraphicsCaptureItem 激活工厂（以 IUnknown 身份取出指针，调用方负责 Release）
    /// </summary>
    private static IntPtr GetActivationFactory()
    {
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";

        // 手工创建 HString（.NET 8 P/Invoke 不支持 UnmanagedType.HString）
        Win32.WindowsCreateString(className, className.Length, out IntPtr hClassName);
        try
        {
            Guid iid = IUnknownIid;
            Win32.RoGetActivationFactory(hClassName, ref iid, out IntPtr factory);
            return factory;
        }
        finally
        {
            Win32.WindowsDeleteString(hClassName);
        }
    }
}
