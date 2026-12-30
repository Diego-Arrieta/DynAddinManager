using System.Runtime.Loader;

namespace DynAddinManager.DynamoIntegration;

/// <summary>
/// Checks whether any managed target assemblies are already pinned in
/// <see cref="AssemblyLoadContext.Default"/> (for example, auto-loaded from Dynamo's standard packages folder).
/// </summary>
public static class DefaultAlcInspector
{
    /// <summary>
    /// Returns simple assembly names from <paramref name="assemblySimpleNames"/> that already exist
    /// in <see cref="AssemblyLoadContext.Default"/>.
    /// </summary>
    public static IReadOnlyList<string> FindDefaultAlcConflicts(IEnumerable<string> assemblySimpleNames)
    {
        ArgumentNullException.ThrowIfNull(assemblySimpleNames);

        var targets = new HashSet<string>(
            assemblySimpleNames.Where(n => !string.IsNullOrWhiteSpace(n)),
            StringComparer.OrdinalIgnoreCase);

        if (targets.Count == 0)
        {
            return [];
        }

        var conflicts = new List<string>();
        foreach (var asm in AssemblyLoadContext.Default.Assemblies)
        {
            var simpleName = asm.GetName().Name;
            if (!string.IsNullOrWhiteSpace(simpleName) && targets.Contains(simpleName))
            {
                conflicts.Add(simpleName);
            }
        }

        return conflicts
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
