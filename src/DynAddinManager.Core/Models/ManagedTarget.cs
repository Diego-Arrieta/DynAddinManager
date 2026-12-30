namespace DynAddinManager.Core.Models;

/// <summary>
/// Persisted configuration for a single DLL or package folder managed by DynAddinManager.
/// </summary>
public sealed class ManagedTarget
{
    /// <summary>Unique identifier for the target.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Display name shown in the manager UI.</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Target unit kind (single DLL or package folder).</summary>
    public TargetKind Kind { get; set; } = TargetKind.SingleDll;

    /// <summary>Absolute source path to the DLL or package folder.</summary>
    public string SourcePath { get; set; } = string.Empty;

    /// <summary>Whether file-system watching triggers automatic reload.</summary>
    public bool WatchEnabled { get; set; }

    /// <summary>Whether to re-run the active Dynamo graph after reloading this target.</summary>
    public bool AutoRunOnReload { get; set; }

    /// <summary>Whether to load this target automatically when DynAddinManager starts.</summary>
    public bool LoadOnStartup { get; set; }
}
