using System.Collections.Concurrent;
using System.Reflection;
using HarmonyLib;

namespace DynAddinManager.DynamoIntegration;

/// <summary>
/// Intercepts <c>ProtoFFI.FFIExecutionManager.LoadAssembly(string)</c> using Harmony so Dynamo
/// receives assemblies loaded in DynAddinManager's collectible <see cref="System.Runtime.Loader.AssemblyLoadContext"/>
/// instead of calling <c>Assembly.LoadFrom</c> into <see cref="System.Runtime.Loader.AssemblyLoadContext.Default"/>.
/// </summary>
public static class FfiLoaderPatch
{
    private const string HarmonyId = "com.dynaddinmanager.ffi";
    private static readonly object InstallGate = new();
    private static Harmony? _harmony;
    private static bool _installed;

    private static readonly ConcurrentDictionary<string, Assembly> PathMap = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Assembly> FileNameMap = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when the Harmony prefix patch is currently installed.</summary>
    public static bool IsInstalled => _installed;

    /// <summary>Installs the Harmony patch on <c>ProtoFFI.FFIExecutionManager.LoadAssembly(string)</c>.</summary>
    public static bool Install(Action<string>? logInfo = null, Action<string, Exception?>? logError = null)
    {
        lock (InstallGate)
        {
            if (_installed)
            {
                return true;
            }

            try
            {
                var targetType = typeof(ProtoFFI.DLLFFIHandler).Assembly.GetType("ProtoFFI.FFIExecutionManager");
                var targetMethod = targetType?.GetMethod(
                    "LoadAssembly",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    binder: null,
                    types: [typeof(string)],
                    modifiers: null);

                if (targetMethod is null)
                {
                    logError?.Invoke("Could not find ProtoFFI.FFIExecutionManager.LoadAssembly(string).", null);
                    return false;
                }

                var prefixMethod = typeof(FfiLoaderPatch).GetMethod(
                    nameof(LoadAssemblyPrefix),
                    BindingFlags.NonPublic | BindingFlags.Static)
                    ?? throw new MissingMethodException(nameof(LoadAssemblyPrefix));

                _harmony = new Harmony(HarmonyId);
                _harmony.Patch(targetMethod, prefix: new HarmonyMethod(prefixMethod));
                _installed = true;
                logInfo?.Invoke("Installed Harmony patch on ProtoFFI.FFIExecutionManager.LoadAssembly(string).");
                return true;
            }
            catch (Exception ex)
            {
                logError?.Invoke("Failed to install Harmony patch on ProtoFFI.FFIExecutionManager.LoadAssembly.", ex);
                return false;
            }
        }
    }

    /// <summary>Uninstalls the Harmony patch and clears active mappings.</summary>
    public static void Uninstall()
    {
        lock (InstallGate)
        {
            PathMap.Clear();
            FileNameMap.Clear();

            if (!_installed || _harmony is null)
            {
                return;
            }

            try
            {
                _harmony.UnpatchAll(HarmonyId);
            }
            finally
            {
                _harmony = null;
                _installed = false;
            }
        }
    }

    /// <summary>Registers a managed shadow DLL path (and optionally an alias path such as the previous revision path) to resolve to <paramref name="assembly"/>.</summary>
    public static void RegisterAssembly(string shadowDllPath, Assembly assembly, string? aliasPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shadowDllPath);
        ArgumentNullException.ThrowIfNull(assembly);

        var normalized = NormalizePath(shadowDllPath);
        PathMap[normalized] = assembly;

        var fileName = Path.GetFileName(normalized);
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            FileNameMap[fileName] = assembly;
        }

        if (!string.IsNullOrWhiteSpace(aliasPath))
        {
            PathMap[NormalizePath(aliasPath)] = assembly;
        }
    }

    /// <summary>Unregisters all mappings pointing to any assembly in <paramref name="assemblies"/> or matching <paramref name="paths"/>.</summary>
    public static void UnregisterAssemblies(IEnumerable<Assembly> assemblies, IEnumerable<string>? paths = null)
    {
        var asmSet = new HashSet<Assembly>(assemblies);

        foreach (var kvp in PathMap)
        {
            if (asmSet.Contains(kvp.Value))
            {
                PathMap.TryRemove(kvp.Key, out _);
            }
        }

        foreach (var kvp in FileNameMap)
        {
            if (asmSet.Contains(kvp.Value))
            {
                FileNameMap.TryRemove(kvp.Key, out _);
            }
        }

        if (paths is not null)
        {
            foreach (var p in paths)
            {
                if (!string.IsNullOrWhiteSpace(p))
                {
                    PathMap.TryRemove(NormalizePath(p), out _);
                }
            }
        }
    }

    /// <summary>Attempts to resolve an assembly for a given path using the active patch map.</summary>
    public static bool TryResolve(string name, out Assembly? assembly)
    {
        assembly = null;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var normalized = NormalizePath(name);
        if (PathMap.TryGetValue(normalized, out assembly))
        {
            return true;
        }

        var fileName = Path.GetFileName(name);
        if (!string.IsNullOrWhiteSpace(fileName) && FileNameMap.TryGetValue(fileName, out assembly))
        {
            return true;
        }

        return false;
    }

    private static bool LoadAssemblyPrefix(string name, ref Assembly __result)
    {
        if (TryResolve(name, out var managed) && managed is not null)
        {
            __result = managed;
            return false;
        }

        return true;
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception)
        {
            return path.Trim();
        }
    }
}
