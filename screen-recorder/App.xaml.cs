using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using ScreenRecorder.Services;

namespace ScreenRecorder;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
        {
            // 冒烟测试模式：无界面，主显示器录制 5 秒并自动验证输出
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = RunSmokeTest();
            return;
        }

        new MainWindow().Show();
    }

    private static string LogPath => Path.Combine(Path.GetTempPath(), "sr_smoke_test.log");

    // 控制台是否已重定向到日志文件（重定向后 Log 走 Console 即可，不再重复写文件）
    private static bool _consoleRedirected;

    private static void Log(string msg)
    {
        string line = $"[{DateTime.Now:HH:mm:ss.fff}] {msg}";
        Console.WriteLine(line);
        if (!_consoleRedirected)
        {
            try { File.AppendAllText(LogPath, line + Environment.NewLine); } catch { }
        }
    }

    private async Task RunSmokeTest()
    {
        string result = "FAIL";
        WgcCaptureSession session = null;
        AudioCaptureService audio = null;
        FfmpegPipe ffmpeg = null;
        Process tone = null;
        try
        {
            try { File.Delete(LogPath); } catch { }
            Log("冒烟测试开始");

            // 控制台重定向到日志文件：NAudio / WGC 等处的 Console 输出一并入档，便于定位问题
            try
            {
                var sw = new StreamWriter(LogPath, true) { AutoFlush = true };
                Console.SetOut(TextWriter.Synchronized(sw));
                _consoleRedirected = true;
            }
            catch { }

            // 1. 播放一段 440Hz 测试音，确保系统声音管道有数据
            try
            {
                tone = Process.Start(new ProcessStartInfo("ffplay",
                    "-nodisp -autoexit -loglevel quiet -f lavfi sine=frequency=440:duration=7")
                { UseShellExecute = false, CreateNoWindow = true });
                Log("测试音已启动");
            }
            catch (Exception ex) { Log($"ffplay 启动失败(忽略): {ex.Message}"); }

            // 2. 主显示器全屏录制 5 秒：系统声开、麦克风开（打不开时自动降级）、libx264、30fps
            var monitor = WindowEnumerator.EnumerateMonitors()[0];
            session = new WgcCaptureSession(monitor.Handle, true, 30);
            audio = new AudioCaptureService(true, true);

            string dir = Path.Combine(Path.GetTempPath(), "sr_smoke");
            Directory.CreateDirectory(dir);
            string outPath = Path.Combine(dir, $"smoke_{DateTime.Now:HHmmss}.mp4");

            // 先启动音频，才能拿到设备真实采样率（FFmpeg 启动前的少量音频包会被丢弃，属正常）
            audio.Start();
            Log($"音频捕获已启动: {audio.SystemSampleRate}Hz");

            ffmpeg = new FfmpegPipe(session.Width, session.Height, 30,
                true, audio.MicAvailable, false, outPath, audio.SystemSampleRate);
            ffmpeg.Start();
            Log("FFmpeg 已启动");
            audio.OnSystemAudioData += d => ffmpeg.WriteSystemAudio(d);
            session.OnFrame = f => ffmpeg.WriteVideoFrame(f);
            session.Start();
            Log("屏幕捕获已启动");
            Log($"录制中: {session.Width}x{session.Height} -> {outPath}");

            await Task.Delay(5000);

            session.Stop();
            audio.Stop();
            ffmpeg.Stop();
            Log("录制已停止，等待验证");

            // 3. 验证输出文件
            var fi = new FileInfo(outPath);
            Log($"文件大小: {fi.Length} bytes");
            if (!fi.Exists || fi.Length < 50_000)
                throw new Exception($"输出文件过小或不存在: {outPath}");

            string dur = Probe($"-v error -show_entries format=duration -of default=noprint_wrappers=1:nokey=1 \"{outPath}\"");
            // 防御：万一 ffprobe 仍输出 "duration=xxx" 形式，取 '=' 之后的部分
            if (!string.IsNullOrEmpty(dur) && dur.Contains('='))
                dur = dur.Substring(dur.LastIndexOf('=') + 1);
            Log($"时长: {dur?.Trim()}");
            if (!double.TryParse(dur?.Trim(), out double seconds) || seconds < 4 || seconds > 7)
                throw new Exception($"时长异常: {dur}");

            string streams = Probe($"-v error -show_entries stream=index,codec_type,codec_name,width,height -of csv \"{outPath}\"");
            Log($"流信息: {streams?.Trim()}");
            if (string.IsNullOrEmpty(streams) || !streams.Contains("video"))
                throw new Exception("没有视频流");
            if (!streams.Contains("audio"))
                Log("警告: 未检测到音频流（系统声音可能无数据）");

            result = "PASS";
        }
        catch (Exception ex)
        {
            Log($"失败: {ex}");
        }
        finally
        {
            try { tone?.Kill(); } catch { }
            try { session?.Dispose(); } catch { }
            try { audio?.Dispose(); } catch { }
            try { ffmpeg?.Dispose(); } catch { }
            Log($"SMOKE_RESULT={result}");
            Shutdown();
        }
    }

    private static string Probe(string args)
    {
        var p = Process.Start(new ProcessStartInfo("ffprobe", args)
        { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true });
        string s = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return s;
    }
}
