using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace ScreenRecorder;

public partial class FloatingBarWindow : Window
{
    private bool _isPaused = false;

    public FloatingBarWindow()
    {
        InitializeComponent();
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // 定位到屏幕底部中央
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - Width) / 2;
        Top = workArea.Bottom - Height - 20;

        // 注册到 RecorderManager 的事件
        // 通过 Application.MainWindow 获取主窗口
        if (Application.Current.MainWindow is MainWindow mainWindow)
        {
            // 找到 RecorderManager 并订阅
            // 简单方式：直接通过 MainWindow 的私有字段访问不到，用事件传过来
            // 这里改用 DispatcherTimer 更新
        }
    }

    /// <summary>
    /// 更新计时显示
    /// </summary>
    public void UpdateElapsed(TimeSpan elapsed)
    {
        TxtTimer.Text = elapsed.ToString(@"hh\:mm\:ss");
    }

    /// <summary>
    /// 设置暂停状态
    /// </summary>
    public void SetPaused(bool paused)
    {
        _isPaused = paused;
        BtnPause.Content = paused ? "▶" : "⏸";
        RecDot.Fill = paused
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF9, 0xE2, 0x7A))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF3, 0x8B, 0xA8));
    }

    private void BtnPause_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current.MainWindow is MainWindow mainWindow)
        {
            // 通过 MainWindow 暴露的 RecorderManager 操作
            mainWindow.TogglePause();
        }
    }

    private void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current.MainWindow is MainWindow mainWindow)
        {
            mainWindow.StopRecording();
        }
    }

    private void Window_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }
}
