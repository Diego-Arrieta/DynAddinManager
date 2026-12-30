using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DynAddinManager.Core.Models;

namespace DynAddinManager.Core.Loading;

/// <summary>
/// Result of shadow-copying a single DLL or package folder into a versioned temporary directory.
/// </summary>
public sealed class ShadowCopyResult
{
    /// <summary>Root directory created for this revision's shadow copy.</summary>
    public required string ShadowRoot { get; init; }

    /// <summary>Directory containing the copied DLLs (for example <c>ShadowRoot\bin</c> or <c>ShadowRoot</c>).</summary>
    public required string AssemblyBaseDir { get; init; }

    /// <summary>Additional probing directories (for example <c>ShadowRoot\extra</c>).</summary>
    public required IReadOnlyList<string> AdditionalProbeDirs { get; init; }

    /// <summary>Shadow-copied primary node-library DLL paths.</summary>
    public required IReadOnlyList<string> PrimaryDllPaths { get; init; }

    /// <summary>Map from shadow DLL path back to the original source DLL path.</summary>
    public required IReadOnlyDictionary<string, string> ShadowToOriginalMap { get; init; }

    /// <summary>All files copied into the shadow directory.</summary>
    public required IReadOnlyList<string> AllCopiedFiles { get; init; }

    /// <summary>Deterministic SHA-256 hash of any customization XML files copied with this revision.</summary>
    public required string CustomizationHash { get; init; }
}

/// <summary>
/// Creates versioned shadow copies of managed targets so original build outputs are never locked
/// while preserving PDB symbols, XML documentation, and <c>*_DynamoCustomization.xml</c> files.
/// </summary>
public sealed class ShadowCopyManager
{
    private static readonly string[] CopiedBinExtensions = [".dll", ".pdb", ".xml", ".json", ".config"];
    private static readonly int[] RetryDelaysMs = [50, 100, 150, 200, 250, 300, 350, 400];

    /// <summary>Base directory containing all shadow copies.</summary>
    public string BaseDirectory { get; }

    /// <summary>Initializes a manager using the specified base folder (defaults to <c>%TEMP%\DynAddinManager\shadow</c>).</summary>
    public ShadowCopyManager(string? baseDirectory = null)
    {
        BaseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
            ? Path.Combine(Path.GetTempPath(), "DynAddinManager", "shadow")
            : Path.GetFullPath(baseDirectory);
    }

    /// <summary>
    /// Attempts to delete stale shadow-copy directories from previous sessions.
    /// Locked directories are silently skipped.
    /// </summary>
    public void CleanupStaleDirectories()
    {
        if (!Directory.Exists(BaseDirectory))
        {
            return;
        }

        foreach (var dir in Directory.GetDirectories(BaseDirectory))
        {
            TryDeleteDirectory(dir);
        }
    }

