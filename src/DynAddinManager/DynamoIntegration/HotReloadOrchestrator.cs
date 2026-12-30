using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using DynAddinManager.Core.Loading;
using DynAddinManager.Core.Models;
using Dynamo.Models;
using Dynamo.ViewModels;
using Dynamo.Wpf;
using Dynamo.Wpf.Extensions;

namespace DynAddinManager.DynamoIntegration;

/// <summary>
/// Coordinates shadow copying, collectible ALC lifecycle, Fast/Full reload selection,
/// cache eviction, workspace snapshotting, and UI-thread marshaling for managed targets.
/// </summary>
public sealed class HotReloadOrchestrator : IDisposable
{
    private readonly DynamoViewModel _dynamoViewModel;
    private readonly ViewStartupParams _startupParams;
    private readonly ViewLoadedParams _loadedParams;
    private readonly ShadowCopyManager _shadowCopyManager;
    private readonly DynamoReflectionBridge _bridge;
    private readonly object? _customizationLib;
    private readonly object? _viewExtensionManager;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly Dictionary<Guid, ActiveTargetRuntime> _activeRuntimes = [];
    private readonly Dictionary<Guid, LoadedTargetState> _states = [];
    private readonly Dictionary<Guid, TargetWatcher> _watchers = [];
    private int _watchDebounceMs;

    /// <summary>Raised whenever a diagnostic message is emitted.</summary>
    public event Action<DiagnosticLogEntry>? LogEmitted;

    /// <summary>Raised when any target's runtime state changes.</summary>
    public event Action<Guid, LoadedTargetState>? StateChanged;

    /// <summary>Initializes the orchestrator bound to the running Dynamo host.</summary>
    public HotReloadOrchestrator(
        DynamoViewModel dynamoViewModel,
        ViewStartupParams startupParams,
        ViewLoadedParams loadedParams,
        ShadowCopyManager shadowCopyManager,
        int watchDebounceMs = 450)
    {
        _dynamoViewModel = dynamoViewModel ?? throw new ArgumentNullException(nameof(dynamoViewModel));
        _startupParams = startupParams ?? throw new ArgumentNullException(nameof(startupParams));
        _loadedParams = loadedParams ?? throw new ArgumentNullException(nameof(loadedParams));
        _shadowCopyManager = shadowCopyManager ?? throw new ArgumentNullException(nameof(shadowCopyManager));
        _watchDebounceMs = Math.Max(100, watchDebounceMs);

        var dynamoView = typeof(ViewLoadedParams)
            .GetField("dynamoView", BindingFlags.NonPublic | BindingFlags.Instance)
            ?.GetValue(loadedParams) ?? loadedParams.DynamoWindow;

        _customizationLib = DynamoReflectionBridge.GetNodeViewCustomizationLibrary(dynamoView);
        _viewExtensionManager = DynamoReflectionBridge.GetViewExtensionManager(dynamoView);

        _bridge = new DynamoReflectionBridge(
            msg => EmitLog(DiagnosticLevel.Info, string.Empty, msg),
            msg => EmitLog(DiagnosticLevel.Warning, string.Empty, msg),
            (msg, ex) => EmitLog(DiagnosticLevel.Error, string.Empty, msg, ex?.ToString() ?? string.Empty));
    }

    /// <summary>Updates the debounce interval applied to new watchers.</summary>
    public void SetWatchDebounceMs(int debounceMs) => _watchDebounceMs = Math.Max(100, debounceMs);

    /// <summary>Cleans up unlocked stale shadow-copy directories on disk.</summary>
    public void CleanupStaleShadowCopies()
    {
        _shadowCopyManager.CleanupStaleDirectories();
        EmitLog(DiagnosticLevel.Info, string.Empty, $"Cleaned unlocked temp shadow cache under '{_shadowCopyManager.BaseDirectory}'.");
    }

    /// <summary>Forwards an external diagnostic entry (such as captured <c>Trace</c>/<c>Debug</c> output) to listeners.</summary>
    public void EmitExternalLog(DiagnosticLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        LogEmitted?.Invoke(entry);
    }

    /// <summary>Gets or initializes the runtime state object for a target.</summary>
    public LoadedTargetState GetOrCreateState(Guid targetId)
    {
        if (!_states.TryGetValue(targetId, out var state))
        {
            state = new LoadedTargetState { TargetId = targetId };
            _states[targetId] = state;
        }

        return state;
    }

