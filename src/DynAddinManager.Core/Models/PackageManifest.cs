using System.Text.Json;
using System.Text.Json.Serialization;
using DynAddinManager.Core.Loading;

namespace DynAddinManager.Core.Models;

/// <summary>
/// Subset of Dynamo's <c>pkg.json</c> manifest required to discover and load package node libraries.
/// </summary>
public sealed class PackageManifest
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>Package name.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Package version string.</summary>
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    /// <summary>Package description.</summary>
    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// Raw <c>node_libraries</c> entries from <c>pkg.json</c> (assembly display names or simple names).
    /// </summary>
    [JsonPropertyName("node_libraries")]
    public List<string> NodeLibraries { get; set; } = [];

    /// <summary>
    /// Attempts to read and parse <c>pkg.json</c> from a package folder.
    /// </summary>
    public static bool TryLoadFromPackageFolder(string folder, out PackageManifest? manifest)
    {
        manifest = null;
        if (string.IsNullOrWhiteSpace(folder))
        {
            return false;
        }

        var manifestPath = Path.Combine(folder, "pkg.json");
        if (!File.Exists(manifestPath))
        {
            return false;
        }

        try
        {
            var json = File.ReadAllText(manifestPath);
            manifest = JsonSerializer.Deserialize<PackageManifest>(json, SerializerOptions);
            return manifest is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Extracts the simple assembly name from a <c>node_libraries</c> entry
    /// (for example <c>"D4C3D, Version=1.0.0.0, ..."</c> yields <c>"D4C3D"</c>).
    /// </summary>
    public static string ExtractSimpleAssemblyName(string nodeLibraryEntry)
    {
        if (string.IsNullOrWhiteSpace(nodeLibraryEntry))
        {
            return string.Empty;
        }

        var trimmed = nodeLibraryEntry.Trim();
        var commaIndex = trimmed.IndexOf(',');
        var name = commaIndex >= 0 ? trimmed[..commaIndex].Trim() : trimmed;
        if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            name = Path.GetFileNameWithoutExtension(name);
        }

        return name;
    }

    /// <summary>
    /// Resolves primary node-library DLL paths inside <c>&lt;folder&gt;\bin</c>.
    /// When <c>pkg.json</c> declares <c>node_libraries</c>, only matching DLLs are returned;
    /// otherwise all non-host DLLs in <c>bin\</c> are returned.
    /// </summary>
    public static IReadOnlyList<string> ResolvePrimaryDllPaths(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return [];
        }

        var binDir = Path.Combine(folder, "bin");
        if (!Directory.Exists(binDir))
        {
            return [];
        }

        if (TryLoadFromPackageFolder(folder, out var manifest) && manifest is not null && manifest.NodeLibraries.Count > 0)
        {
            var resolved = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in manifest.NodeLibraries)
            {
                var simpleName = ExtractSimpleAssemblyName(entry);
                if (string.IsNullOrWhiteSpace(simpleName))
                {
                    continue;
                }

                var candidate = Path.Combine(binDir, simpleName + ".dll");
                if (File.Exists(candidate) && seen.Add(Path.GetFullPath(candidate)))
                {
                    resolved.Add(Path.GetFullPath(candidate));
                }
            }

            if (resolved.Count > 0)
            {
                return resolved;
            }
        }

        return Directory.GetFiles(binDir, "*.dll", SearchOption.TopDirectoryOnly)
            .Where(path => !SharedHostAssemblies.IsHostShared(Path.GetFileNameWithoutExtension(path)))
            .Select(Path.GetFullPath)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
