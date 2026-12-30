namespace DynAddinManager.Core.Models;

/// <summary>
/// Runtime status for a managed target during the current Dynamo session.
/// </summary>
public sealed class LoadedTargetState
{
    /// <summary>Associated <see cref="ManagedTarget.Id"/>.</summary>
    public Guid TargetId { get; init; }

    /// <summary>True when the target is currently loaded in a collectible ALC.</summary>
    public bool IsLoaded { get; set; }

    /// <summary>Monotonically increasing load revision for this session.</summary>
    public int Revision { get; set; }

    /// <summary>UTC timestamp when the current revision finished loading.</summary>
    public DateTimeOffset? LoadedAt { get; set; }

    /// <summary>Shadow copy root directory for the current revision.</summary>
    public string ShadowDirectory { get; set; } = string.Empty;

    /// <summary>Deterministic SHA-256 hash of public API signatures.</summary>
    public string ApiSignatureHash { get; set; } = string.Empty;

    /// <summary>Deterministic SHA-256 hash of XML customization files.</summary>
    public string CustomizationHash { get; set; } = string.Empty;

    /// <summary>Mode used by the most recent load or reload (<c>Initial</c>, <c>Fast</c>, <c>Full</c>).</summary>
    public string LastReloadKind { get; set; } = string.Empty;

    /// <summary>Loaded primary assemblies and their discovered types.</summary>
    public IReadOnlyList<LoadedAssemblyInfo> LoadedAssemblies { get; set; } = [];

    /// <summary>Assembly simple names that are already loaded in <c>AssemblyLoadContext.Default</c>.</summary>
    public IReadOnlyList<string> DefaultAlcConflicts { get; set; } = [];

    /// <summary>Most recent error message, or empty when healthy.</summary>
    public string LastError { get; set; } = string.Empty;

    /// <summary>Weak-reference tracker for previously unloaded ALCs.</summary>
    public AlcUnloadTracker AlcTracker { get; } = new();
}
