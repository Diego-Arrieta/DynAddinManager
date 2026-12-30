namespace DynAddinManager.Core.Models;

/// <summary>
/// Describes a single primary assembly loaded inside a target's collectible ALC.
/// </summary>
public sealed class LoadedAssemblyInfo
{
    /// <summary>Simple assembly name.</summary>
    public string AssemblyName { get; init; } = string.Empty;

    /// <summary>Original source DLL path.</summary>
    public string OriginalPath { get; init; } = string.Empty;

    /// <summary>Shadow-copied DLL path actually loaded into the runtime.</summary>
    public string ShadowPath { get; init; } = string.Empty;

    /// <summary>True if the assembly exposes candidate ZeroTouch public types.</summary>
    public bool HasZeroTouch { get; init; }

    /// <summary>True if the assembly contains concrete <c>NodeModel</c> subclasses.</summary>
    public bool HasNodeModels { get; init; }

    /// <summary>True if the assembly contains concrete <c>IViewExtension</c> implementations.</summary>
    public bool HasViewExtensions { get; init; }

    /// <summary>True if the assembly contains concrete <c>IExtension</c> implementations.</summary>
    public bool HasExtensions { get; init; }

    /// <summary>True if the assembly contains <c>INodeViewCustomization&lt;T&gt;</c> implementations.</summary>
    public bool HasNodeViewCustomizations { get; init; }

    /// <summary>Discovered node/type names grouped by category or class name.</summary>
    public IReadOnlyList<DiscoveredTypeInfo> DiscoveredNodes { get; init; } = [];
}

/// <summary>
/// Summary of a discovered public class or extension type inside a loaded assembly.
/// </summary>
public sealed class DiscoveredTypeInfo
{
    /// <summary>Type full name.</summary>
    public string FullName { get; init; } = string.Empty;

    /// <summary>Role tag (ZeroTouch, NodeModel, ViewExtension, Extension, NodeViewCustomization).</summary>
    public string Kind { get; init; } = string.Empty;

    /// <summary>Public member names exposed for display in the tree view.</summary>
    public IReadOnlyList<string> Members { get; init; } = [];
}
