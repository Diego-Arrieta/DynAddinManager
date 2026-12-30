using DynAddinManager.Core.Models;
using DynAddinManager.Core.Persistence;
using Xunit;

namespace DynAddinManager.Tests;

public sealed class ConfigStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DynAddinManagerCfg_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void SaveAndLoad_RoundTripsTargetsAndSettings()
    {
        var cfgPath = Path.Combine(_tempDir, "config.json");
        var store = new ConfigStore(cfgPath);

        var original = new ManagerConfig
        {
            AutoRunDefault = true,
            ForceFullReloadDefault = true,
            WatchDebounceMs = 600,
            Targets =
            [
                new ManagedTarget
                {
                    DisplayName = "D4C3D",
                    Kind = TargetKind.PackageFolder,
                    SourcePath = @"C:\repos\D4C3D\artifacts\D4C3D",
                    WatchEnabled = true,
                    AutoRunOnReload = true,
                    LoadOnStartup = false
                }
            ]
        };

        store.Save(original);
        var loaded = store.Load();

        Assert.True(loaded.AutoRunDefault);
        Assert.True(loaded.ForceFullReloadDefault);
        Assert.Equal(600, loaded.WatchDebounceMs);
        Assert.Single(loaded.Targets);
        Assert.Equal("D4C3D", loaded.Targets[0].DisplayName);
        Assert.Equal(TargetKind.PackageFolder, loaded.Targets[0].Kind);
        Assert.True(loaded.Targets[0].WatchEnabled);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
