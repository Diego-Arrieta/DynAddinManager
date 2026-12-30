namespace DynAddinManager.Core.Models;

/// <summary>
/// Persisted configuration for DynAddinManager.
/// </summary>
public sealed class ManagerConfig
{
    /// <summary>Schema version for future migrations.</summary>
    public int SchemaVersion { get; set; } = 1;

    /// <summary>Managed DLL and package folder targets.</summary>
    public List<ManagedTarget> Targets { get; set; } = [];

    /// <summary>Default auto-run flag for newly added targets.</summary>
    public bool AutoRunDefault { get; set; }

    /// <summary>When true, all reloads use Full Reload instead of Auto Fast/Full selection.</summary>
    public bool ForceFullReloadDefault { get; set; }

    /// <summary>File watcher debounce interval in milliseconds.</summary>
    public int WatchDebounceMs { get; set; } = 450;
}
