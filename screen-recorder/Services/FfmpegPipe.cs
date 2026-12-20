using System;
using System.Diagnostics;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenRecorder.Services;

/// <summary>
/// FFmpeg 进程管理 + 命名管道服务
/// 负责构建 FFmpeg 命令行、启动进程、管理命名管道
/// </summary>
public class FfmpegPipe : IDisposable
{
    private Process _process;
    private readonly string _guid;
    private NamedPipeServerStream _videoPipe;
    private NamedPipeServerStream _sysAudioPipe;
    private NamedPipeServerStream _micAudioPipe;
    private readonly int _width;
    private readonly int _height;
    private readonly int _frameRate;
    private readonly bool _recordSystemAudio;
    private readonly bool _recordMicrophone;
    private readonly bool _useNvenc;
    private readonly string _outputPath;
    private readonly int _systemSampleRate;

    // 管道名称
    public string VideoPipeName => $"sr_video_{_guid}";
    public string SysAudioPipeName => $"sr_sys_{_guid}";
    public string MicAudioPipeName => $"sr_mic_{_guid}";

    public NamedPipeServerStream VideoPipe => _videoPipe;
    public NamedPipeServerStream SysAudioPipe => _sysAudioPipe;
    public NamedPipeServerStream MicAudioPipe => _micAudioPipe;

    /// <summary>
    /// 构造 FFmpeg 管道服务
    /// </summary>
    /// <param name="width">视频宽度</param>
    /// <param name="height">视频高度</param>
    /// <param name="frameRate">帧率</param>
    /// <param name="recordSystemAudio">是否录制系统声音</param>
    /// <param name="recordMicrophone">是否录制麦克风</param>
    /// <param name="useNvenc">是否使用 NVENC 硬件编码</param>
    /// <param name="outputPath">输出文件路径</param>
    /// <param name="systemSampleRate">系统声音采样率（WASAPI loopback 实际值）</param>
    public FfmpegPipe(int width, int height, int frameRate,
        bool recordSystemAudio, bool recordMicrophone,
        bool useNvenc, string outputPath, int systemSampleRate = 48000)
    {
        _width = width;
        _height = height;
        _frameRate = frameRate;
        _recordSystemAudio = recordSystemAudio;
        _recordMicrophone = recordMicrophone;
        _useNvenc = useNvenc;
        _outputPath = outputPath;
        _systemSampleRate = systemSampleRate;
        _guid = Guid.NewGuid().ToString("N");
    }

    /// <summary>
    /// 启动 FFmpeg 进程并等待管道连接
    /// </summary>
    public void Start()
    {
        // 构建命令行参数
        var args = BuildCommandLine();
        Console.WriteLine($"[FFmpeg] 命令行: ffmpeg {args}");

        // 创建管道服务器
        _videoPipe = new NamedPipeServerStream(VideoPipeName, PipeDirection.Out, 1,
            PipeTransmissionMode.Byte, PipeOptions.None, 0, _width * _height * 4);

        if (_recordSystemAudio)
        {
            _sysAudioPipe = new NamedPipeServerStream(SysAudioPipeName, PipeDirection.Out, 1,
                PipeTransmissionMode.Byte, PipeOptions.None);
        }
        if (_recordMicrophone)
        {
            _micAudioPipe = new NamedPipeServerStream(MicAudioPipeName, PipeDirection.Out, 1,
                PipeTransmissionMode.Byte, PipeOptions.None);
        }

        // 启动 FFmpeg 进程
        var psi = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        _process = Process.Start(psi)!;

        // 异步读取 stderr 用于调试
        _ = Task.Run(async () =>
        {
            try
            {
                while (!_process.HasExited)
                {
                    var line = await _process.StandardError.ReadLineAsync();
                    if (line != null)
                        Console.WriteLine($"[FFmpeg] {line}");
                }
            }
            catch { }
        });

        // 等待管道连接 —— 必须在后台线程进行：
        // ffmpeg 按输入顺序打开管道（先视频后音频），若在这里同步等待全部连接，
        // 而 ffmpeg 又要等视频数据才会去打开后面的音频管道，双方互等形成死锁。
        // 写入方（WriteVideoFrame 等）已用 IsConnected 保护，未连接前丢弃数据即可。
        _ = Task.Run(() =>
        {
            try
            {
                Console.WriteLine("[FFmpeg] 等待视频管道连接...");
                _videoPipe.WaitForConnection();
                Console.WriteLine("[FFmpeg] 视频管道已连接");

                if (_sysAudioPipe != null)
                {
                    Console.WriteLine("[FFmpeg] 等待系统声管道连接...");
                    _sysAudioPipe.WaitForConnection();
                    Console.WriteLine("[FFmpeg] 系统声管道已连接");
                }

                if (_micAudioPipe != null)
                {
                    Console.WriteLine("[FFmpeg] 等待麦克风管道连接...");
                    _micAudioPipe.WaitForConnection();
                    Console.WriteLine("[FFmpeg] 麦克风管道已连接");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FFmpeg] 管道连接等待中止: {ex.Message}");
            }
        });
    }

