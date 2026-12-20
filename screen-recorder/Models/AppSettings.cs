using System;
using System.Text.Json;
using System.IO;

namespace ScreenRecorder.Models;

/// <summary>
/// 应用设置模型
/// </summary>
public class AppSettings
{
    /// <summary>保存目录</summary>
    public string OutputFolder { get; set; } = "";

    /// <summary>是否录制系统声音</summary>
    public bool RecordSystemAudio { get; set; } = true;

    /// <summary>是否录制麦克风</summary>
    public bool RecordMicrophone { get; set; } = false;

    /// <summary>上次选择的窗口标题</summary>
    public string LastWindowTitle { get; set; } = "";

    /// <summary>上次选择的显示器索引</summary>
    public int LastMonitorIndex { get; set; } = 0;

    /// <summary>帧率</summary>
    public int FrameRate { get; set; } = 60;

    /// <summary>NVENC 是否可用</summary>
    public bool UseNvenc { get; set; } = true;
}
