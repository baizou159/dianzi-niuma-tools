using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using ScreenRecorder.Interop;
using ScreenRecorder.Models;
using ScreenRecorder.Services;

namespace ScreenRecorder;

public partial class MainWindow : Window
{
    private AppSettings _settings;
    private RecorderManager _recorder;
    private List<WindowEnumerator.MonitorInfo> _monitors;
    private List<WindowEnumerator.WindowInfo> _windows;
    private bool _isFullscreen = true;
    private bool _nvencAvailable;
    private bool _initialized = false;

    // 热键 ID
    private const int HOTKEY_F9 = 1001;
    private const int HOTKEY_F10 = 1002;

    public MainWindow()
    {
        InitializeComponent();
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _settings = SettingsService.Load();

        // 探测 NVENC
        _nvencAvailable = FfmpegPipe.DetectNvenc();
        _settings.UseNvenc = _nvencAvailable;
        Console.WriteLine($"[NVENC] 可用: {_nvencAvailable}");

        // 填充 UI
        ChkSystemAudio.IsChecked = _settings.RecordSystemAudio;
        ChkMicrophone.IsChecked = _settings.RecordMicrophone;
        TxtOutputPath.Text = string.IsNullOrEmpty(_settings.OutputFolder)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "电子牛马")
            : _settings.OutputFolder;

        // 加载显示器和窗口列表
        RefreshTargetList();

        // 注册全局热键
        var helper = new WindowInteropHelper(this);
        var hwndSource = HwndSource.FromHwnd(helper.Handle);
        hwndSource.AddHook(WndProc);
        Win32.RegisterHotKey(helper.Handle, HOTKEY_F9, Win32.MOD_NOREPEAT, 0x78); // F9
        Win32.RegisterHotKey(helper.Handle, HOTKEY_F10, Win32.MOD_NOREPEAT, 0x79); // F10