    private string BuildCommandLine()
    {
        var sb = new System.Text.StringBuilder();

        // 视频输入
        sb.Append($"-f rawvideo -pixel_format bgra ");
        sb.Append($"-video_size {_width}x{_height} ");
        sb.Append($"-framerate {_frameRate} ");
        sb.Append($"-i \\\\.\\pipe\\{VideoPipeName}");

        // 音频输入（注意管道创建顺序：视频=0, 系统声=1, 麦克风=2）
        if (_recordSystemAudio)
        {
            sb.Append($" -f f32le -ch_layout stereo -ar {_systemSampleRate} ");
            sb.Append($"-i \\\\.\\pipe\\{SysAudioPipeName}");
        }
        if (_recordMicrophone)
        {
            sb.Append($" -f s16le -ch_layout stereo -ar 48000 ");
            sb.Append($"-i \\\\.\\pipe\\{MicAudioPipeName}");
        }

        // 映射和编码
        sb.Append(" -map 0:v");
        if (_recordMicrophone)
            sb.Append(" -map 2:a"); // 麦克风做主音轨
        if (_recordSystemAudio)
            sb.Append(" -map 1:a"); // 系统声做副音轨

        // 视频编码器
        if (_useNvenc)
        {
            sb.Append(" -c:v h264_nvenc -preset p4 -rc constqp -global_quality 20");
        }
        else
        {
            sb.Append(" -c:v libx264 -preset ultrafast -crf 20");
        }

        // 音频编码器
        sb.Append(" -c:a aac -b:a 192k");

        // 输出格式
        sb.Append($" -movflags +faststart -y \"{_outputPath}\"");

        return sb.ToString();
    }

    /// <summary>
    /// 向视频管道写入一帧 BGRA 数据
    /// </summary>
    public void WriteVideoFrame(byte[] frameData)
    {
        if (_videoPipe != null && _videoPipe.IsConnected)
        {
            try { _videoPipe.Write(frameData, 0, frameData.Length); }
            catch { }
        }
    }

    /// <summary>
    /// 向系统声音管道写入数据
    /// </summary>
    public void WriteSystemAudio(byte[] data)
    {
        if (_sysAudioPipe != null && _sysAudioPipe.IsConnected)
        {
            try { _sysAudioPipe.Write(data, 0, data.Length); }
            catch { }
        }
    }

    /// <summary>
    /// 向麦克风管道写入数据
    /// </summary>
    public void WriteMicAudio(byte[] data)
    {
        if (_micAudioPipe != null && _micAudioPipe.IsConnected)
        {
            try { _micAudioPipe.Write(data, 0, data.Length); }
            catch { }
        }
    }

    /// <summary>
    /// 停止 FFmpeg 进程并关闭管道
    /// </summary>
    public void Stop()
    {
        // 先关闭管道（让 FFmpeg 收到 EOF）
        try
        {
            _videoPipe?.Dispose();
            _sysAudioPipe?.Dispose();
            _micAudioPipe?.Dispose();
        }
        catch { }

        // 等待 FFmpeg 退出
        if (_process != null && !_process.HasExited)
        {
            _process.WaitForExit(10000);
            if (!_process.HasExited)
                _process.Kill(true);
        }
        _process?.Dispose();
    }

    public void Dispose()
    {
        Stop();
    }

    /// <summary>
    /// 探测 NVENC 是否可用
    /// </summary>
    public static bool DetectNvenc()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = "-f lavfi -i nullsrc=s=256x256:d=0.2 -c:v h264_nvenc -f null -",
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            var proc = Process.Start(psi);
            if (proc == null) return false;
            proc.WaitForExit(15000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