    /// <summary>
    /// Attempts to delete a specific shadow-copy directory after its ALC is unloaded.
    /// </summary>
    public static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Normal when a native DLL or PDB is still mapped by the OS/debugger.
        }
    }

    /// <summary>
    /// Creates a new versioned shadow copy of <paramref name="target"/> with retry/backoff for in-flight builds.
    /// </summary>
    public ShadowCopyResult CreateShadowCopy(ManagedTarget target, int revision)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (string.IsNullOrWhiteSpace(target.SourcePath))
        {
            throw new ArgumentException("Target source path cannot be empty.", nameof(target));
        }

        var safeName = SanitizeName(string.IsNullOrWhiteSpace(target.DisplayName)
            ? Path.GetFileNameWithoutExtension(target.SourcePath)
            : target.DisplayName);
        var shortId = target.Id.ToString("N")[..8];
        var revTag = $"rev_{revision.ToString(CultureInfo.InvariantCulture)}_{Guid.NewGuid().ToString("N")[..8]}";
        var shadowRoot = Path.Combine(BaseDirectory, $"{safeName}_{shortId}", revTag);

        Exception? lastError = null;
        for (var attempt = 0; attempt <= RetryDelaysMs.Length; attempt++)
        {
            try
            {
                if (Directory.Exists(shadowRoot))
                {
                    TryDeleteDirectory(shadowRoot);
                }

                return target.Kind == TargetKind.PackageFolder
                    ? CopyPackageFolder(target.SourcePath, shadowRoot)
                    : CopySingleDll(target.SourcePath, shadowRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
            {
                lastError = ex;
                TryDeleteDirectory(shadowRoot);
                if (attempt < RetryDelaysMs.Length)
                {
                    Thread.Sleep(RetryDelaysMs[attempt]);
                }
            }
        }

        throw new IOException(
            $"Failed to shadow-copy '{target.SourcePath}' after {RetryDelaysMs.Length + 1} attempts.",
            lastError);
    }

    private static ShadowCopyResult CopyPackageFolder(string sourceFolder, string shadowRoot)
    {
        var fullSource = Path.GetFullPath(sourceFolder);
        if (!Directory.Exists(fullSource))
        {
            throw new DirectoryNotFoundException($"Package folder not found: '{fullSource}'.");
        }

        var sourceBin = Path.Combine(fullSource, "bin");
        if (!Directory.Exists(sourceBin))
        {
            throw new DirectoryNotFoundException($"Package 'bin' folder not found: '{sourceBin}'.");
        }

        var originalPrimaryDlls = PackageManifest.ResolvePrimaryDllPaths(fullSource);
        if (originalPrimaryDlls.Count == 0)
        {
            throw new FileNotFoundException($"No loadable node-library DLLs found in '{sourceBin}'.");
        }

        var shadowBin = Path.Combine(shadowRoot, "bin");
        var shadowExtra = Path.Combine(shadowRoot, "extra");
        Directory.CreateDirectory(shadowBin);

        var copiedFiles = new List<string>();
        var customizationFiles = new List<string>();

        var pkgJson = Path.Combine(fullSource, "pkg.json");
        if (File.Exists(pkgJson))
        {
            var destPkg = Path.Combine(shadowRoot, "pkg.json");
            CopyFileShared(pkgJson, destPkg);
            copiedFiles.Add(destPkg);
        }

        CopyBinDirectory(sourceBin, shadowBin, copiedFiles, customizationFiles);

        var sourceExtra = Path.Combine(fullSource, "extra");
        var additionalProbeDirs = new List<string>();
        if (Directory.Exists(sourceExtra))
        {
            Directory.CreateDirectory(shadowExtra);
            additionalProbeDirs.Add(shadowExtra);

            foreach (var file in Directory.GetFiles(sourceExtra, "*", SearchOption.TopDirectoryOnly))
            {
                var fileName = Path.GetFileName(file);
                var ext = Path.GetExtension(file);
                if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
                    SharedHostAssemblies.IsHostShared(Path.GetFileNameWithoutExtension(file)))
                {
                    continue;
                }

                var destExtra = Path.Combine(shadowExtra, fileName);
                CopyFileShared(file, destExtra);
                copiedFiles.Add(destExtra);

                // Also copy customization XML files next to the DLLs so LibraryCustomizationServices resolves them directly.
                if (fileName.EndsWith("_DynamoCustomization.xml", StringComparison.OrdinalIgnoreCase))
                {
                    var destBinXml = Path.Combine(shadowBin, fileName);
                    CopyFileShared(file, destBinXml);
                    copiedFiles.Add(destBinXml);
                    customizationFiles.Add(destBinXml);
                }
            }
        }

        var primaryShadowDlls = new List<string>();
        var shadowToOriginal = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var orig in originalPrimaryDlls)
        {
            var shadowPath = Path.Combine(shadowBin, Path.GetFileName(orig));
            if (!File.Exists(shadowPath))
            {
                CopyFileShared(orig, shadowPath);
                copiedFiles.Add(shadowPath);
            }

            primaryShadowDlls.Add(shadowPath);
            shadowToOriginal[shadowPath] = orig;
        }

        return new ShadowCopyResult
        {
            ShadowRoot = shadowRoot,
            AssemblyBaseDir = shadowBin,
            AdditionalProbeDirs = additionalProbeDirs,
            PrimaryDllPaths = primaryShadowDlls,
            ShadowToOriginalMap = shadowToOriginal,
            AllCopiedFiles = copiedFiles,
            CustomizationHash = ComputeFilesHash(customizationFiles)
        };
    }

    private static ShadowCopyResult CopySingleDll(string sourceDllPath, string shadowRoot)
    {
        var fullSource = Path.GetFullPath(sourceDllPath);
        if (!File.Exists(fullSource))
        {
            throw new FileNotFoundException($"DLL not found: '{fullSource}'.", fullSource);
        }

        var sourceDir = Path.GetDirectoryName(fullSource)
            ?? throw new InvalidOperationException($"Cannot determine directory for '{fullSource}'.");

        Directory.CreateDirectory(shadowRoot);

        var copiedFiles = new List<string>();
        var customizationFiles = new List<string>();

        CopyBinDirectory(sourceDir, shadowRoot, copiedFiles, customizationFiles);

        var primaryShadowPath = Path.Combine(shadowRoot, Path.GetFileName(fullSource));
        if (!File.Exists(primaryShadowPath))
        {
            CopyFileShared(fullSource, primaryShadowPath);
            copiedFiles.Add(primaryShadowPath);
        }

        return new ShadowCopyResult
        {
            ShadowRoot = shadowRoot,
            AssemblyBaseDir = shadowRoot,
            AdditionalProbeDirs = [],
            PrimaryDllPaths = [primaryShadowPath],
            ShadowToOriginalMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [primaryShadowPath] = fullSource
            },
            AllCopiedFiles = copiedFiles,
            CustomizationHash = ComputeFilesHash(customizationFiles)
        };
    }

    private static void CopyBinDirectory(
        string sourceDir,
        string destDir,
        List<string> copiedFiles,
        List<string> customizationFiles)
    {
        foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            var ext = Path.GetExtension(file);
            var fileName = Path.GetFileName(file);
            var baseName = Path.GetFileNameWithoutExtension(file);

            if (!CopiedBinExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
                SharedHostAssemblies.IsHostShared(baseName))
            {
                continue;
            }

            if (ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase) &&
                SharedHostAssemblies.IsHostShared(baseName))
            {
                continue;
            }

            var destPath = Path.Combine(destDir, fileName);
            CopyFileShared(file, destPath);
            copiedFiles.Add(destPath);

            if (fileName.EndsWith("_DynamoCustomization.xml", StringComparison.OrdinalIgnoreCase))
            {
                customizationFiles.Add(destPath);
            }
        }

        // Preserve win-x64 native dependency folders if present.
        var runtimesWin = Path.Combine(sourceDir, "runtimes", "win-x64", "native");
        if (Directory.Exists(runtimesWin))
        {
            var destRuntimes = Path.Combine(destDir, "runtimes", "win-x64", "native");
            Directory.CreateDirectory(destRuntimes);
            foreach (var file in Directory.GetFiles(runtimesWin, "*", SearchOption.TopDirectoryOnly))
            {
                var destPath = Path.Combine(destRuntimes, Path.GetFileName(file));
                CopyFileShared(file, destPath);
                copiedFiles.Add(destPath);
            }
        }
    }

    private static void CopyFileShared(string sourcePath, string destinationPath)
    {
        using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
    }

    private static string ComputeFilesHash(IReadOnlyList<string> filePaths)
    {
        if (filePaths.Count == 0)
        {
            return "NONE";
        }

        var builder = new StringBuilder();
        foreach (var path in filePaths.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            builder.Append(Path.GetFileName(path)).Append('=');
            builder.Append(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
            builder.Append('\n');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            sb.Append(Array.IndexOf(invalid, ch) >= 0 || char.IsWhiteSpace(ch) ? '_' : ch);
        }

        var result = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(result) ? "target" : result;
    }
}
