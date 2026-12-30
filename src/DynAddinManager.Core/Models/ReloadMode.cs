namespace DynAddinManager.Core.Models;

/// <summary>
/// Controls how a reload updates Dynamo's execution engine and library state.
/// </summary>
public enum ReloadMode
{
    /// <summary>
    /// Automatically chooses Fast Reload for body-only ZeroTouch edits and Full Reload when public API,
    /// customization XML, NodeModel types, or ViewExtensions change.
    /// </summary>
    Auto,

    /// <summary>
    /// Swaps the collectible ALC and resets the Dynamo engine without re-importing search entries or rebuilding the workspace.
    /// </summary>
    Fast,

    /// <summary>
    /// Evicts all Dynamo caches, re-imports libraries/customization XML/NodeModels/ViewExtensions, refreshes the sidebar,
    /// and round-trips the workspace JSON when required.
    /// </summary>
    Full
}
