namespace DynAddinManager.Core.Models;

/// <summary>
/// Identifies whether a managed target is a standalone assembly or a Dynamo package folder.
/// </summary>
public enum TargetKind
{
    /// <summary>
    /// A standalone .NET DLL (and its adjacent PDB, XML docs, customization XML, and local dependencies).
    /// </summary>
    SingleDll,

    /// <summary>
    /// A Dynamo package folder containing <c>pkg.json</c>, <c>bin\</c>, and optionally <c>extra\</c>.
    /// </summary>
    PackageFolder
}
