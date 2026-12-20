using System;
using System.IO;
using System.Text.Json;
using ScreenRecorder.Models;

namespace ScreenRecorder.Services;

/// <summary>
/// 设置持久化服务，JSON 格式存储到 %APPDATA%\DianZiNiuMa\settings.json
/// </summary>
public static class SettingsService
{
    private static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "DianZiNiuMa");

    private static readonly string SettingsPath = Path.Combine(SettingsDir, "settings.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = null
    };

    /// <summary>加载设置，如果文件不存在则返回默认设置</summary>
    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                return JsonSerializer.Deserialize<AppSettings>(json, JsonOpts) ?? new AppSettings();
            }
        }
        catch { }

        var settings = new AppSettings();
        // 默认保存到 用户视频文件夹\电子牛马\
        settings.OutputFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            "电子牛马");
        return settings;
    }

    /// <summary>保存设置</summary>
    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            var json = JsonSerializer.Serialize(settings, JsonOpts);
            File.WriteAllText(SettingsPath, json);
        }
        catch { }
    }
}
