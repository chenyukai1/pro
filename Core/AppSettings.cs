using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace PROChineseOverlay.Core;

public sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public double FontScale { get; set; } = 1.0;
    public bool UseAdaptiveColor { get; set; } = true;
    public bool OnlyWhenFocused { get; set; } = true;
    public int IntervalMs { get; set; } = 50;
    public string Engine { get; set; } = "rapid";

    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            var path = DefaultPath;
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded != null)
                {
                    loaded.FontScale = Math.Clamp(Math.Round(loaded.FontScale, 1), 0.6, 2.0);
                    return loaded;
                }
            }
        }
        catch
        {
            // 读取异常时安全回退默认配置
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(DefaultPath, json, Encoding.UTF8);
        }
        catch
        {
            // 忽略磁盘只读等保存异常
        }
    }
}
