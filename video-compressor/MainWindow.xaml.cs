using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace VideoCompressor
{
    public partial class MainWindow : Window
    {
        private readonly ObservableCollection<TaskItem> _tasks = new();
        private CompressionService? _service;
        private bool _compressing;

        public MainWindow()
        {
            InitializeComponent();
            TaskList.ItemsSource = _tasks;

            // 加载多巴胺图标
            try
            {
                string iconPath = Path.Combine(AppContext.BaseDirectory, "dopamine.ico");
                if (File.Exists(iconPath))
                    this.Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri(iconPath));
            }
            catch { }

            string ffmpeg = FindExe("ffmpeg") ?? "";
            string gs = FindExe("gswin64c") ?? "";

            if (!string.IsNullOrEmpty(ffmpeg))
            {
                _service = new CompressionService(ffmpeg, gs);
                string hw = _service.IsNvencAvailable ? " ｜ NVIDIA GPU 加速已启用 🚀" : "";
                string gsInfo = !string.IsNullOrEmpty(_service.GhostscriptPath) ? "" : "（PDF 压缩需 Ghostscript）";
                TxtHint.Text = $"就绪  ｜  ffmpeg: {Path.GetFileName(ffmpeg)}{hw}  ｜  {gsInfo}";
            }
            else
            {
                MessageBox.Show("未找到 ffmpeg.exe，请将 ffmpeg.exe 放在软件同目录下。", "提示",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            DropArea.MouseLeftButtonUp += (s, e) => PickFiles();
        }

        private string? FindExe(string name)
        {
            string local = Path.Combine(AppContext.BaseDirectory, name + ".exe");
            if (File.Exists(local)) return local;
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "where", Arguments = name,
                    UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
                };
                using var p = System.Diagnostics.Process.Start(psi)!;
                string path = p.StandardOutput.ReadLine()?.Trim() ?? "";
                p.WaitForExit();
                if (File.Exists(path)) return path;
            }
            catch { }
            return null;
        }

        private void PickFiles()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "所有支持的文件|*.mp4;*.mkv;*.mov;*.avi;*.webm;*.flv;*.wmv;*.m4v;*.mp3;*.wav;*.flac;*.aac;*.ogg;*.m4a;*.wma;*.pdf|视频文件|*.mp4;*.mkv;*.mov;*.avi;*.webm;*.flv;*.wmv;*.m4v|音频文件|*.mp3;*.wav;*.flac;*.aac;*.ogg;*.m4a;*.wma|PDF 文件|*.pdf|所有文件|*.*",
                Multiselect = true, Title = "选择文件"
            };
            if (dlg.ShowDialog() == true) AddFiles(dlg.FileNames);
        }

        private void Window_DragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effects = DragDropEffects.Copy;
            else e.Effects = DragDropEffects.None;
            e.Handled = true;
        }

        private void Window_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            {
                var supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { ".mp4", ".mkv", ".mov", ".avi", ".webm", ".flv", ".wmv", ".m4v", ".ts", ".m2ts", ".3gp",
                  ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".wma", ".aiff",
                  ".pdf",
                  ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".docm", ".xlsm", ".pptm" };
                var filtered = files.Where(f => supported.Contains(Path.GetExtension(f))).ToArray();
                if (filtered.Length > 0) AddFiles(filtered);
            }
        }

        private async void AddFiles(string[] files)
        {
            SettingsPanel.Visibility = Visibility.Visible;
            TxtHint.Text = "正在试压采样，估算三档体积…";

            // 用 Task.Run 做预估，避免卡 UI
            var result = await Task.Run(() =>
            {
                var list = new List<TaskItem>();
                foreach (var f in files)
                {
                    var t = CompressionService.DetectType(f);
                    var fi = new FileInfo(f);
                    string icon = t.video ? "🎬" : t.audio ? "🎵" : t.pdf ? "📄" : t.office ? "📊" : "📦";
                    long estL = fi.Length, estM = fi.Length, estS = fi.Length;

                    if (_service != null && (t.video || t.audio || t.pdf))
                    {
                        try
                        {
                            var (l, m, s) = _service.EstimateSizes(f, OutputFormat.MP4);
                            estL = l; estM = m; estS = s;
                        }
                        catch { }
                    }

                    list.Add(new TaskItem
                    {
                        InputPath = f,
                        InputName = Path.GetFileName(f),
                        OriginalSize = fi.Length,
                        OriginalSizeText = $"原始 {CompressionService.FormatSize(fi.Length)}",
                        Icon = icon,
                        EstLarge = CompressionService.FormatSize(estL),
                        EstMedium = CompressionService.FormatSize(estM),
                        EstSmall = CompressionService.FormatSize(estS),
                        IsVideo = t.video,
                        IsAudioOnly = t.audio,
                        IsPdf = t.pdf,
                        IsOffice = t.office,
                        Progress = 0,
                        StatusText = t.office ? "暂不支持办公文档" : "等待"
                    });
                }
                return list;
            });

            foreach (var item in result) _tasks.Add(item);
            TxtHint.Text = $"已添加 {_tasks.Count} 个文件  ｜  三档体积为真实试压采样预估";
        }

        private async void BtnStart_Click(object sender, RoutedEventArgs e)
        {
            if (_service == null)
            {
                MessageBox.Show("未找到 ffmpeg.exe，无法转换。", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            if (_tasks.Count == 0 || _compressing) return;

            var preset = (QualityPreset)Enum.Parse(typeof(QualityPreset),
                ((ComboBoxItem)CmbQuality.SelectedItem).Tag.ToString()!);
            var fmt = (OutputFormat)Enum.Parse(typeof(OutputFormat),
                ((ComboBoxItem)CmbFormat.SelectedItem).Tag.ToString()!);

            _compressing = true;
            int successCount = 0;
            int failCount = 0;
            int pending = _tasks.Count(t => !t.Completed && !t.IsOffice);

            // Ghostscript 检查
            if (fmt == OutputFormat.PDF && string.IsNullOrEmpty(_service.GhostscriptPath))
            {
                MessageBox.Show("PDF 压缩需要 Ghostscript。\n请安装 Ghostscript (https://ghostscript.com/) 或将 gswin64c.exe 放在软件同目录。",
                    "缺少 Ghostscript", MessageBoxButton.OK, MessageBoxImage.Warning);
                _compressing = false;
                return;
            }

            var sem = new SemaphoreSlim(2); // 限制并发 2 个
            var allTasks = new List<Task>();

            foreach (var item in _tasks.Where(t => !t.Completed && !t.IsOffice))
            {
                var capture = item;
                string output = CompressionService.BuildOutputPath(capture.InputPath, fmt, preset);
                capture.OutputPath = output;
                capture.StatusText = "准备中";
                capture.Progress = 0;

                var task = new ConvertTask
                {
                    InputPath = capture.InputPath,
                    OutputPath = output,
                    Quality = preset,
                    Format = fmt,
                    OriginalSize = capture.OriginalSize,
                    IsAudioOnly = capture.IsAudioOnly,
                    IsPdf = capture.IsPdf
                };

                allTasks.Add(Task.Run(async () =>
                {
                    await sem.WaitAsync();
                    try
                    {
                        var progress = new Progress<double>(p =>
                        {
                            capture.Progress = p;
                            capture.StatusText = $"转码中 {p:F0}%";
                        });
                        await _service.ConvertAsync(task, progress, CancellationToken.None);

                        if (task.Completed)
                        {
                            capture.Progress = 100;
                            capture.StatusText = "完成 ✓";
                            capture.Completed = true;
                            capture.OutputSize = task.OutputSize;
                            capture.SizeInfoText = $"↓ 输出 {CompressionService.FormatSize(task.OutputSize)}  压缩率 {(task.OriginalSize > 0 ? (task.OutputSize * 100.0 / task.OriginalSize).ToString("F0") : "?")}%";
                            Interlocked.Increment(ref successCount);
                        }
                        else
                        {
                            capture.StatusText = "失败 ✗";
                            Interlocked.Increment(ref failCount);
                        }
                    }
                    catch (Exception ex)
                    {
                        capture.StatusText = $"失败: {ex.Message}";
                        Interlocked.Increment(ref failCount);
                    }
                    finally
                    {
                        sem.Release();
                        TxtHint.Text = $"处理中…  成功 {successCount}  失败 {failCount}  并发 2";
                    }
                }));
            }

            await Task.WhenAll(allTasks);
            _compressing = false;

            TxtHint.Text = $"全部完成！成功 {successCount} 个，失败 {failCount} 个";
            if (successCount > 0)
            {
                string? dir = _tasks.FirstOrDefault(t => t.Completed)?.OutputPath;
                if (dir != null)
                {
                    string outDir = Path.GetDirectoryName(dir)!;
                    System.Diagnostics.Process.Start("explorer.exe", outDir);
                }
                MessageBox.Show($"转换完成！\n\n成功: {successCount} 个\n失败: {failCount} 个\n\n已自动打开输出文件夹。",
                    "完成", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
    }

    /// <summary>UI 绑定用的列表项</summary>
    public class TaskItem : INotifyPropertyChanged
    {
        private double _progress;
        private string _statusText = "";
        private string _outputPath = "";
        private long _outputSize;
        private bool _completed;
        private string _icon = "📦";
        private string _originalSizeText = "";
        private string _estLarge = "";
        private string _estMedium = "";
        private string _estSmall = "";
        private string _sizeInfoText = "";

        public string InputPath { get; set; } = "";
        public string InputName { get; set; } = "";
        public string OutputPath { get => _outputPath; set { _outputPath = value; OnChanged(); } }
        public double Progress { get => _progress; set { _progress = value; OnChanged(); } }
        public string StatusText { get => _statusText; set { _statusText = value; OnChanged(); } }
        public long OriginalSize { get; set; }
        public long OutputSize { get => _outputSize; set { _outputSize = value; OnChanged(); OnChanged(nameof(SizeInfo)); } }
        public bool Completed { get => _completed; set { _completed = value; OnChanged(); } }

        public string Icon { get => _icon; set { _icon = value; OnChanged(); } }
        public string OriginalSizeText { get => _originalSizeText; set { _originalSizeText = value; OnChanged(); } }
        public string EstLarge { get => _estLarge; set { _estLarge = value; OnChanged(); } }
        public string EstMedium { get => _estMedium; set { _estMedium = value; OnChanged(); } }
        public string EstSmall { get => _estSmall; set { _estSmall = value; OnChanged(); } }
        public string SizeInfoText { get => _sizeInfoText; set { _sizeInfoText = value; OnChanged(); } }
        public string SizeInfo => SizeInfoText;

        public bool IsVideo { get; set; }
        public bool IsAudioOnly { get; set; }
        public bool IsPdf { get; set; }
        public bool IsOffice { get; set; }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
