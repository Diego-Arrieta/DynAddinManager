using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using DynAddinManager.Core.Loading;
using DynAddinManager.Core.Models;
using DynAddinManager.DynamoIntegration;
using Dynamo.Engine;
using Dynamo.Interfaces;
using ProtoFFI;
using Xunit;

namespace DynAddinManager.Tests;

/// <summary>
/// End-to-end integration tests running against the real installed Dynamo 3.7 ProtoCore.dll and DynamoCore.dll
/// to verify Harmony patching on .NET 10, ProtoFFI cache eviction, ClassTable re-import without duplicate
/// definition errors, and collectible ALC unloading.
/// </summary>
[Collection("AlcGcTests")]
public sealed class DynamoProtoFfiIntegrationTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "DynAddinManagerFfi_" + Guid.NewGuid().ToString("N"));
    private static readonly string? DynamoCoreDir = FindDynamoCoreDir();

    static DynamoProtoFfiIntegrationTests()
    {
        if (!string.IsNullOrWhiteSpace(DynamoCoreDir))
        {
            AssemblyLoadContext.Default.Resolving += (_, name) =>
            {
                var candidate = Path.Combine(DynamoCoreDir, name.Name + ".dll");
                if (File.Exists(candidate))
                {
                    return AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate);
                }

                var nodesCandidate = Path.Combine(DynamoCoreDir, "nodes", name.Name + ".dll");
                if (File.Exists(nodesCandidate))
                {
                    return AssemblyLoadContext.Default.LoadFromAssemblyPath(nodesCandidate);
                }

                return null;
            };
        }
    }

    [Fact]
    public void HarmonyPatch_InterceptsProtoFfiLoadAssembly_AndSupportsFullReloadWithoutDuplicateClassErrors()
    {
        if (string.IsNullOrWhiteSpace(DynamoCoreDir))
        {
            return;
        }

        RunIntegrationCore();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RunIntegrationCore()
    {
        var logs = new List<string>();
        var errors = new List<string>();

        var installed = FfiLoaderPatch.Install(
            msg => logs.Add(msg),
            (msg, ex) => errors.Add(ex is null ? msg : $"{msg}: {ex}"));

        Assert.True(installed, string.Join(Environment.NewLine, errors));

        try
        {
            var srcDir = Path.Combine(_tempRoot, "src");
            var shadowBase = Path.Combine(_tempRoot, "shadow");
            var dllPath = Path.Combine(srcDir, "DynHotLib.dll");
            var shadowMgr = new ShadowCopyManager(shadowBase);
            var target = new ManagedTarget
            {
                DisplayName = "DynHotLib",
                Kind = TargetKind.SingleDll,
                SourcePath = dllPath
            };

            var bridge = new DynamoReflectionBridge(
                msg => logs.Add(msg),
                msg => logs.Add("WARN: " + msg),
                (msg, ex) => errors.Add(ex is null ? msg : $"{msg}: {ex}"));

            var libraryServices = CreateLibraryServices(out var mockPathManager);
            var tracker = new AlcUnloadTracker();

            // Revision 1 (includes generic/array return types to verify recursive IsTypeFromAssemblies eviction)
            TestAssemblyCompiler.CompileDll(dllPath, "DynHotLib", """
                using System.Collections.Generic;
                namespace DynHotLib;
                public sealed class CustomItem { public int Value { get; set; } }
                public static class MathOps
                {
                    public static int Compute(int x) => x + 1;
                    public static IEnumerable<CustomItem> GetItems() => [new CustomItem { Value = 1 }];
                }
                """);

            var rev1Ref = RunRevision1AndUnload(shadowMgr, bridge, libraryServices, target, errors);
            tracker.Track(1, rev1Ref);

            // Verify Harmony + GC unloads v1 (including IEnumerable<CustomItem> / CustomItem[] entries!)
            var gc1 = tracker.ForceGcAndCountRooted(maxIterations: 10);
            if (gc1.CollectedCount != 1 || gc1.RootedCount != 0)
            {
                var diag = BuildRootDiagnostics(libraryServices, logs, errors);
                Assert.Fail($"v1 ALC not collected (collected={gc1.CollectedCount}, rooted={gc1.RootedCount}). {diag}");
            }

            // Revision 2 (adds a brand new method to verify Full Reload + ClassTable eviction)
            TestAssemblyCompiler.CompileDll(dllPath, "DynHotLib", """
                using System.Collections.Generic;
                namespace DynHotLib;
                public sealed class CustomItem { public int Value { get; set; } }
                public static class MathOps
                {
                    public static int Compute(int x) => x * 10;
                    public static int Triple(int x) => x * 3;
                    public static IEnumerable<CustomItem> GetItems() => [new CustomItem { Value = 2 }];
                }
                """);

            var rev2Ref = RunRevision2AndUnload(shadowMgr, bridge, libraryServices, target, errors);
            tracker.Track(2, rev2Ref);

            var gc2 = tracker.ForceGcAndCountRooted(maxIterations: 10);
            if (gc2.CollectedCount != 2 || gc2.RootedCount != 0)
            {
                var diag2 = BuildRootDiagnostics(libraryServices, logs, errors);
                Assert.Fail($"v2 ALC not collected (collected={gc2.CollectedCount}, rooted={gc2.RootedCount}). {diag2}");
            }

            _ = mockPathManager;
        }
        finally
        {
            FfiLoaderPatch.Uninstall();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RunRevision1AndUnload(
        ShadowCopyManager shadowMgr,
        DynamoReflectionBridge bridge,
        LibraryServices libraryServices,
        ManagedTarget target,
        List<string> errors)
    {
        var shadow = shadowMgr.CreateShadowCopy(target, revision: 1);
        var alc = new CollectibleTargetLoadContext("DynHotLib_r1", shadow.AssemblyBaseDir, shadow.AdditionalProbeDirs);
        var asm = alc.LoadPrimaryAssembly(shadow.PrimaryDllPaths[0]);
        var wr = new WeakReference(alc, trackResurrection: false);

        FfiLoaderPatch.RegisterAssembly(shadow.PrimaryDllPaths[0], asm);
        bridge.ImportZeroTouchLibrary(libraryServices, shadow.PrimaryDllPaths[0]);

        Assert.Equal(2, InvokeCompute(asm, 1));
        Assert.Empty(errors);
        Assert.Contains(libraryServices.LibraryManagementCore.ClassTable.ClassNodes, c => c.Name == "DynHotLib.MathOps");

        bridge.EvictProtoFfiCaches([asm], [shadow.PrimaryDllPaths[0]]);
        bridge.EvictLibraryServicesCaches(libraryServices, [shadow.PrimaryDllPaths[0]], [asm]);
        FfiLoaderPatch.UnregisterAssemblies([asm], [shadow.PrimaryDllPaths[0]]);

        alc.Unload();
        ShadowCopyManager.TryDeleteDirectory(shadow.ShadowRoot);
        return wr;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RunRevision2AndUnload(
        ShadowCopyManager shadowMgr,
        DynamoReflectionBridge bridge,
        LibraryServices libraryServices,
        ManagedTarget target,
        List<string> errors)
    {
        var shadow = shadowMgr.CreateShadowCopy(target, revision: 2);
        var alc = new CollectibleTargetLoadContext("DynHotLib_r2", shadow.AssemblyBaseDir, shadow.AdditionalProbeDirs);
        var asm = alc.LoadPrimaryAssembly(shadow.PrimaryDllPaths[0]);
        var wr = new WeakReference(alc, trackResurrection: false);

        FfiLoaderPatch.RegisterAssembly(shadow.PrimaryDllPaths[0], asm);
        bridge.ImportZeroTouchLibrary(libraryServices, shadow.PrimaryDllPaths[0]);

        Assert.Equal(20, InvokeCompute(asm, 2));
        Assert.Equal(9, InvokeTriple(asm, 3));
        Assert.Empty(errors);
        Assert.Equal(0, libraryServices.LibraryManagementCore.BuildStatus.ErrorCount);

        // Confirm Triple is now registered in ProtoCore ClassTable for DynHotLib.MathOps!
        var mathClass = libraryServices.LibraryManagementCore.ClassTable.ClassNodes
            .LastOrDefault(c => c.Name == "DynHotLib.MathOps");
        Assert.NotNull(mathClass);
        Assert.NotNull(mathClass.GetFirstStaticFunctionBy("Triple", 1));

        bridge.EvictProtoFfiCaches([asm], [shadow.PrimaryDllPaths[0]]);
        bridge.EvictLibraryServicesCaches(libraryServices, [shadow.PrimaryDllPaths[0]], [asm]);
        FfiLoaderPatch.UnregisterAssemblies([asm], [shadow.PrimaryDllPaths[0]]);

        alc.Unload();
        ShadowCopyManager.TryDeleteDirectory(shadow.ShadowRoot);
        return wr;
    }

    private static string BuildRootDiagnostics(LibraryServices libraryServices, List<string> logs, List<string> errors)
    {
        const BindingFlags AllStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        const BindingFlags AllInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        var parts = new List<string>
        {
            $"logs=[{string.Join(" | ", logs)}]",
            $"errors=[{string.Join(" | ", errors)}]"
        };

        void DumpDict(string label, object? dictObj)
        {
            if (dictObj is System.Collections.IDictionary d)
            {
                var hits = new List<string>();
                foreach (System.Collections.DictionaryEntry e in d)
                {
                    var ks = e.Key?.ToString() ?? "null";
                    var vs = e.Value?.ToString() ?? "null";
                    if (ks.Contains("DynHotLib", StringComparison.OrdinalIgnoreCase) ||
                        vs.Contains("DynHotLib", StringComparison.OrdinalIgnoreCase))
                    {
                        hits.Add($"{ks}=>{vs}");
                    }
                }
                if (hits.Count > 0) parts.Add($"{label}=[{string.Join(",", hits)}]");
            }
        }

        DumpDict("CLRModuleType.mTypes", typeof(CLRModuleType).GetField("mTypes", AllStatic)?.GetValue(null));
        DumpDict("CLRModuleType.mTypeNames", typeof(CLRModuleType).GetField("mTypeNames", AllStatic)?.GetValue(null));
        DumpDict("CLRModuleType.mTypeMaps", typeof(CLRModuleType).GetField("mTypeMaps", AllStatic)?.GetValue(null));
        DumpDict("CLRModuleType.mTypeAttributeMaps", typeof(CLRModuleType).GetField("mTypeAttributeMaps", AllStatic)?.GetValue(null));
        DumpDict("DLLFFIHandler.Modules", typeof(DLLFFIHandler).GetField("Modules", AllStatic)?.GetValue(null));

        var helper = DLLFFIHandler.GetModuleHelper(FFILanguage.CSharp);
        DumpDict("CSModuleHelper.mModules", helper?.GetType().GetField("mModules", AllInstance)?.GetValue(helper));

        var protoAsm = typeof(DLLFFIHandler).Assembly;
        var execMgrType = protoAsm.GetType("ProtoFFI.FFIExecutionManager");
        var execMgr = execMgrType?.GetField("mSelf", AllStatic)?.GetValue(null);
        var appLoader = execMgr is not null ? execMgrType?.GetField("mApploader", AllInstance)?.GetValue(execMgr) : null;
        if (appLoader is not null)
        {
            DumpDict("ExtensionAppLoader.mAssemblies", appLoader.GetType().GetField("mAssemblies", AllInstance)?.GetValue(appLoader));
            DumpDict("ExtensionAppLoader.mExtensionApps", appLoader.GetType().GetField("mExtensionApps", AllInstance)?.GetValue(appLoader));
        }

        DumpDict("LibraryServices.importedFunctionGroups", typeof(LibraryServices).GetField("importedFunctionGroups", AllInstance)?.GetValue(libraryServices));
        return string.Join(" ", parts);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int InvokeCompute(Assembly asm, int x)
    {
        return (int)asm.GetType("DynHotLib.MathOps")!.GetMethod("Compute")!.Invoke(null, [x])!;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int InvokeTriple(Assembly asm, int x)
    {
        return (int)asm.GetType("DynHotLib.MathOps")!.GetMethod("Triple")!.Invoke(null, [x])!;
    }

    private static LibraryServices CreateLibraryServices(out IPathManager pathManager)
    {
        var pm = DispatchProxy.Create<IPathManager, SimplePathManagerProxy>();
        var prefs = DispatchProxy.Create<IPreferences, DefaultProxy>();
        pathManager = pm;

        var core = new ProtoCore.Core(new ProtoCore.Options());
        var assocAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(DynamoCoreDir!, "ProtoAssociative.dll"));
        var impAsm = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(DynamoCoreDir!, "ProtoImperative.dll"));
        var assocCompiler = (ProtoCore.Compiler)Activator.CreateInstance(assocAsm.GetType("ProtoAssociative.Compiler")!, core)!;
        var impCompiler = (ProtoCore.Compiler)Activator.CreateInstance(impAsm.GetType("ProtoImperative.Compiler")!, core)!;
        core.Compilers.Add(ProtoCore.Language.Associative, assocCompiler);
        core.Compilers.Add(ProtoCore.Language.Imperative, impCompiler);

        var ctor = typeof(LibraryServices).GetConstructor(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            types: [typeof(ProtoCore.Core), typeof(IPathManager), typeof(IPreferences)],
            modifiers: null)
            ?? throw new MissingMethodException("Could not find LibraryServices(Core, IPathManager, IPreferences).");

        return (LibraryServices)ctor.Invoke([core, pm, prefs]);
    }

    private static string? FindDynamoCoreDir()
    {
        string[] candidates =
        [
            @"C:\Program Files\Autodesk\AutoCAD 2026\C3D\Dynamo\Core",
            @"C:\Program Files\Autodesk\Revit 2026\AddIns\DynamoForRevit"
        ];
        return candidates.FirstOrDefault(d => File.Exists(Path.Combine(d, "DynamoCore.dll")));
    }

    public void Dispose()
    {
        ShadowCopyManager.TryDeleteDirectory(_tempRoot);
    }

    public class SimplePathManagerProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null) return null;
            if (targetMethod.Name == nameof(IPathManager.ResolveLibraryPath) && args is { Length: > 0 } && args[0] is string path)
            {
                return File.Exists(path);
            }

            if (targetMethod.ReturnType == typeof(IEnumerable<string>)) return Array.Empty<string>();
            if (targetMethod.ReturnType == typeof(string)) return string.Empty;
            return targetMethod.ReturnType.IsValueType ? Activator.CreateInstance(targetMethod.ReturnType) : null;
        }
    }

    public class DefaultProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null) return null;
            if (targetMethod.ReturnType == typeof(IEnumerable<string>)) return Array.Empty<string>();
            if (targetMethod.ReturnType == typeof(List<string>)) return new List<string>();
            if (targetMethod.ReturnType == typeof(string)) return string.Empty;
            return targetMethod.ReturnType.IsValueType ? Activator.CreateInstance(targetMethod.ReturnType) : null;
        }
    }
}
