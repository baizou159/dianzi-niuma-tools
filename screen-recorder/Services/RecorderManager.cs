using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ScreenRecorder.Interop;
using ScreenRecorder.Models;

namespace ScreenRecorder.Services;

/// <summary>
/// 录制状态
/// </summary>
public enum RecordingState
{
    Idle,
    Recording,
    Paused,
    Stopping
}

/// <summary>
/// 录制管理器 - 核心状态机编排
/// 负责：开始/暂停/恢复/停止，协调 WGC、音频、FFmpeg、悬浮条、热键
/// </summary>
public class RecorderManager : IDisposable
{
    private RecordingState _state = RecordingState.Idle;
    private WgcCaptureSession _captureSession;
    private AudioCaptureService _audioService;
    private FfmpegPipe _ffmpegPipe;
    private FloatingBarWindow _floatingBar;
    private readonly IntPtr _hwndOrMonitor;
    private readonly bool _isMonitor;
    private readonly AppSettings _settings;
    private DateTime _startTime;
    private TimeSpan _pausedDuration;
    private DateTime _pauseStartTime;

    /// <summary>状态变化通知</summary>
    public event Action<RecordingState> StateChanged;

    /// <summary>录制时长更新通知（每秒触发）</summary>
    public event Action<TimeSpan> ElapsedChanged;

    /// <summary>错误通知</summary>
    public event Action<string> ErrorOccurred;

    /// <summary>降级警告通知（不中断录制，如麦克风打不开自动改为仅系统声音）</summary>
    public event Action<string> WarningOccurred;

    /// <summary>录制完成通知</summary>
    public event Action<string> RecordingCompleted;

    public RecordingState State => _state;

    private Timer _elapsedTimer;

    /// <summary>
    /// 构造录制管理器
    /// </summary>
    /// <param name="hwndOrMonitor">窗口或显示器句柄</param>
    /// <param name="isMonitor">true=显示器, false=窗口</param>
    /// <param name="settings">应用设置</param>
    public RecorderManager(IntPtr hwndOrMonitor, bool isMonitor, AppSettings settings)
    {
        _hwndOrMonitor = hwndOrMonitor;
        _isMonitor = isMonitor;
        _settings = settings;
    }