    /// <summary>Enables or disables the file watcher for <paramref name="target"/>.</summary>
    public void UpdateWatcher(ManagedTarget target, bool enabled, Func<ReloadMode> reloadModeProvider)
    {
        if (_watchers.TryGetValue(target.Id, out var existing))
        {
            existing.Dispose();
            _watchers.Remove(target.Id);
        }

        if (!enabled)
        {
            return;
        }

        try
        {
            var watcher = new TargetWatcher(target, _watchDebounceMs);
            watcher.TargetChanged += t =>
            {
                EmitLog(DiagnosticLevel.Info, t.DisplayName, "File change detected — scheduling reload.");
                _ = Task.Run(async () =>
                {
                    await ReloadTargetAsync(t, reloadModeProvider(), t.AutoRunOnReload).ConfigureAwait(false);
                });
            };
            _watchers[target.Id] = watcher;
            EmitLog(DiagnosticLevel.Info, target.DisplayName, "File watcher enabled.");
        }
        catch (Exception ex)
        {
            EmitLog(DiagnosticLevel.Error, target.DisplayName, "Failed to start file watcher.", ex.ToString());
        }
    }

    /// <summary>Loads a target for the first time (or delegates to reload if already loaded).</summary>
    public async Task<bool> LoadTargetAsync(ManagedTarget target, bool runGraphAfter = false)
    {
        var state = GetOrCreateState(target.Id);
        if (state.IsLoaded)
        {
            return await ReloadTargetAsync(target, ReloadMode.Auto, runGraphAfter).ConfigureAwait(false);
        }

        return await ReloadTargetAsync(target, ReloadMode.Full, runGraphAfter).ConfigureAwait(false);
    }

