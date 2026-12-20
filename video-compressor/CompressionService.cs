using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace VideoCompressor
{
    public enum QualityPreset { Large, Medium, Small }

    public enum OutputFormat
    {
        MP4, MKV, WebM, MOV,       // 视频
        MP3, M4A, OGG, FLAC, WAV,  // 音频
        PDF                        // PDF 压缩
    }

    public class ConvertTask
    {
        public string InputPath { get; set; } = "";
        public string OutputPath { get; set; } = "";
        public QualityPreset Quality { get; set; }
        public OutputFormat Format { get; set; }
        public double Progress { get; set; }
        public string Status { get; set; } = "等待";
        public bool Completed { get; set; }
        public bool Failed { get; set; }
        public long OriginalSize { get; set; }
        public long OutputSize { get; set; }
        public bool IsAudioOnly { get; set; }
        public bool IsPdf { get; set; }
        public bool IsOffice { get; set; }
    }

    /// <summary>
    /// FFmpeg 编码服务 + Ghostscript PDF 压缩
    /// </summary>
    public class CompressionService
    {
        private readonly string _ffmpegPath;
        private readonly string _gsPath;
        private bool? _nvencAvailable;

        public CompressionService(string ffmpegPath, string gsPath = "")
        {
            _ffmpegPath = ffmpegPath;
            _gsPath = gsPath;
        }

        // ============ 硬件加速检测（冒烟测试：列编码器 + 实测 1 帧） ============
        public bool IsNvencAvailable
        {
            get
            {
                if (_nvencAvailable.HasValue) return _nvencAvailable.Value;
                // 1. 先检查编码器列表里有没有
                bool listed = false;
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = _ffmpegPath,
                        Arguments = "-hide_banner -encoders",
                        UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
                    };
                    using var p = Process.Start(psi)!;
                    string encoders = p.StandardOutput.ReadToEnd();
                    p.WaitForExit();
                    listed = encoders.Contains("h264_nvenc");
                }
                catch { _nvencAvailable = false; return false; }

                if (!listed) { _nvencAvailable = false; return false; }

                // 2. 实测编码 1 帧——驱动版本不够会在这步报 "Driver does not support"
                try
                {
                    var tmpOut = Path.Combine(Path.GetTempPath(), "vc_nvenc_probe.mp4");
                    try { if (File.Exists(tmpOut)) File.Delete(tmpOut); } catch { }
                    var psi = new ProcessStartInfo
                    {
                        FileName = _ffmpegPath,
                        Arguments = $"-hide_banner -f lavfi -i testsrc=duration=1:size=64x64:rate=1 -c:v h264_nvenc -preset p2 -cq 23 -pix_fmt yuv420p -y \"{tmpOut}\"",
                        UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true
                    };
                    using var p = Process.Start(psi)!;
                    p.StandardError.ReadToEnd();
                    p.WaitForExit();
                    bool ok = p.ExitCode == 0 && File.Exists(tmpOut) && new FileInfo(tmpOut).Length > 0;
                    try { if (File.Exists(tmpOut)) File.Delete(tmpOut); } catch { }
                    _nvencAvailable = ok;
                }
                catch { _nvencAvailable = false; }
                return _nvencAvailable.Value;
            }
        }

        // ============ CRF / 速度预设 ============
        public static int GetCrf(QualityPreset preset) => preset switch
        {
            QualityPreset.Large => 18,
            QualityPreset.Medium => 23,
            QualityPreset.Small => 28,
            _ => 23
        };

        /// <summary>视频编码的量化参数——NVENC 的 cq 与 x264 的 crf 刻度不同，需分别给值</summary>
        private static int GetVideoCrf(QualityPreset preset, bool nvenc) => preset switch
        {
            QualityPreset.Large => 18,
            QualityPreset.Medium => 23,
            QualityPreset.Small => nvenc ? 32 : 28,
            _ => 23
        };

        /// <summary>速度预设——小文件档用更慢的档换取压缩率</summary>
        public string GetVideoPreset(QualityPreset preset)
        {
            if (IsNvencAvailable)
                return preset == QualityPreset.Small ? "p5" : "p2"; // p2 求快，p5 压缩率更好
            return preset switch
            {
                QualityPreset.Large => "superfast",
                QualityPreset.Medium => "superfast",
                QualityPreset.Small => "medium", // ultrafast 同 CRF 下体积反而更大
                _ => "superfast"
            };
        }

        /// <summary>小文件档缩到 720p（横屏长边 1280，竖屏长边 720），更大则等比缩小，更小不动</summary>
        private static string? GetScaleFilter(QualityPreset preset)
            => preset == QualityPreset.Small
                ? "scale='if(gte(iw,ih),min(1280,iw),min(720,iw))':-2"
                : null;

        private static int GetAudioBitrateKbps(QualityPreset preset) => preset switch
        {
            QualityPreset.Large => 192,
            QualityPreset.Medium => 160,
            QualityPreset.Small => 128,
            _ => 160
        };

        public static string GetExtension(OutputFormat fmt) => fmt switch
        {
            OutputFormat.MP4 => ".mp4",
            OutputFormat.MKV => ".mkv",
            OutputFormat.WebM => ".webm",
            OutputFormat.MOV => ".mov",
            OutputFormat.MP3 => ".mp3",
            OutputFormat.M4A => ".m4a",
            OutputFormat.OGG => ".ogg",
            OutputFormat.FLAC => ".flac",
            OutputFormat.WAV => ".wav",
            OutputFormat.PDF => ".pdf",
            _ => ".mp4"
        };

        public static string BuildOutputPath(string input, OutputFormat fmt, QualityPreset preset)
        {
            string dir = Path.GetDirectoryName(input) ?? ".";
            string name = Path.GetFileNameWithoutExtension(input);
            string sizeTag = preset switch
            {
                QualityPreset.Large => "大文件",
                QualityPreset.Medium => "中文件",
                QualityPreset.Small => "小文件",
                _ => ""
            };
            return Path.Combine(dir, $"{name}_{sizeTag}{GetExtension(fmt)}");
        }

        // ============ ffprobe：取源文件信息 ============
        private (double durationSec, long totalBitrate, bool hasVideo, bool hasAudio) Probe(string input)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = _ffmpegPath,
                    Arguments = $"-i \"{input}\" 2>&1",
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi)!;
                string output = p.StandardError.ReadToEnd();
                p.WaitForExit();

                double duration = 0;
                var m = Regex.Match(output, @"Duration: (\d+):(\d+):(\d+\.\d+)");
                if (m.Success)
                    duration = int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60
                               + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);

                long bitrate = 0;
                var bm = Regex.Match(output, @"bitrate:\s*(\d+)");
                if (bm.Success) bitrate = long.Parse(bm.Groups[1].Value);

                bool hasVideo = output.Contains("Stream #") && output.Contains("Video:");
                bool hasAudio = output.Contains("Stream #") && output.Contains("Audio:");

                return (duration, bitrate * 1000L, hasVideo, hasAudio);
            }
            catch { return (0, 0, false, false); }
        }

        // ============ 预估输出大小（视频按真实参数试压采样后外推） ============
        public (long large, long medium, long small) EstimateSizes(string input, OutputFormat fmt)
        {
            try
            {
                var (duration, bitrate, hasVideo, hasAudio) = Probe(input);
                long original = new FileInfo(input).Length;

                // PDF / 纯音频不走视频采样，沿用比例估算
                if (fmt == OutputFormat.PDF || !hasVideo || duration <= 0)
                    return EstimateFromRatio(original);

                long large = EstimateBySample(input, duration, hasAudio, QualityPreset.Large, fmt, original);
                long medium = EstimateBySample(input, duration, hasAudio, QualityPreset.Medium, fmt, original);
                long small = EstimateBySample(input, duration, hasAudio, QualityPreset.Small, fmt, original);
                return (large, medium, small);
            }
            catch { return EstimateFromRatio(new FileInfo(input).Length); }
        }

        /// <summary>用该档位的真实编码参数试压 3 秒，按时长等比外推，再加上音频理论体积</summary>
        private long EstimateBySample(string input, double duration, bool hasAudio,
            QualityPreset preset, OutputFormat fmt, long original)
        {
            double sampleSec = Math.Min(3.0, duration);
            double offset = Math.Max(0, (duration - sampleSec) * 0.3); // 避开片头黑场/静止画面
            string tmp = Path.Combine(Path.GetTempPath(), $"vc_est_{Guid.NewGuid():N}.mp4");
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.Append($"-hide_banner -ss {offset.ToString("0.###", CultureInfo.InvariantCulture)} ");
                sb.Append($"-t {sampleSec.ToString("0.###", CultureInfo.InvariantCulture)} ");
                sb.Append($"-i \"{input}\" ");
                sb.Append(BuildVideoCodecArgs(preset, fmt, false));
                sb.Append($"-an -y \"{tmp}\"");

                var psi = new ProcessStartInfo
                {
                    FileName = _ffmpegPath,
                    Arguments = sb.ToString(),
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using var p = Process.Start(psi)!;
                p.StandardError.ReadToEnd();
                p.WaitForExit();

                if (p.ExitCode != 0 || !File.Exists(tmp))
                    return (long)(original * RatioOf(preset));

                double videoBytes = new FileInfo(tmp).Length * (duration / sampleSec);
                double audioBytes = hasAudio ? GetAudioBitrateKbps(preset) * 1000.0 / 8 * duration : 0;
                long est = (long)((videoBytes + audioBytes) * 1.02);
                return Math.Clamp(est, 64 * 1024, original * 4);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        private static double RatioOf(QualityPreset preset) => preset switch
        {
            QualityPreset.Large => 0.75,
            QualityPreset.Medium => 0.45,
            QualityPreset.Small => 0.28,
            _ => 0.45
        };

        private static (long, long, long) EstimateFromRatio(long original)
            => ((long)(original * 0.75), (long)(original * 0.45), (long)(original * 0.28));

        public static string FormatSize(long bytes)
        {
            if (bytes <= 0) return "?";
            if (bytes >= 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024 / 1024:F2}GB";
            if (bytes >= 1024L * 1024) return $"{bytes / 1024.0 / 1024:F1}MB";
            if (bytes >= 1024) return $"{bytes / 1024.0:F1}KB";
            return $"{bytes}B";
        }

        // ============ 构建 FFmpeg 参数 ============
        /// <summary>只负责视频/音频编码参数（缩放、编码器、码率），供正式转码与采样预估共用</summary>
        private string BuildVideoCodecArgs(QualityPreset preset, OutputFormat fmt, bool includeAudio)
        {
            bool nvenc = IsNvencAvailable;
            int q = GetVideoCrf(preset, nvenc);
            string speed = GetVideoPreset(preset);
            var sb = new System.Text.StringBuilder();

            var vf = GetScaleFilter(preset);
            if (vf != null) sb.Append($"-vf \"{vf}\" ");

            switch (fmt)
            {
                case OutputFormat.WebM:
                    sb.Append($"-c:v libvpx-vp9 -crf {q} -b:v 0 -deadline good ");
                    if (includeAudio) sb.Append("-c:a libopus -b:a 192k ");
                    break;
                default:
                    // MP4/MKV/MOV
                    if (nvenc)
                        sb.Append($"-c:v h264_nvenc -preset {speed} -cq {q} -pix_fmt yuv420p ");
                    else
                        sb.Append($"-c:v libx264 -preset {speed} -crf {q} -pix_fmt yuv420p ");
                    if (includeAudio) sb.Append($"-c:a aac -b:a {GetAudioBitrateKbps(preset)}k ");
                    break;
            }
            return sb.ToString();
        }

        public string BuildVideoArgs(string input, string output, QualityPreset preset, OutputFormat fmt)
        {
            var args = new System.Text.StringBuilder();
            args.Append($"-hide_banner -i \"{input}\" -map_metadata 0 -movflags +faststart -y ");
            args.Append(BuildVideoCodecArgs(preset, fmt, true));
            args.Append($"\"{output}\"");
            return args.ToString();
        }

        public string BuildAudioArgs(string input, string output, QualityPreset preset, OutputFormat fmt)
        {
            int crf = GetCrf(preset);
            var args = new System.Text.StringBuilder();
            args.Append($"-hide_banner -i \"{input}\" -vn -y ");

            switch (fmt)
            {
                case OutputFormat.MP3:
                    args.Append($"-c:a libmp3lame -q:a {crf} ");
                    break;
                case OutputFormat.M4A:
                    args.Append($"-c:a aac -b:a {Math.Clamp(256 - crf * 5, 64, 256)}k ");
                    break;
                case OutputFormat.OGG:
                    args.Append($"-c:a libvorbis -q:a {Math.Clamp(10 - crf / 3, 1, 10)} ");
                    break;
                case OutputFormat.FLAC:
                    args.Append("-c:a flac -compression_level 8 ");
                    break;
                case OutputFormat.WAV:
                    args.Append("-c:a pcm_s16le ");
                    break;
                default:
                    args.Append($"-c:a aac -b:a 192k ");
                    break;
            }
            args.Append($"\"{output}\"");
            return args.ToString();
        }

        // ============ Ghostscript PDF 压缩 ============
        private string? FindGhostscript()
        {
            if (!string.IsNullOrEmpty(_gsPath) && File.Exists(_gsPath)) return _gsPath;
            try
            {
                foreach (var name in new[] { "gswin64c", "gs", "gswin32c" })
                {
                    var psi = new ProcessStartInfo { FileName = "where", Arguments = name, UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
                    using var p = Process.Start(psi)!;
                    string path = p.StandardOutput.ReadLine()?.Trim() ?? "";
                    p.WaitForExit();
                    if (File.Exists(path)) return path;
                }
            }
            catch { }
            foreach (var dir in new[] { @"C:\Program Files\gs", @"C:\Program Files (x86)\gs" })
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var bin in Directory.GetDirectories(dir))
                {
                    string gs = Path.Combine(bin, "bin", "gswin64c.exe");
                    if (File.Exists(gs)) return gs;
                }
            }
            return null;
        }

        public string? GhostscriptPath => FindGhostscript();

        private string BuildPdfArgs(string input, string output, QualityPreset preset)
        {
            string dpdf = preset switch
            {
                QualityPreset.Large => "/prepress",  // 彩色印刷
                QualityPreset.Medium => "/ebook",   // 屏幕阅读
                QualityPreset.Small => "/screen",   // 最小体积
                _ => "/ebook"
            };
            return $"-sDEVICE=pdfwrite -dCompatibilityLevel=1.4 -dPDFSETTINGS={dpdf} -dNOPAUSE -dQUIET -dBATCH -sOutputFile=\"{output}\" \"{input}\"";
        }

        // ============ 统一转码入口 ============
        public async Task ConvertAsync(ConvertTask task, IProgress<double> progress, CancellationToken ct)
        {
            task.Status = "准备中";
            task.Progress = 0;

            // PDF 走 Ghostscript
            if (task.IsPdf || task.Format == OutputFormat.PDF)
            {
                var gs = GhostscriptPath;
                if (gs == null) { task.Failed = true; task.Status = "未检测到 Ghostscript"; return; }
                await RunProcessAsync(gs, BuildPdfArgs(task.InputPath, task.OutputPath, task.Quality), task, progress, ct, pdfMode: true);
                return;
            }

            // 音频走纯音频编码
            if (task.IsAudioOnly || IsAudioExtension(task.InputPath))
            {
                string args = BuildAudioArgs(task.InputPath, task.OutputPath, task.Quality, task.Format);
                await RunProcessAsync(_ffmpegPath, args, task, progress, ct);
                return;
            }

            // 视频
            string vargs = BuildVideoArgs(task.InputPath, task.OutputPath, task.Quality, task.Format);
            await RunProcessAsync(_ffmpegPath, vargs, task, progress, ct);
        }

        private bool IsAudioExtension(string path)
        {
            var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".wma", ".aiff" };
            return exts.Contains(Path.GetExtension(path));
        }

        private async Task RunProcessAsync(string exe, string args, ConvertTask task, IProgress<double> progress,
            CancellationToken ct, bool pdfMode = false)
        {
            double duration = pdfMode ? EstimatePdfDuration(task.OriginalSize) : Probe(task.InputPath).durationSec;

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi)!;
            task.Status = "转码中";

            var stderrSb = new System.Text.StringBuilder();
            var reader = Task.Run(() =>
            {
                string? line;
                while ((line = process.StandardError.ReadLine()) != null)
                {
                    if (ct.IsCancellationRequested) return;
                    stderrSb.AppendLine(line);
                    if (pdfMode) continue;
                    var m = Regex.Match(line, @"time=(\d+):(\d+):(\d+\.\d+)");
                    if (m.Success && duration > 0)
                    {
                        int h = int.Parse(m.Groups[1].Value);
                        int min = int.Parse(m.Groups[2].Value);
                        double s = double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                        double current = h * 3600 + min * 60 + s;
                        double pct = Math.Min(100, current / duration * 100);
                        task.Progress = pct;
                        progress.Report(pct);
                    }
                }
            });

            try { await Task.Run(() => process.WaitForExit(), ct); }
            catch (OperationCanceledException) { try { process.Kill(); } catch { } throw; }

            await reader;

            if (process.ExitCode == 0 && File.Exists(task.OutputPath) && new FileInfo(task.OutputPath).Length > 0)
            {
                task.Progress = 100;
                task.Completed = true;
                task.Status = "完成";
                task.OutputSize = new FileInfo(task.OutputPath).Length;
            }
            else
            {
                task.Failed = true;
                task.Status = ExtractFfmpegError(stderrSb.ToString());
            }
        }

        private static string ExtractFfmpegError(string stderr)
        {
            if (string.IsNullOrEmpty(stderr)) return "失败";
            if (stderr.Contains("nvenc") && stderr.Contains("driver", StringComparison.OrdinalIgnoreCase))
                return "失败: NVIDIA 驱动版本过旧，建议更新到 610+";
            if (stderr.Contains("nvenc") && stderr.Contains("does not support"))
                return "失败: NVIDIA 驱动与 FFmpeg API 不兼容";
            if (stderr.Contains("Cannot load libnvidia-encode"))
                return "失败: 未检测到 NVIDIA GPU";
            if (stderr.Contains("Error while opening encoder"))
                return "失败: 编码器初始化失败";
            if (stderr.Contains("Invalid data found"))
                return "失败: 源文件可能已损坏或不完整";
            if (stderr.Contains("File exists"))
                return "失败: 输出文件已被占用或只读";
            var m = Regex.Match(stderr, @"\[error\]\s*(.+)", RegexOptions.IgnoreCase);
            if (m.Success) return "失败: " + m.Groups[1].Value.Trim();
            // 取最后一个 Error 行
            var lastError = stderr.Split('\n').LastOrDefault(l => l.Contains("Error") || l.Contains("error"))?.Trim();
            if (!string.IsNullOrEmpty(lastError)) return "失败: " + lastError.Substring(0, Math.Min(80, lastError.Length));
            return "失败";
        }

        private static double EstimatePdfDuration(long size) => Math.Clamp(size / 5_000_000.0 * 30, 10, 300);

        /// <summary>判断文件类型</summary>
        public static (bool video, bool audio, bool pdf, bool office) DetectType(string path)
        {
            var ext = Path.GetExtension(path).ToLower();
            var videoExts = new HashSet<string> { ".mp4", ".mkv", ".mov", ".avi", ".webm", ".flv", ".wmv", ".m4v", ".ts", ".m2ts", ".3gp" };
            var audioExts = new HashSet<string> { ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".wma", ".aiff" };
            var officeExts = new HashSet<string> { ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".docm", ".xlsm", ".pptm" };
            return (videoExts.Contains(ext), audioExts.Contains(ext), ext == ".pdf", officeExts.Contains(ext));
        }
    }
}
