using System.Text.Json;
using GlassdoorAutoApply.Models;

namespace GlassdoorAutoApply.Services;

public static class ConfigLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static AppConfig Load(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full))
        {
            var cfg = new AppConfig();
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, JsonSerializer.Serialize(cfg, JsonOptions));
            Console.WriteLine($"Created default config at: {full}");
            Console.WriteLine("Edit config.json (target role, location, notice period, expected CTC, relocation) and run again.");
            return cfg;
        }

        var json = File.ReadAllText(full);
        var cfgLoaded = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
        return cfgLoaded;
    }

    public static void SaveSample(string path)
    {
        var full = Path.GetFullPath(path);
        File.WriteAllText(full, JsonSerializer.Serialize(new AppConfig(), JsonOptions));
    }
}