    /// <summary>
    /// Reloads a managed target using either Fast Reload (ALC swap + engine reset) or Full Reload
    /// (full cache eviction, re-import, sidebar refresh, and workspace round-trip when required).
    /// If building/loading the new revision fails, the previous loaded revision remains active.
    /// </summary>
    public async Task<bool> ReloadTargetAsync(ManagedTarget target, ReloadMode requestedMode, bool runGraphAfter)
    {
        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = GetOrCreateState(target.Id);
            var nextRevision = state.Revision + 1;

            // Step 1: Resolve primary assembly names and check Default ALC conflicts first.
            var simpleNames = ResolvePrimarySimpleNames(target);
            var conflicts = DefaultAlcInspector.FindDefaultAlcConflicts(simpleNames);
            state.DefaultAlcConflicts = conflicts;
            if (conflicts.Count > 0)
            {
                var list = string.Join(", ", conflicts);
                EmitLog(
                    DiagnosticLevel.Warning,
                    target.DisplayName,
                    $"Assembly already loaded in Default ALC: {list}. Hot reload cannot unload it; remove it from Dynamo's auto-loaded packages folder and restart.");
            }

            // Step 2: Shadow-copy and load the candidate revision BEFORE tearing down the active one.
            ShadowCopyResult shadow;
            try
            {
                shadow = await Task.Run(() => _shadowCopyManager.CreateShadowCopy(target, nextRevision)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                state.LastError = ex.Message;
                EmitLog(DiagnosticLevel.Error, target.DisplayName, $"Shadow copy failed for revision #{nextRevision}.", ex.ToString());
                NotifyStateChanged(target.Id, state);
                return false;
            }

            var alcName = $"DynAddin_{target.DisplayName}_r{nextRevision}";
            var newAlc = new CollectibleTargetLoadContext(alcName, shadow.AssemblyBaseDir, shadow.AdditionalProbeDirs);
            var newAssemblies = new List<Assembly>();
            var newInfos = new List<LoadedAssemblyInfo>();

            try
            {
                foreach (var shadowDll in shadow.PrimaryDllPaths)
                {
                    var asm = newAlc.LoadPrimaryAssembly(shadowDll);
                    newAssemblies.Add(asm);
                    newInfos.Add(InspectAssembly(asm, shadow.ShadowToOriginalMap[shadowDll], shadowDll));
                }
            }
            catch (Exception ex)
            {
                state.LastError = ex.Message;
                EmitLog(DiagnosticLevel.Error, target.DisplayName, $"Failed to load revision #{nextRevision} into collectible ALC. Keeping previous revision.", ex.ToString());
                newAlc.Unload();
                ShadowCopyManager.TryDeleteDirectory(shadow.ShadowRoot);
                NotifyStateChanged(target.Id, state);
                return false;
            }

            var signature = ApiSignatureHasher.Compute(newAssemblies);

            // Step 3: Perform Dynamo mutation on the UI dispatcher.
            var succeeded = await InvokeOnUiAsync(() =>
            {
                var model = _dynamoViewModel.Model;
                var hasPrevious = _activeRuntimes.TryGetValue(target.Id, out var prev);

                var isZeroTouchOnly = !signature.HasNodeModels &&
                                      !signature.HasViewExtensions &&
                                      !signature.HasExtensions &&
                                      !signature.HasNodeViewCustomizations;

                var useFastReload = hasPrevious && prev is not null &&
                    (requestedMode == ReloadMode.Fast ||
                     (requestedMode == ReloadMode.Auto &&
                      isZeroTouchOnly &&
                      string.Equals(signature.Hash, state.ApiSignatureHash, StringComparison.Ordinal) &&
                      string.Equals(shadow.CustomizationHash, state.CustomizationHash, StringComparison.Ordinal)));

                var reloadKindLabel = !hasPrevious ? "Initial" : (useFastReload ? "Fast" : "Full");

                if (useFastReload && prev is not null)
                {
                    PerformFastReload(target, model, prev, newAlc, shadow, newAssemblies, state);
                }
                else
                {
                    PerformFullReload(target, model, prev, newAlc, shadow, newAssemblies, newInfos, signature, state);
                }

                // Commit runtime & state.
                _activeRuntimes[target.Id] = new ActiveTargetRuntime(
                    nextRevision,
                    new WeakReference(newAlc),
                    newAlc,
                    shadow,
                    newAssemblies,
                    []);

                if (_activeRuntimes.TryGetValue(target.Id, out var committed) &&
                    signature.HasViewExtensions)
                {
                    var loadedExts = _bridge.LoadViewExtensions(_viewExtensionManager, _startupParams, _loadedParams, newAssemblies);
                    committed.ViewExtensions.AddRange(loadedExts);
                }

                state.IsLoaded = true;
                state.Revision = nextRevision;
                state.LoadedAt = DateTimeOffset.UtcNow;
                state.ShadowDirectory = shadow.ShadowRoot;
                state.ApiSignatureHash = signature.Hash;
                state.CustomizationHash = shadow.CustomizationHash;
                state.LastReloadKind = reloadKindLabel;
                state.LoadedAssemblies = newInfos;
                state.LastError = string.Empty;

                if (runGraphAfter)
                {
                    model.ForceRun();
                }

                EmitLog(
                    DiagnosticLevel.Info,
                    target.DisplayName,
                    $"Loaded revision #{nextRevision} ({reloadKindLabel} Reload) — {newAssemblies.Count} assembly/assemblies.");
                return true;
            }).ConfigureAwait(false);

            NotifyStateChanged(target.Id, state);
            return succeeded;
        }
        catch (Exception ex)
        {
            var state = GetOrCreateState(target.Id);
            state.LastError = ex.Message;
            EmitLog(DiagnosticLevel.Error, target.DisplayName, "Reload failed.", ex.ToString());
            NotifyStateChanged(target.Id, state);
            return false;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <summary>Unloads a target from Dynamo, evicts all its caches, and triggers ALC unload tracking.</summary>
    public async Task UnloadTargetAsync(ManagedTarget target)
    {
        await _operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = GetOrCreateState(target.Id);
            await InvokeOnUiAsync(() =>
            {
                if (!_activeRuntimes.TryGetValue(target.Id, out var prev))
                {
                    return true;
                }

                var model = _dynamoViewModel.Model;
                if (prev.ViewExtensions.Count > 0)
                {
                    _bridge.UnloadViewExtensions(_viewExtensionManager, prev.ViewExtensions);
                    prev.ViewExtensions.Clear();
                }

                _bridge.EvictProtoFfiCaches(prev.Assemblies, prev.Shadow.PrimaryDllPaths);
                _bridge.EvictLibraryServicesCaches(model.LibraryServices, prev.Shadow.PrimaryDllPaths, prev.Assemblies);
                _bridge.EvictSearchModelEntries(model.SearchModel, prev.Shadow.PrimaryDllPaths, prev.Assemblies);
                _bridge.EvictNodeModelCaches(model, _customizationLib, prev.Assemblies);
                FfiLoaderPatch.UnregisterAssemblies(prev.Assemblies, prev.Shadow.PrimaryDllPaths);

                _activeRuntimes.Remove(target.Id);
                UnloadRuntimeAlc(prev, state);
                _bridge.RefreshLibrarySidebarUi(_viewExtensionManager);
                model.ResetEngine(markNodesAsDirty: true);

                state.IsLoaded = false;
                state.ShadowDirectory = string.Empty;
                state.LoadedAssemblies = [];
                state.LastReloadKind = "Unloaded";
                state.LastError = string.Empty;

                EmitLog(DiagnosticLevel.Info, target.DisplayName, $"Unloaded revision #{prev.Revision}.");
                return true;
            }).ConfigureAwait(false);

            NotifyStateChanged(target.Id, state);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <summary>Forces GC cycles and logs collected vs still-rooted ALC counts for <paramref name="target"/>.</summary>
    public Task<(int Collected, int Rooted)> CheckGcAsync(ManagedTarget target)
    {
        return Task.Run(() =>
        {
            var state = GetOrCreateState(target.Id);
            var counts = state.AlcTracker.ForceGcAndCountRooted();
            if (counts.RootedCount > 0)
            {
                var revs = string.Join(", ", state.AlcTracker.GetRootedRevisions().Select(r => $"#{r}"));
                EmitLog(
                    DiagnosticLevel.Warning,
                    target.DisplayName,
                    $"GC check — Collected: {counts.CollectedCount}, Rooted: {counts.RootedCount} (revisions: {revs}). Check static events or WPF references.");
            }
            else
            {
                EmitLog(
                    DiagnosticLevel.Info,
                    target.DisplayName,
                    $"GC check — Collected: {counts.CollectedCount}, Rooted: 0 (clean unload).");
            }

            NotifyStateChanged(target.Id, state);
            return counts;
        });
    }

    private void PerformFastReload(
        ManagedTarget target,
        DynamoModel model,
        ActiveTargetRuntime prev,
        CollectibleTargetLoadContext newAlc,
        ShadowCopyResult newShadow,
        IReadOnlyList<Assembly> newAssemblies,
        LoadedTargetState state)
    {
        // Map new shadow paths AND remap previous shadow paths to the new Assembly instances
        // so LiveRunnerServices.ReloadAllLibraries resolves cleanly to the new ALC.
        var oldToNewPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var newShadowDll in newShadow.PrimaryDllPaths)
        {
            var simpleName = Path.GetFileNameWithoutExtension(newShadowDll);
            var newAsm = newAssemblies.First(a => string.Equals(a.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase));
            var oldShadowDll = prev.Shadow.PrimaryDllPaths
                .FirstOrDefault(p => string.Equals(Path.GetFileNameWithoutExtension(p), simpleName, StringComparison.OrdinalIgnoreCase));

            FfiLoaderPatch.RegisterAssembly(newShadowDll, newAsm, aliasPath: oldShadowDll);
            if (!string.IsNullOrWhiteSpace(oldShadowDll))
            {
                oldToNewPath[Path.GetFullPath(oldShadowDll)] = newShadowDll;
            }
        }

        _bridge.EvictProtoFfiCaches(prev.Assemblies, prev.Shadow.PrimaryDllPaths);
        _bridge.RemapLibraryServicesPaths(model.LibraryServices, oldToNewPath);
        UnloadRuntimeAlc(prev, state);

        model.ResetEngine(markNodesAsDirty: true);
    }

    private void PerformFullReload(
        ManagedTarget target,
        DynamoModel model,
        ActiveTargetRuntime? prev,
        CollectibleTargetLoadContext newAlc,
        ShadowCopyResult newShadow,
        IReadOnlyList<Assembly> newAssemblies,
        IReadOnlyList<LoadedAssemblyInfo> newInfos,
        ApiSignatureResult signature,
        LoadedTargetState state)
    {
        WorkspaceSnapshot? snapshot = null;
        var needsWorkspaceRoundTrip = prev is not null &&
            (signature.HasNodeModels ||
             prev.Shadow.PrimaryDllPaths.Count != newShadow.PrimaryDllPaths.Count ||
             DynamoReflectionBridge.WorkspaceUsesAssemblies(model.CurrentWorkspace, prev.Assemblies));

        if (needsWorkspaceRoundTrip && _dynamoViewModel.CurrentSpaceViewModel is not null && model.EngineController is not null)
        {
            snapshot = _bridge.SnapshotWorkspace(_dynamoViewModel.CurrentSpaceViewModel, model.EngineController);
            if (snapshot is not null)
            {
                model.ClearCurrentWorkspace();
                EmitLog(DiagnosticLevel.Info, target.DisplayName, "Snapshotted active workspace in memory for clean reload.");
            }
        }

        if (prev is not null)
        {
            if (prev.ViewExtensions.Count > 0)
            {
                _bridge.UnloadViewExtensions(_viewExtensionManager, prev.ViewExtensions);
                prev.ViewExtensions.Clear();
            }

            _bridge.EvictProtoFfiCaches(prev.Assemblies, prev.Shadow.PrimaryDllPaths);
            _bridge.EvictLibraryServicesCaches(model.LibraryServices, prev.Shadow.PrimaryDllPaths, prev.Assemblies);
            _bridge.EvictSearchModelEntries(model.SearchModel, prev.Shadow.PrimaryDllPaths, prev.Assemblies);
            _bridge.EvictNodeModelCaches(model, _customizationLib, prev.Assemblies);
            FfiLoaderPatch.UnregisterAssemblies(prev.Assemblies, prev.Shadow.PrimaryDllPaths);
            UnloadRuntimeAlc(prev, state);
        }

        // Register all new assemblies with Harmony FFI patch BEFORE calling ImportLibrary.
        for (var i = 0; i < newShadow.PrimaryDllPaths.Count; i++)
        {
            FfiLoaderPatch.RegisterAssembly(newShadow.PrimaryDllPaths[i], newAssemblies[i]);
        }

        // Import ZeroTouch and/or NodeModel types.
        for (var i = 0; i < newInfos.Count; i++)
        {
            var info = newInfos[i];
            var asm = newAssemblies[i];

            if (info.HasZeroTouch)
            {
                _bridge.ImportZeroTouchLibrary(model.LibraryServices, info.ShadowPath);
            }

            if (info.HasNodeModels || info.HasNodeViewCustomizations)
            {
                _bridge.LoadNodeModelAssembly(model, _customizationLib, asm);
            }
        }

        _bridge.RefreshLibrarySidebarUi(_viewExtensionManager);

        if (snapshot is not null)
        {
            _bridge.RestoreWorkspace(model, snapshot);
        }

        model.ResetEngine(markNodesAsDirty: true);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UnloadRuntimeAlc(ActiveTargetRuntime runtime, LoadedTargetState state)
    {
        state.AlcTracker.Track(runtime.Revision, runtime.AlcWeakRef);
        runtime.Assemblies.Clear();
        runtime.LoadContext?.Unload();
        runtime.LoadContext = null;
        ShadowCopyManager.TryDeleteDirectory(runtime.Shadow.ShadowRoot);
    }

    private static IReadOnlyList<string> ResolvePrimarySimpleNames(ManagedTarget target)
    {
        if (target.Kind == TargetKind.SingleDll)
        {
            var name = Path.GetFileNameWithoutExtension(target.SourcePath);
            return string.IsNullOrWhiteSpace(name) ? [] : [name];
        }

        return PackageManifest.ResolvePrimaryDllPaths(target.SourcePath)
            .Select(Path.GetFileNameWithoutExtension)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Cast<string>()
            .ToList();
    }

    private static LoadedAssemblyInfo InspectAssembly(Assembly assembly, string originalPath, string shadowPath)
    {
        var types = ApiSignatureHasher.GetLoadableTypes(assembly)
            .Where(t => t.IsPublic)
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();

        var hasZeroTouch = false;
        var hasNodeModels = false;
        var hasViewExtensions = false;
        var hasExtensions = false;
        var hasCustomizations = false;
        var discovered = new List<DiscoveredTypeInfo>();

        foreach (var t in types)
        {
            var isNodeModel = !t.IsAbstract && ApiSignatureHasher.InheritsFromTypeName(t, "Dynamo.Graph.Nodes.NodeModel");
            var isViewExt = !t.IsAbstract && ApiSignatureHasher.ImplementsInterfaceName(t, "Dynamo.Wpf.Extensions.IViewExtension");
            var isExt = !t.IsAbstract && ApiSignatureHasher.ImplementsInterfaceName(t, "Dynamo.Extensions.IExtension");
            var isCustom = !t.IsAbstract && ApiSignatureHasher.ImplementsGenericInterfaceName(t, "Dynamo.Wpf.INodeViewCustomization`1");

            if (isNodeModel) hasNodeModels = true;
            if (isViewExt) hasViewExtensions = true;
            if (isExt) hasExtensions = true;
            if (isCustom) hasCustomizations = true;

            var suppressed = t.CustomAttributes.Any(a =>
                a.AttributeType.Name.Contains("SupressImportIntoVM", StringComparison.Ordinal) ||
                (a.AttributeType.Name.Contains("IsVisibleInDynamoLibrary", StringComparison.Ordinal) &&
                 a.ConstructorArguments.Count > 0 &&
                 a.ConstructorArguments[0].Value is false));

            if (isNodeModel || isViewExt || isExt || isCustom)
            {
                discovered.Add(new DiscoveredTypeInfo
                {
                    FullName = t.FullName ?? t.Name,
                    Kind = isNodeModel ? "NodeModel" : isViewExt ? "ViewExtension" : isExt ? "Extension" : "NodeViewCustomization",
                    Members = []
                });
            }
            else if (!suppressed && (t.IsClass || t.IsEnum))
            {
                var methods = t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                    .Where(m => !m.IsSpecialName)
                    .Select(m => m.Name)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .ToList();

                if (methods.Count > 0 || t.IsEnum)
                {
                    hasZeroTouch = true;
                    discovered.Add(new DiscoveredTypeInfo
                    {
                        FullName = t.FullName ?? t.Name,
                        Kind = "ZeroTouch",
                        Members = methods
                    });
                }
            }
        }

        return new LoadedAssemblyInfo
        {
            AssemblyName = assembly.GetName().Name ?? Path.GetFileNameWithoutExtension(originalPath),
            OriginalPath = originalPath,
            ShadowPath = shadowPath,
            HasZeroTouch = hasZeroTouch,
            HasNodeModels = hasNodeModels,
            HasViewExtensions = hasViewExtensions,
            HasExtensions = hasExtensions,
            HasNodeViewCustomizations = hasCustomizations,
            DiscoveredNodes = discovered
        };
    }

    private Task<T> InvokeOnUiAsync<T>(Func<T> action)
    {
        var dispatcher = _loadedParams.DynamoWindow?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            return Task.FromResult(action());
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            try
            {
                tcs.SetResult(action());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        }));
        return tcs.Task;
    }

    private void EmitLog(DiagnosticLevel level, string targetName, string message, string detail = "")
    {
        LogEmitted?.Invoke(new DiagnosticLogEntry(DateTimeOffset.UtcNow, level, targetName, message, detail));
    }

    private void NotifyStateChanged(Guid targetId, LoadedTargetState state)
    {
        StateChanged?.Invoke(targetId, state);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var watcher in _watchers.Values)
        {
            watcher.Dispose();
        }

        _watchers.Clear();

        foreach (var runtime in _activeRuntimes.Values)
        {
            if (runtime.ViewExtensions.Count > 0)
            {
                _bridge.UnloadViewExtensions(_viewExtensionManager, runtime.ViewExtensions);
                runtime.ViewExtensions.Clear();
            }

            FfiLoaderPatch.UnregisterAssemblies(runtime.Assemblies, runtime.Shadow.PrimaryDllPaths);
            runtime.Assemblies.Clear();
            runtime.LoadContext?.Unload();
            runtime.LoadContext = null;
        }

        _activeRuntimes.Clear();
        _operationGate.Dispose();
    }

    private sealed class ActiveTargetRuntime
    {
        public int Revision { get; }
        public WeakReference AlcWeakRef { get; }
        public CollectibleTargetLoadContext? LoadContext { get; set; }
        public ShadowCopyResult Shadow { get; }
        public List<Assembly> Assemblies { get; }
        public List<IViewExtension> ViewExtensions { get; }

        public ActiveTargetRuntime(
            int revision,
            WeakReference alcWeakRef,
            CollectibleTargetLoadContext loadContext,
            ShadowCopyResult shadow,
            List<Assembly> assemblies,
            List<IViewExtension> viewExtensions)
        {
            Revision = revision;
            AlcWeakRef = alcWeakRef;
            LoadContext = loadContext;
            Shadow = shadow;
            Assemblies = assemblies;
            ViewExtensions = viewExtensions;
        }
    }
}