        _initialized = true;
        RefreshTargetList();
    }

    private void RefreshTargetList()
    {
        CbTarget.Items.Clear();

        if (_isFullscreen)
        {
            LblTarget.Text = "选择显示器";
            _monitors = WindowEnumerator.EnumerateMonitors();
            foreach (var m in _monitors)
                CbTarget.Items.Add(m.DeviceName);
            if (_monitors.Count > 0)
                CbTarget.SelectedIndex = Math.Min(_settings.LastMonitorIndex, _monitors.Count - 1);
        }
        else
        {
            LblTarget.Text = "选择窗口";
            _windows = WindowEnumerator.EnumerateWindows();
            foreach (var w in _windows)
                CbTarget.Items.Add($"[{w.ProcessName}] {w.Title}");
            if (_windows.Count > 0)
                CbTarget.SelectedIndex = 0;
        }
    }

    private void RbMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _isFullscreen = RbFullscreen.IsChecked == true;
        RefreshTargetList();
    }

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new System.Windows.Forms.FolderBrowserDialog();
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            TxtOutputPath.Text = dialog.SelectedPath;
        }
    }

    private void BtnRecord_Click(object sender, RoutedEventArgs e)
    {
        StartRecording();
    }

    private void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        _recorder?.Stop();
    }

    /// <summary>供悬浮条调用的暂停/恢复方法</summary>
    public void TogglePause()
    {
        if (_recorder == null) return;
        if (_recorder.State == RecordingState.Recording)
            _recorder.Pause();
        else if (_recorder.State == RecordingState.Paused)
            _recorder.Resume();
    }

    /// <summary>供悬浮条调用的停止方法</summary>
    public void StopRecording()
    {
        _recorder?.Stop();
    }

    private void StartRecording()
    {
        if (_recorder != null && _recorder.State != RecordingState.Idle)
            return;

        // 获取目标句柄
        IntPtr targetHandle;
        bool isMonitor;
        if (_isFullscreen)
        {
            if (CbTarget.SelectedIndex < 0 || _monitors == null) return;
            targetHandle = _monitors[CbTarget.SelectedIndex].Handle;
            isMonitor = true;
        }
        else
        {
            if (CbTarget.SelectedIndex < 0 || _windows == null) return;
            targetHandle = _windows[CbTarget.SelectedIndex].Hwnd;
            isMonitor = false;
        }

        // 保存设置
        _settings.RecordSystemAudio = ChkSystemAudio.IsChecked == true;
        _settings.RecordMicrophone = ChkMicrophone.IsChecked == true;
        _settings.OutputFolder = TxtOutputPath.Text;
        _settings.LastMonitorIndex = CbTarget.SelectedIndex;
        SettingsService.Save(_settings);

        // 生成输出文件名
        string timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        string filename = $"电子牛马_{timestamp}.mp4";
        string outputPath = Path.Combine(_settings.OutputFolder, filename);

        // 创建录制管理器并启动
        _recorder = new RecorderManager(targetHandle, isMonitor, _settings);
        _recorder.StateChanged += OnStateChanged;
        _recorder.ElapsedChanged += OnElapsedChanged;
        _recorder.ErrorOccurred += OnError;
        _recorder.WarningOccurred += OnWarning;
        _recorder.RecordingCompleted += OnRecordingCompleted;

        if (_recorder.Start(outputPath))
        {
            BtnRecord.Visibility = Visibility.Collapsed;
            BtnStop.Visibility = Visibility.Visible;
        }
    }

    private void OnStateChanged(RecordingState state)
    {
        Dispatcher.Invoke(() =>
        {
            switch (state)
            {
                case RecordingState.Recording:
                    StatusDot.Fill = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0xF3, 0x8B, 0xA8));
                    TxtStatus.Text = "录制中";
                    // 录制时隐藏主窗口，避免被录进去
                    Hide();
                    break;
                case RecordingState.Paused:
                    StatusDot.Fill = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0xF9, 0xE2, 0x7A));
                    TxtStatus.Text = "已暂停";
                    Show();
                    break;
                case RecordingState.Stopping:
                    StatusDot.Fill = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0x89, 0xB4, 0xFA));
                    TxtStatus.Text = "正在保存...";
                    Show();
                    break;
                default:
                    StatusDot.Fill = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0x6C, 0x70, 0x86));
                    TxtStatus.Text = "就绪";
                    BtnRecord.Visibility = Visibility.Visible;
                    BtnStop.Visibility = Visibility.Collapsed;
                    Show();
                    break;
            }
        });
    }

    private void OnElapsedChanged(TimeSpan elapsed)
    {
        Dispatcher.Invoke(() =>
        {
            TxtStatus.Text = $"录制中  {elapsed:hh\\:mm\\:ss}";
        });
    }

    private void OnError(string message)
    {
        Dispatcher.Invoke(() =>
        {
            MessageBox.Show(message, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        });
    }

    private void OnWarning(string message)
    {
        Dispatcher.Invoke(() =>
        {
            MessageBox.Show(message, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        });
    }

    private void OnRecordingCompleted(string path)
    {
        Dispatcher.Invoke(() =>
        {
            // 打开保存文件夹
            try
            {
                if (_settings.OutputFolder != null && Directory.Exists(_settings.OutputFolder))
                    Process.Start("explorer.exe", _settings.OutputFolder);
            }
            catch { }
        });
    }

    // 全局热键处理
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == HOTKEY_F9)
            {
                if (_recorder == null || _recorder.State == RecordingState.Idle)
                    StartRecording();
                else if (_recorder.State == RecordingState.Recording || _recorder.State == RecordingState.Paused)
                    _recorder.Stop();
            }
            else if (id == HOTKEY_F10)
            {
                if (_recorder != null)
                {
                    if (_recorder.State == RecordingState.Recording)
                        _recorder.Pause();
                    else if (_recorder.State == RecordingState.Paused)
                        _recorder.Resume();
                }
            }
            handled = true;
        }
        return IntPtr.Zero;
    }

    protected override void OnClosed(EventArgs e)
    {
        var helper = new WindowInteropHelper(this);
        Win32.UnregisterHotKey(helper.Handle, HOTKEY_F9);
        Win32.UnregisterHotKey(helper.Handle, HOTKEY_F10);

        _recorder?.Dispose();
        SettingsService.Save(_settings);
        base.OnClosed(e);
    }
}