    /// <summary>
    /// 开始录制
    /// </summary>
    public bool Start(string outputPath)
    {
        try
        {
            // 确保输出目录存在
            var dir = Path.GetDirectoryName(outputPath);
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            // 1. 创建 WGC 捕获会话
            _captureSession = new WgcCaptureSession(_hwndOrMonitor, _isMonitor, _settings.FrameRate);

            // 获取实际采样率（音频服务创建后才有）
            _audioService = new AudioCaptureService(_settings.RecordSystemAudio, _settings.RecordMicrophone);

            // 2. 先启动音频捕获，拿到设备真实采样率（FFmpeg 启动前的少量音频包会被丢弃）
            _audioService.Start();

            // 3. 创建 FFmpeg 管道（用真实采样率；麦克风以实际可用性为准，打开失败自动降级）
            bool micOn = _settings.RecordMicrophone && _audioService.MicAvailable;
            if (_settings.RecordMicrophone && !micOn)
                WarningOccurred?.Invoke("麦克风无法打开（可能被其他应用占用、受系统隐私设置限制或驱动不兼容），本次录制将不含麦克风。");
            int sysSampleRate = _settings.RecordSystemAudio ? _audioService.SystemSampleRate : 48000;
            _ffmpegPipe = new FfmpegPipe(
                _captureSession.Width,
                _captureSession.Height,
                _settings.FrameRate,
                _settings.RecordSystemAudio,
                micOn,
                _settings.UseNvenc,
                outputPath,
                sysSampleRate);

            // 4. 启动 FFmpeg 进程和管道（管道连接在后台线程等待，不会阻塞）
            _ffmpegPipe.Start();

            // 5. 设置音频数据回调
            _audioService.OnSystemAudioData += data => _ffmpegPipe.WriteSystemAudio(data);
            _audioService.OnMicAudioData += data => _ffmpegPipe.WriteMicAudio(data);

            // 6. 设置 WGC 帧回调
            _captureSession.OnFrame = frame => _ffmpegPipe.WriteVideoFrame(frame);
            _captureSession.SourceSizeChanged += () =>
            {
                // 源尺寸变化，自动停止
                Application.Current?.Dispatcher.Invoke(() =>
                {
                    ErrorOccurred?.Invoke("录制目标尺寸已变化，已自动停止录制。");
                    Stop();
                });
            };

            // 7. 启动捕获
            _captureSession.Start();

            // 8. 显示悬浮条
            Application.Current?.Dispatcher.Invoke(() =>
            {
                _floatingBar = new FloatingBarWindow();
                _floatingBar.Show();
                ElapsedChanged += _floatingBar.UpdateElapsed;
                StateChanged += (s) =>
                {
                    if (s == RecordingState.Paused)
                        _floatingBar.SetPaused(true);
                    else if (s == RecordingState.Recording)
                        _floatingBar.SetPaused(false);
                };
            });

            // 9. 开始计时
            _startTime = DateTime.Now;
            _pausedDuration = TimeSpan.Zero;
            _elapsedTimer = new Timer(_ =>
            {
                if (_state == RecordingState.Recording)
                {
                    var elapsed = DateTime.Now - _startTime - _pausedDuration;
                    Application.Current?.Dispatcher.Invoke(() =>
                    {
                        ElapsedChanged?.Invoke(elapsed);
                    });
                }
            }, null, 0, 500);

            _state = RecordingState.Recording;
            StateChanged?.Invoke(_state);

            return true;
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"启动录制失败: {ex.Message}");
            Cleanup();
            return false;
        }
    }

    /// <summary>
    /// 暂停录制
    /// </summary>
    public void Pause()
    {
        if (_state != RecordingState.Recording) return;

        _captureSession?.Pause();
        _pauseStartTime = DateTime.Now;
        _state = RecordingState.Paused;
        StateChanged?.Invoke(_state);
    }

    /// <summary>
    /// 恢复录制
    /// </summary>
    public void Resume()
    {
        if (_state != RecordingState.Paused) return;

        _captureSession?.Resume();
        _pausedDuration += DateTime.Now - _pauseStartTime;
        _state = RecordingState.Recording;
        StateChanged?.Invoke(_state);
    }

    /// <summary>
    /// 停止录制
    /// </summary>
    public void Stop()
    {
        if (_state == RecordingState.Idle || _state == RecordingState.Stopping) return;

        _state = RecordingState.Stopping;
        StateChanged?.Invoke(_state);

        string output = _ffmpegPipe != null ? null : null;
        var ffmpegPipe = _ffmpegPipe;

        // 在后台线程中停止
        Task.Run(() =>
        {
            try
            {
                _captureSession?.Stop();
                _audioService?.Stop();
                ffmpegPipe?.Stop();

                Application.Current?.Dispatcher.Invoke(() =>
                {
                    _floatingBar?.Close();
                    _floatingBar = null;
                });

                _state = RecordingState.Idle;
                StateChanged?.Invoke(_state);
                RecordingCompleted?.Invoke(null);
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke($"停止录制时出错: {ex.Message}");
            }
            finally
            {
                Cleanup();
            }
        });
    }

    private void Cleanup()
    {
        _elapsedTimer?.Dispose();
        _elapsedTimer = null;
        _captureSession?.Dispose();
        _captureSession = null;
        _audioService?.Dispose();
        _audioService = null;
        _ffmpegPipe?.Dispose();
        _ffmpegPipe = null;
    }

    public void Dispose()
    {
        Stop();
        Cleanup();
    }
}
