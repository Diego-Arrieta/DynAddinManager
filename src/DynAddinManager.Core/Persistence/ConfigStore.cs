using System.Text.Json;
using System.Text.Json.Serialization;
using DynAddinManager.Core.Models;

namespace DynAddinManager.Core.Persistence;

/// <summary>
/// Reads and writes <see cref="ManagerConfig"/> atomically as JSON.
/// </summary>
public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Absolute path to the backing JSON configuration file.</summary>
    public string ConfigPath { get; }

    /// <summary>Initializes a store backed by the specified file path (defaults to <c>%AppData%\DynAddinManager\config.json</c>).</summary>
    public ConfigStore(string? configPath = null)
    {
        ConfigPath = string.IsNullOrWhiteSpace(configPath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "DynAddinManager",
                "config.json")
            : Path.GetFullPath(configPath);
    }

    /// <summary>Loads configuration from disk, returning defaults if missing or unreadable.</summary>
    public ManagerConfig Load()
    {
        if (!File.Exists(ConfigPath))
        {
            return new ManagerConfig();
        }

        try
        {
            var json = File.ReadAllText(ConfigPath);
            var config = JsonSerializer.Deserialize<ManagerConfig>(json, SerializerOptions) ?? new ManagerConfig();
            config.Targets ??= [];
            if (config.WatchDebounceMs < 100)
            {
                config.WatchDebounceMs = 450;
            }

            return config;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new ManagerConfig();
        }
    }

    /// <summary>Saves configuration atomically via a temporary file and move.</summary>
    public void Save(ManagerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var dir = Path.GetDirectoryName(ConfigPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = ConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var json = JsonSerializer.Serialize(config, SerializerOptions);
        File.WriteAllText(tempPath, json);

        if (File.Exists(ConfigPath))
        {
            File.Move(tempPath, ConfigPath, overwrite: true);
        }
        else
        {
            File.Move(tempPath, ConfigPath);
        }
    }
}
