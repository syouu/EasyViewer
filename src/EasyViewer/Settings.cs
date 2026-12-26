using System;
using System.IO;
using System.Text.Json;

namespace EasyViewer;

/// <summary>FR-5 配置项。</summary>
public sealed class AppSettings
{
    /// <summary>刷新间隔（毫秒）。FR-5.2 可选 500/1000/2000/2500/5000；默认 2.5 秒。</summary>
    public int RefreshIntervalMs { get; set; } = 2500;

    public bool ShowCpu { get; set; } = true;

    public bool ShowGpu { get; set; } = true;

    /// <summary>是否显示 CPU 占用率（新增，默认开启）。</summary>
    public bool ShowCpuUsage { get; set; } = true;

    /// <summary>是否显示 GPU 占用率（新增，默认开启）。</summary>
    public bool ShowGpuUsage { get; set; } = true;

    /// <summary>
    /// 显示位置：false=任务栏内（默认）；true=任务栏上方独立占位（AppBar，避免与任务栏按钮重叠）。
    /// </summary>
    public bool PlaceAboveTaskbar { get; set; }

    /// <summary>D5：开机自启默认开启。</summary>
    public bool AutoStart { get; set; } = true;

    public int OffsetXPx { get; set; }

    public int OffsetYPx { get; set; }

    /// <summary>GPU 高温提醒阈值（摄氏度）：超过后右下角弹窗，任务栏 GPU 温度变红。</summary>
    public int GpuAlertThresholdC { get; set; } = 85;

    public AppSettings Clone() => (AppSettings)MemberwiseClone();

    public AppSettings Sanitized()
    {
        var clone = Clone();
        clone.RefreshIntervalMs = clone.RefreshIntervalMs switch
        {
            < 500 => 500,
            > 5000 => 5000,
            _ => clone.RefreshIntervalMs,
        };
        clone.OffsetXPx = Math.Clamp(clone.OffsetXPx, -400, 400);
        clone.OffsetYPx = Math.Clamp(clone.OffsetYPx, -40, 40);
        clone.GpuAlertThresholdC = Math.Clamp(clone.GpuAlertThresholdC, 30, 110);
        return clone;
    }
}

/// <summary>
/// FR-5.1：优先写 exe 目录 <c>config\settings.json</c>（绿色版便携）；
/// 目录不可写时回落 <c>%AppData%\EasyViewer\settings.json</c>。损坏的配置回落默认值而非崩溃。
/// </summary>
public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private static string? _resolvedPath;

    public static string FilePath => _resolvedPath ??= ResolvePath();

    private static string ResolvePath()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "config", "settings.json");
        try
        {
            var dir = Path.GetDirectoryName(beside)!;
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".writable");
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return beside;
        }
        catch
        {
            var fallback = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "EasyViewer", "settings.json");
            try { Directory.CreateDirectory(Path.GetDirectoryName(fallback)!); } catch { }
            return fallback;
        }
    }

    public static AppSettings Load(out bool firstRun)
    {
        firstRun = false;

        try
        {
            if (!File.Exists(FilePath))
            {
                firstRun = true;
                return new AppSettings();
            }

            var json = File.ReadAllText(FilePath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            return settings?.Sanitized() ?? new AppSettings();
        }
        catch (Exception ex)
        {
            Log.Write("[配置] 读取失败，回落默认值: " + ex.Message);
            return new AppSettings();
        }
    }

    public static bool Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, JsonOptions));
            Log.Write("[配置] 已保存到 " + FilePath);
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("[配置] 保存失败: " + ex.Message);
            return false;
        }
    }
}
