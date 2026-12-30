using DynAddinManager.Core.Loading;
using DynAddinManager.Core.Models;
using Xunit;

namespace DynAddinManager.Tests;

public sealed class PackageManifestTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DynAddinManagerTests_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void ResolvePrimaryDllPaths_UsesNodeLibrariesFromPkgJsonAndSkipsPassiveDeps()
    {
        var binDir = Path.Combine(_tempDir, "bin");
        Directory.CreateDirectory(binDir);

        File.WriteAllText(Path.Combine(_tempDir, "pkg.json"), """
            {
              "name": "D4C3D",
              "version": "2.3.1",
              "node_libraries": [
                "D4C3D, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
                "D4C3D.Dropdowns, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null"
              ]
            }
            """);

        File.WriteAllBytes(Path.Combine(binDir, "D4C3D.dll"), [1]);
        File.WriteAllBytes(Path.Combine(binDir, "D4C3D.Dropdowns.dll"), [1]);
        File.WriteAllBytes(Path.Combine(binDir, "NetTopologySuite.dll"), [1]);

        var resolved = PackageManifest.ResolvePrimaryDllPaths(_tempDir);

        Assert.Equal(2, resolved.Count);
        Assert.Contains(resolved, p => p.EndsWith("D4C3D.dll", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(resolved, p => p.EndsWith("D4C3D.Dropdowns.dll", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(resolved, p => p.EndsWith("NetTopologySuite.dll", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SharedHostAssemblies_DoesNotExcludeUserPackagesStartingWithDynamo()
    {
        Assert.False(SharedHostAssemblies.IsHostShared("DynamoNTS"));
        Assert.False(SharedHostAssemblies.IsHostShared("DynamoNTS.Dropdowns"));
        Assert.False(SharedHostAssemblies.IsHostShared("D4C3D"));

        Assert.True(SharedHostAssemblies.IsHostShared("DynamoCore"));
        Assert.True(SharedHostAssemblies.IsHostShared("DynamoServices"));
        Assert.True(SharedHostAssemblies.IsHostShared("ProtoCore"));
        Assert.True(SharedHostAssemblies.IsHostShared("acdbmgd"));
        Assert.True(SharedHostAssemblies.IsHostShared("RevitAPI"));
        Assert.True(SharedHostAssemblies.IsHostShared("Newtonsoft.Json"));
        Assert.True(SharedHostAssemblies.IsHostShared("0Harmony"));
        Assert.True(SharedHostAssemblies.IsHostShared("DynAddinManager"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
