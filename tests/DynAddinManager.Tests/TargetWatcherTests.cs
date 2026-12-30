using DynAddinManager.Core.Loading;
using DynAddinManager.Core.Models;
using Xunit;

namespace DynAddinManager.Tests;

public sealed class TargetWatcherTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "DynAddinManagerWatch_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Watcher_SurvivesPackageFolderDeleteAndRecreate_AndDebounces()
    {
        var pkgDir = Path.Combine(_tempRoot, "MyPkg");
        var binDir = Path.Combine(pkgDir, "bin");
        Directory.CreateDirectory(binDir);
        File.WriteAllText(Path.Combine(pkgDir, "pkg.json"), """{"name":"MyPkg","node_libraries":["MyPkg"]}""");
        File.WriteAllBytes(Path.Combine(binDir, "MyPkg.dll"), [1, 2, 3]);

        var target = new ManagedTarget
        {
            DisplayName = "MyPkg",
            Kind = TargetKind.PackageFolder,
            SourcePath = pkgDir
        };

        var signal = new TaskCompletionSource<ManagedTarget>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fireCount = 0;

        using var watcher = new TargetWatcher(target, debounceMs: 150);
        watcher.TargetChanged += t =>
        {
            Interlocked.Increment(ref fireCount);
            signal.TrySetResult(t);
        };

        // Simulate StageDynamoPackage deleting and recreating the package directory.
        Directory.Delete(pkgDir, recursive: true);
        await Task.Delay(80);
        Directory.CreateDirectory(binDir);
        File.WriteAllText(Path.Combine(pkgDir, "pkg.json"), """{"name":"MyPkg","node_libraries":["MyPkg"]}""");
        File.WriteAllBytes(Path.Combine(binDir, "MyPkg.dll"), [10, 20, 30, 40]);

        var completed = await Task.WhenAny(signal.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(signal.Task, completed);

        await Task.Delay(250);
        Assert.Equal(1, fireCount);
    }

    public void Dispose()
    {
        ShadowCopyManager.TryDeleteDirectory(_tempRoot);
    }
}
