namespace DynAddinManager.Core.Loading;

/// <summary>
/// Identifies runtime, Dynamo, and host CAD/BIM assemblies that must always resolve from
/// <see cref="System.Runtime.Loader.AssemblyLoadContext.Default"/> rather than being duplicated
/// inside a collectible target load context.
/// </summary>
public static class SharedHostAssemblies
{
    private static readonly HashSet<string> ExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsBase",
        "PresentationCore",
        "PresentationFramework",
        "ReachFramework",
        "netstandard",
        "mscorlib",
        "VMDataBridge",
        "Newtonsoft.Json",
        "Greg",
        "DynamoServices",
        "DynamoUnits",
        "DynamoUtilities",
        "DynamoManipulation",
        "DynamoMLDataPipeline",
        "DynamoApplications",
        "DynamoInstallDetective",
        "DynamoShapeManager",
        "DynamoConversions",
        "DynamoCLI",
        "DynamoWPFCLI",
        "DynamoSandbox",
        "Dynamo.Microsoft.Xaml.Behaviors",
        "accoremgd",
        "acdbmgd",
        "acmgd",
        "ManagedMapApi",
        "AutoCADNodes",
        "Civil3DNodes",
        "AcDynamoServices",
        "RevitNodes",
        "RevitServices",
        "DSRevitNodesUI",
        "AdWindows",
        "0Harmony"
    };

    private static readonly string[] Prefixes =
    [
        "System.",
        "Microsoft.",
        "UIAutomation",
        "DynamoCore",
        "DynamoPackages",
        "DynamoRevit",
        "DynamoForRevit",
        "ProtoCore",
        "ProtoGeometry",
        "ProtoAssociative",
        "ProtoImperative",
        "ProtoScript",
        "ProtoFFI",
        "DSCore",
        "DesignScript",
        "CoreNodeModels",
        "Lucene",
        "Prism",
        "CefSharp",
        "Aecc",
        "Aec",
        "Autodesk.",
        "OSGeo.",
        "RevitAPI",
        "DynAddinManager"
    ];

    /// <summary>
    /// Returns true if the assembly simple name belongs to the shared host/Dynamo/framework surface.
    /// Intentionally uses specific Dynamo prefixes (e.g. <c>DynamoCore</c>) rather than <c>Dynamo</c>
    /// so user libraries such as <c>DynamoNTS</c> remain reloadable.
    /// </summary>
    public static bool IsHostShared(string? assemblySimpleName)
    {
        if (string.IsNullOrWhiteSpace(assemblySimpleName))
        {
            return false;
        }

        var name = assemblySimpleName.Trim();
        if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            name = Path.GetFileNameWithoutExtension(name);
        }

        if (ExactNames.Contains(name))
        {
            return true;
        }

        foreach (var prefix in Prefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
