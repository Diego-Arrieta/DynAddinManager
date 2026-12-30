using System.Runtime.CompilerServices;
using DynAddinManager.Core.Loading;
using DynAddinManager.Core.Models;
using Xunit;

namespace DynAddinManager.Tests;

[Collection("AlcGcTests")]
public sealed class CollectibleLoadContextTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "DynAddinManagerAlc_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Reload_UnloadsV1FromMemory_LoadsV2_WithoutLockingSourceFile()
    {
        var sourceDir = Path.Combine(_tempRoot, "src");
        var shadowBase = Path.Combine(_tempRoot, "shadow");
        var dllPath = Path.Combine(sourceDir, "HotReloadSample.dll");

        TestAssemblyCompiler.CompileDll(dllPath, "HotReloadSample", """
            namespace HotReloadSample;
            public static class Greeter
            {
                public static string Hello() => "v1";
            }
            """);

        var shadowMgr = new ShadowCopyManager(shadowBase);
        var target = new ManagedTarget
        {
            DisplayName = "HotReloadSample",
            Kind = TargetKind.SingleDll,
            SourcePath = dllPath
        };

        var tracker = new AlcUnloadTracker();
        var (v1Result, v1WeakRef) = LoadInvokeAndUnload(shadowMgr, target, 1);
        Assert.Equal("v1", v1Result);
        v1Result = string.Empty;
        tracker.Track(1, v1WeakRef);

        // Overwrite original DLL immediately — must NOT be locked by OS!
        TestAssemblyCompiler.CompileDll(dllPath, "HotReloadSample", """
            namespace HotReloadSample;
            public static class Greeter
            {
                public static string Hello() => "v2";
            }
            """);

        var (collected, rooted) = tracker.ForceGcAndCountRooted(maxIterations: 10);
        Assert.Equal(1, collected);
        Assert.Equal(0, rooted);

        var (v2Result, v2WeakRef) = LoadInvokeAndUnload(shadowMgr, target, 2);
        Assert.Equal("v2", v2Result);
        v2Result = string.Empty;
        tracker.Track(2, v2WeakRef);

        var counts2 = tracker.ForceGcAndCountRooted(maxIterations: 10);
        Assert.Equal(2, counts2.CollectedCount);
        Assert.Equal(0, counts2.RootedCount);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (string Result, WeakReference AlcRef) LoadInvokeAndUnload(ShadowCopyManager shadowMgr, ManagedTarget target, int revision)
    {
        var shadow = shadowMgr.CreateShadowCopy(target, revision);
        var alc = new CollectibleTargetLoadContext($"Test_r{revision}", shadow.AssemblyBaseDir, shadow.AdditionalProbeDirs);
        var asm = alc.LoadPrimaryAssembly(shadow.PrimaryDllPaths[0]);
        var method = asm.GetType("HotReloadSample.Greeter")!.GetMethod("Hello")!;
        // Copy out of the collectible ALC's frozen string literal heap so the caller does not pin the ALC.
        var raw = (string)method.Invoke(null, null)!;
        var result = new string(raw.AsSpan());
        var weakRef = new WeakReference(alc, trackResurrection: false);
        alc.Unload();
        return (result, weakRef);
    }

    public void Dispose()
    {
        ShadowCopyManager.TryDeleteDirectory(_tempRoot);
    }
}
