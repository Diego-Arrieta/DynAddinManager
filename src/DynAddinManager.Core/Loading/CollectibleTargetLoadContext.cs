using System.Reflection;
using System.Runtime.Loader;

namespace DynAddinManager.Core.Loading;

/// <summary>
/// Collectible <see cref="AssemblyLoadContext"/> that isolates a managed target and its private
/// dependencies while delegating shared runtime, Dynamo, and CAD/BIM host assemblies to
/// <see cref="AssemblyLoadContext.Default"/>.
/// </summary>
public sealed class CollectibleTargetLoadContext : AssemblyLoadContext
{
    private readonly string _shadowBaseDir;
    private readonly string[] _additionalProbeDirs;
    private readonly string[] _nativeProbeDirs;

    /// <summary>Directory from which primary assemblies are loaded.</summary>
    public string ShadowBaseDir => _shadowBaseDir;

    /// <summary>
    /// Creates a new collectible load context rooted at <paramref name="shadowBaseDir"/>.
    /// </summary>
    public CollectibleTargetLoadContext(
        string name,
        string shadowBaseDir,
        IEnumerable<string>? additionalProbeDirs = null)
        : base(name, isCollectible: true)
    {
        _shadowBaseDir = Path.GetFullPath(shadowBaseDir);
        _additionalProbeDirs = additionalProbeDirs?
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? [];

        _nativeProbeDirs =
        [
            _shadowBaseDir,
            Path.Combine(_shadowBaseDir, "runtimes", "win-x64", "native")
        ];
    }

    /// <summary>
    /// Loads a primary or private dependency DLL from the shadow directory into this collectible ALC.
    /// </summary>
    public Assembly LoadPrimaryAssembly(string shadowDllPath)
    {
        var fullPath = Path.GetFullPath(shadowDllPath);
        return LoadFromAssemblyPath(fullPath);
    }

    /// <inheritdoc />
    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (string.IsNullOrWhiteSpace(assemblyName.Name))
        {
            return null;
        }

        if (SharedHostAssemblies.IsHostShared(assemblyName.Name))
        {
            return null;
        }

        var candidate = Path.Combine(_shadowBaseDir, assemblyName.Name + ".dll");
        if (File.Exists(candidate))
        {
            return LoadFromAssemblyPath(candidate);
        }

        foreach (var probeDir in _additionalProbeDirs)
        {
            var extraCandidate = Path.Combine(probeDir, assemblyName.Name + ".dll");
            if (File.Exists(extraCandidate))
            {
                return LoadFromAssemblyPath(extraCandidate);
            }
        }

        return null;
    }

    /// <inheritdoc />
    protected override nint LoadUnmanagedDll(string unmanagedDllName)
    {
        if (string.IsNullOrWhiteSpace(unmanagedDllName))
        {
            return nint.Zero;
        }

        var fileName = unmanagedDllName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? unmanagedDllName
            : unmanagedDllName + ".dll";

        foreach (var dir in _nativeProbeDirs)
        {
            var candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate))
            {
                return LoadUnmanagedDllFromPath(candidate);
            }
        }

        return nint.Zero;
    }
}
