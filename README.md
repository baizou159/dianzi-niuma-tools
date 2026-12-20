# 电子牛马工具箱 · dianzi-niuma-tools

三个 Windows 桌面小工具，都是日常做内容时自己攒下来的，用顺手了就开源出来，谁需要谁拿走。

| 工具 | 做什么 | 技术栈 |
| --- | --- | --- |
| [screen-recorder](screen-recorder) | 录屏，支持指定窗口或全屏，录制系统声音和麦克风，输出 MP4 | C# / WPF / Windows Graphics Capture / FFmpeg 管道 |
| [video-compressor](video-compressor) | 视频压缩，三档预设，优先用显卡硬件编码 | C# / WPF / FFmpeg（NVENC 优先，回退 x264） |
| [video-downloader](video-downloader) | 盯着剪贴板自动下载视频，B 站走 BBDown，其他站点走 yt-dlp | PowerShell |

## 环境要求

- Windows 10 版本 19041 及以上，或 Windows 11
- .NET 8 SDK（仅编译需要）
- **FFmpeg**：两个 C# 工具都调用 `ffmpeg.exe`，需要自己下载后放到程序同目录（本仓库不包含二进制文件）
  - 建议用 [gyan.dev](https://www.gyan.dev/ffmpeg/builds/) 的 release 版本，取 `bin\ffmpeg.exe`

## 编译

```powershell
dotnet build -c Release

# 打包成单文件 exe
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

把生成的 exe 和 `ffmpeg.exe` 放在同一个文件夹里即可运行，不需要安装。

## screen-recorder

用 Windows 自带的 Graphics Capture API 抓画面，画面和音频通过命名管道直接喂给 FFmpeg，几乎不占 CPU。可以选窗口录，也可以全屏录；系统声音和麦克风可以分别开关。

- 输出：H.264 MP4
- 依赖：`ffmpeg.exe`、Windows 10 1903+ 的 WGC 支持

## video-compressor

三档预设，按需选择画质和体积的平衡：

| 档位 | 分辨率 | 编码参数 | 大致体积 |
| --- | --- | --- | --- |
| 大文件（画质优先） | 原始分辨率 | NVENC CQ 18 / x264 CRF 18 | 与原片接近 |
| 中文件（平衡） | 原始分辨率 | NVENC CQ 23 / x264 CRF 23 | 约 45% |
| 小文件（体积最小） | 缩到 720p | NVENC CQ 32 + p5 / x264 CRF 28 | 约 20%~35% |

有 NVIDIA 显卡时自动走 `h264_nvenc`，没有则回退到 `libx264`。添加文件时会真的试压 3 秒来估算三档体积，不是按固定比例瞎猜。

## video-downloader

思路很简单：**复制链接或分享文字，程序自己识别剪贴板并开始下载**，下完继续等下一条。

```
video-downloader/
  bilibili/   B 站专用（BBDown）
  generic/    其他站点（yt-dlp，支持 1700+ 站点）
  start.bat   统一入口，菜单选择
```

需要自己准备：

- `bilibili/` 目录放 [BBDown.exe](https://github.com/nilaoda/BBDown/releases)
- `generic/` 目录放 [yt-dlp.exe](https://github.com/yt-dlp/yt-dlp/releases) 和 `ffmpeg.exe`

下载文件默认保存到各自目录下的 `downloads` 文件夹。

抖音、小红书这类需要登录的内容，`generic` 脚本会借用本机 Chrome 的 cookie，使用前先在 Chrome 里登录一次成功率更高。

## 已知限制

- 只支持 Windows
- 录屏工具依赖 Windows Graphics Capture，老系统（Win10 1809 以前）跑不了
- 视频压缩的硬件编码只在 NVIDIA 上测过，AMD/Intel 会回退到 CPU 编码，速度会慢
- 下载工具只是调度器，实际解析能力取决于 BBDown 和 yt-dlp；平台接口一变它们就可能失效，届时更新这两个工具即可
- 仅供个人备份和学习使用，请遵守各平台的服务条款与版权规定

## 许可

MIT，见 [LICENSE](LICENSE)。仓库里的 `DianZiNiuMa.ico` 是项目图标，随代码一并提供。
