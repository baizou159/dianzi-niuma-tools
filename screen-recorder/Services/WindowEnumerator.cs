using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ScreenRecorder.Interop;

namespace ScreenRecorder.Services;

/// <summary>
/// 窗口和显示器枚举服务
/// </summary>
public class WindowEnumerator
{
    /// <summary>可录制窗口的信息</summary>
    public record WindowInfo(IntPtr Hwnd, string Title, string ProcessName);

    /// <summary>显示器信息</summary>
    public record MonitorInfo(IntPtr Handle, string DeviceName, Win32.RECT Bounds);

    private static readonly uint CurrentProcessId = (uint)Environment.ProcessId;

    /// <summary>枚举所有可见、非工具窗口、非挂起的顶层窗口</summary>
    public static List<WindowInfo> EnumerateWindows()
    {
        var result = new List<WindowInfo>();

        Win32.EnumWindows((hWnd, _) =>
        {
            if (!Win32.IsWindowVisible(hWnd))
                return true;

            // 排除工具窗口
            int exStyle = Win32.GetWindowLong(hWnd, Win32.GWL_EXSTYLE);
            if ((exStyle & Win32.WS_EX_TOOLWINDOW) != 0)
                return true;

            // 排除挂起的 UWP 窗口
            if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            // 标题非空
            int len = Win32.GetWindowTextLength(hWnd);
            if (len <= 0)
                return true;

            var sb = new StringBuilder(len + 1);
            Win32.GetWindowText(hWnd, sb, sb.Capacity);
            string title = sb.ToString();

            // 排除自身进程
            Win32.GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == CurrentProcessId)
                return true;

            // 获取进程名
            string processName = "";
            try
            {
                var proc = Process.GetProcessById((int)pid);
                processName = proc.ProcessName;
            }
            catch { }

            result.Add(new WindowInfo(hWnd, title, processName));
            return true;
        }, IntPtr.Zero);

        return result;
    }

    /// <summary>枚举所有显示器</summary>
    public static List<MonitorInfo> EnumerateMonitors()
    {
        var result = new List<MonitorInfo>();

        Win32.EnumMonitorsDelegate callback = MonitorEnumCallback;
        bool MonitorEnumCallback(IntPtr hMonitor, IntPtr hdcMonitor, ref Win32.RECT lprcMonitor, IntPtr dwData)
        {
            var info = new Win32.MONITORINFO();
            info.cbSize = Marshal.SizeOf<Win32.MONITORINFO>();
            Win32.GetMonitorInfo(hMonitor, ref info);

            string name = $"显示器 {result.Count + 1} ({info.rcMonitor.Width}x{info.rcMonitor.Height})";
            result.Add(new MonitorInfo(hMonitor, name, info.rcMonitor));
            return true;
        }

        Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);

        return result;
    }
}
