using DynAddinManager.Core.Loading;
using DynAddinManager.Core.Models;
using Xunit;

namespace DynAddinManager.Tests;

public sealed class ShadowCopyManagerTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "DynAddinManagerShadow_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void CreateShadowCopy_ForPackageFolder_CopiesPrimaryDepsPdbXmlCustomizationAndSkipsHostDlls()
    {
        var pkgDir = Path.Combine(_tempRoot, "MyPkg");
        var binDir = Path.Combine(pkgDir, "bin");
        var extraDir = Path.Combine(pkgDir, "extra");
        var shadowBase = Path.Combine(_tempRoot, "shadow");

        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(extraDir);

        File.WriteAllText(Path.Combine(pkgDir, "pkg.json"), """
            {
              "name": "MyPkg",
              "version": "1.0.0",
              "node_libraries": ["MyPkg, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null"]
            }
            """);
        File.WriteAllBytes(Path.Combine(binDir, "MyPkg.dll"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(binDir, "MyPkg.pdb"), [4, 5, 6]);
        File.WriteAllText(Path.Combine(binDir, "MyPkg.xml"), "<doc />");
        File.WriteAllBytes(Path.Combine(binDir, "PrivateHelper.dll"), [7, 8]);
        File.WriteAllBytes(Path.Combine(binDir, "DynamoCore.dll"), [9]);
        File.WriteAllBytes(Path.Combine(binDir, "Newtonsoft.Json.dll"), [10]);
        File.WriteAllText(Path.Combine(extraDir, "MyPkg_DynamoCustomization.xml"), "<doc><assembly><name>MyPkg</name></assembly></doc>");

        var mgr = new ShadowCopyManager(shadowBase);
        var target = new ManagedTarget
        {
            DisplayName = "MyPkg",
            Kind = TargetKind.PackageFolder,
            SourcePath = pkgDir
        };

        var result = mgr.CreateShadowCopy(target, revision: 1);

        Assert.Single(result.PrimaryDllPaths);
        Assert.True(File.Exists(Path.Combine(result.AssemblyBaseDir, "MyPkg.dll")));
        Assert.True(File.Exists(Path.Combine(result.AssemblyBaseDir, "MyPkg.pdb")));
        Assert.True(File.Exists(Path.Combine(result.AssemblyBaseDir, "MyPkg.xml")));
        Assert.True(File.Exists(Path.Combine(result.AssemblyBaseDir, "PrivateHelper.dll")));
        // Customization XML copied to both extra\ and bin\
        Assert.True(File.Exists(Path.Combine(result.ShadowRoot, "extra", "MyPkg_DynamoCustomization.xml")));
        Assert.True(File.Exists(Path.Combine(result.AssemblyBaseDir, "MyPkg_DynamoCustomization.xml")));
        // Host DLLs excluded
        Assert.False(File.Exists(Path.Combine(result.AssemblyBaseDir, "DynamoCore.dll")));
        Assert.False(File.Exists(Path.Combine(result.AssemblyBaseDir, "Newtonsoft.Json.dll")));
        Assert.NotEqual("NONE", result.CustomizationHash);
    }

    public void Dispose()
    {
        ShadowCopyManager.TryDeleteDirectory(_tempRoot);
    }
}
