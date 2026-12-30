using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using DynAddinManager.Core.Models;
using DynAddinManager.Core.Persistence;
using DynAddinManager.DynamoIntegration;

namespace DynAddinManager.UI;

/// <summary>
/// View-model backing the CadAddinManager-style floating window and dockable Debug/Trace panel.
/// </summary>
public sealed class DynAddinManagerViewModel : INotifyPropertyChanged
{
    private const string HelpUrl = "https://github.com/Diego-Arrieta/DynAddinManager";

    private readonly HotReloadOrchestrator _orchestrator;
    private readonly ConfigStore _configStore;
    private readonly ManagerConfig _config;
    private readonly Dispatcher? _dispatcher;

    private TargetItemViewModel? _selectedTarget;
    private string _searchText = string.Empty;
    private bool _forceFullReload;
    private bool _isBusy;
    private int _selectedTabIndex;
    private string _statusText = "Ready";

    /// <summary>Observable list of managed targets.</summary>
    public ObservableCollection<TargetItemViewModel> Targets { get; } = [];

    /// <summary>Filtered tree for the ZeroTouch tab.</summary>
    public ObservableCollection<TargetTreeNode> ZeroTouchTree { get; } = [];

    /// <summary>Filtered tree for the NodeModel / Extensions tab.</summary>
    public ObservableCollection<TargetTreeNode> NodeModelTree { get; } = [];

    /// <summary>Observable list of timestamped diagnostic and Trace/Debug log lines.</summary>
    public ObservableCollection<DiagnosticLogEntry> Logs { get; } = [];

    /// <summary>Live search filter applied to both tree tabs.</summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (_searchText == value)
            {
                return;
            }

            _searchText = value ?? string.Empty;
            OnPropertyChanged();
            RebuildTrees();
        }
    }

    /// <summary>Active tab index (0 = ZeroTouch, 1 = NodeModel / Ext, 2 = Listener).</summary>
    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (_selectedTabIndex == value)
            {
                return;
            }

            _selectedTabIndex = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Currently selected target.</summary>
    public TargetItemViewModel? SelectedTarget
    {
        get => _selectedTarget;
        set
        {
            if (ReferenceEquals(_selectedTarget, value))
            {
                return;
            }

            _selectedTarget = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedTarget));
            OnPropertyChanged(nameof(HasDefaultAlcConflicts));
        }
    }

    /// <summary>True when a target is selected.</summary>
    public bool HasSelectedTarget => SelectedTarget is not null;

    /// <summary>True when the selected target has assemblies pinned in <c>AssemblyLoadContext.Default</c>.</summary>
    public bool HasDefaultAlcConflicts => SelectedTarget?.HasConflicts == true;

    /// <summary>When true, forces Full Reload instead of automatic Fast/Full selection.</summary>
    public bool ForceFullReload
    {
        get => _forceFullReload;
        set
        {
            if (_forceFullReload == value)
            {
                return;
            }

            _forceFullReload = value;
            _config.ForceFullReloadDefault = value;
            SaveConfig();
            OnPropertyChanged();
        }
    }

    /// <summary>True while an async reload/unload operation is executing.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (_isBusy == value)
            {
                return;
            }

            _isBusy = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Short status summary displayed in the footer/strip.</summary>
    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (_statusText == value)
            {
                return;
            }

            _statusText = value;
            OnPropertyChanged();
        }
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Creates the view-model and loads persisted target definitions.</summary>
    public DynAddinManagerViewModel(
        HotReloadOrchestrator orchestrator,
        ConfigStore configStore,
        Dispatcher? dispatcher)
    {
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _dispatcher = dispatcher;
        _config = _configStore.Load();
        _forceFullReload = _config.ForceFullReloadDefault;

        _orchestrator.SetWatchDebounceMs(_config.WatchDebounceMs);
        _orchestrator.LogEmitted += OnLogEmitted;
        _orchestrator.StateChanged += OnStateChanged;

        foreach (var target in _config.Targets)
        {
            var vm = CreateItemViewModel(target);
            Targets.Add(vm);
            if (target.WatchEnabled)
            {
                _orchestrator.UpdateWatcher(target, true, GetReloadMode);
            }
        }

        if (Targets.Count > 0)
        {
            SelectedTarget = Targets[0];
        }

        RebuildTrees();
        AppendLog(new DiagnosticLogEntry(
            DateTimeOffset.UtcNow,
            DiagnosticLevel.Info,
            string.Empty,
            $"DynAddinManager ready ({Targets.Count} configured target(s)). Config: {_configStore.ConfigPath}"));
    }

    /// <summary>Adds a single DLL target and immediately loads it.</summary>
    public async Task AddSingleDllAsync(string dllPath)
    {
        var fullPath = Path.GetFullPath(dllPath);
        var existing = Targets.FirstOrDefault(t => string.Equals(t.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            SelectedTarget = existing;
            StatusText = $"Already added: {Path.GetFileName(fullPath)}";
            return;
        }

        var target = new ManagedTarget
        {
            DisplayName = Path.GetFileNameWithoutExtension(fullPath),
            Kind = TargetKind.SingleDll,
            SourcePath = fullPath,
            AutoRunOnReload = _config.AutoRunDefault
        };

        var vm = AddTargetInternal(target);
        await LoadTargetAsync(vm).ConfigureAwait(false);
    }

    /// <summary>Adds a Dynamo package folder target and immediately loads it.</summary>
    public async Task AddPackageFolderAsync(string folderPath)
    {
        var fullPath = Path.GetFullPath(folderPath);
        var existing = Targets.FirstOrDefault(t => string.Equals(t.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            SelectedTarget = existing;
            StatusText = $"Already added: {Path.GetFileName(fullPath)}";
            return;
        }

        var displayName = PackageManifest.TryLoadFromPackageFolder(fullPath, out var manifest) &&
                          manifest is not null &&
                          !string.IsNullOrWhiteSpace(manifest.Name)
            ? manifest.Name
            : new DirectoryInfo(fullPath).Name;

        var target = new ManagedTarget
        {
            DisplayName = displayName,
            Kind = TargetKind.PackageFolder,
            SourcePath = fullPath,
            AutoRunOnReload = _config.AutoRunDefault
        };

        var vm = AddTargetInternal(target);
        await LoadTargetAsync(vm).ConfigureAwait(false);
    }

    /// <summary>Loads all targets marked <see cref="ManagedTarget.LoadOnStartup"/>.</summary>
    public async Task LoadStartupTargetsAsync()
    {
        var startupTargets = Targets.Where(t => t.LoadOnStartup).ToList();
        foreach (var item in startupTargets)
        {
            await LoadTargetAsync(item).ConfigureAwait(false);
        }
    }

    /// <summary>Loads a target.</summary>
    public async Task LoadTargetAsync(TargetItemViewModel item)
    {
        await RunBusyAsync($"Loading {item.DisplayName}...", () =>
            _orchestrator.LoadTargetAsync(item.Model, item.AutoRunOnReload)).ConfigureAwait(false);
    }

    /// <summary>Reloads a target with optional graph run and optional forced Full Reload.</summary>
    public async Task ReloadTargetAsync(TargetItemViewModel item, bool forceRunGraph, bool? overrideForceFull = null)
    {
        var mode = overrideForceFull == true ? ReloadMode.Full : GetReloadMode();
        var runAfter = forceRunGraph || item.AutoRunOnReload;
        await RunBusyAsync($"Reloading {item.DisplayName}...", () =>
            _orchestrator.ReloadTargetAsync(item.Model, mode, runAfter)).ConfigureAwait(false);
    }

    /// <summary>
    /// Faceless mode (CadAddinManager-style): reloads and runs the last selected target
    /// (or all loaded targets) without opening the window. Returns false if no targets exist.
    /// </summary>
    public async Task<bool> RunFacelessAsync()
    {
        if (Targets.Count == 0)
        {
            AppendLog(new DiagnosticLogEntry(
                DateTimeOffset.UtcNow,
                DiagnosticLevel.Warning,
                string.Empty,
                "Faceless mode: no targets configured yet. Opening Manual mode."));
            return false;
        }

        if (SelectedTarget is not null)
        {
            await ReloadTargetAsync(SelectedTarget, forceRunGraph: true).ConfigureAwait(false);
            return true;
        }

        var loaded = Targets.Where(t => t.IsLoaded).ToList();
        if (loaded.Count == 0)
        {
            loaded.Add(Targets[0]);
        }

        foreach (var item in loaded)
        {
            await ReloadTargetAsync(item, forceRunGraph: true).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>Reloads all currently loaded targets.</summary>
    public async Task ReloadAllLoadedAsync()
    {
        var loaded = Targets.Where(t => t.IsLoaded).ToList();
        if (loaded.Count == 0 && SelectedTarget is not null)
        {
            loaded.Add(SelectedTarget);
        }

        foreach (var item in loaded)
        {
            await ReloadTargetAsync(item, forceRunGraph: false).ConfigureAwait(false);
        }
    }

    /// <summary>Unloads the given target.</summary>
    public async Task UnloadTargetAsync(TargetItemViewModel item)
    {
        await RunBusyAsync($"Unloading {item.DisplayName}...", async () =>
        {
            await _orchestrator.UnloadTargetAsync(item.Model).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
    }

    /// <summary>Unloads and removes a target from persisted configuration.</summary>
    public async Task RemoveTargetAsync(TargetItemViewModel item)
    {
        _orchestrator.UpdateWatcher(item.Model, false, GetReloadMode);
        if (item.IsLoaded)
        {
            await UnloadTargetAsync(item).ConfigureAwait(false);
        }

        RunOnUi(() =>
        {
            Targets.Remove(item);
            _config.Targets.RemoveAll(t => t.Id == item.Model.Id);
            SaveConfig();
            SelectedTarget = Targets.FirstOrDefault();
            RebuildTrees();
            StatusText = $"Removed {item.DisplayName}.";
        });
    }

    /// <summary>Forces GC check on the selected target (or all targets if none selected).</summary>
    public async Task CheckGcAsync()
    {
        var targets = SelectedTarget is not null ? [SelectedTarget] : Targets.ToList();
        foreach (var item in targets)
        {
            await RunBusyAsync($"Checking GC for {item.DisplayName}...", async () =>
            {
                await _orchestrator.CheckGcAsync(item.Model).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);
        }
    }

    /// <summary>Cleans unlocked temp shadow-copy folders and checks GC status across all targets.</summary>
    public async Task ClearTempCacheAndCheckGcAsync()
    {
        await RunBusyAsync("Clearing temp shadow cache...", async () =>
        {
            await Task.Run(() => _orchestrator.CleanupStaleShadowCopies()).ConfigureAwait(false);
            await CheckGcAsync().ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
    }

    /// <summary>Opens Windows Explorer at the selected target's source file or package folder.</summary>
    public void OpenSelectedLocation()
    {
        if (SelectedTarget is null || string.IsNullOrWhiteSpace(SelectedTarget.SourcePath))
        {
            return;
        }

        try
        {
            if (SelectedTarget.Model.Kind == TargetKind.SingleDll && File.Exists(SelectedTarget.SourcePath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{SelectedTarget.SourcePath}\"") { UseShellExecute = true });
            }
            else if (Directory.Exists(SelectedTarget.SourcePath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{SelectedTarget.SourcePath}\"") { UseShellExecute = true });
            }
            else
            {
                var parent = Path.GetDirectoryName(SelectedTarget.SourcePath);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{parent}\"") { UseShellExecute = true });
                }
            }
        }
        catch (Exception ex)
        {
            AppendLog(new DiagnosticLogEntry(DateTimeOffset.UtcNow, DiagnosticLevel.Error, SelectedTarget.DisplayName, "Failed to open assembly location.", ex.Message));
        }
    }

    /// <summary>Opens the GitHub documentation page in the default browser.</summary>
    public void OpenHelp()
    {
        try
        {
            Process.Start(new ProcessStartInfo(HelpUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog(new DiagnosticLogEntry(DateTimeOffset.UtcNow, DiagnosticLevel.Warning, string.Empty, $"Help URL: {HelpUrl} ({ex.Message})"));
        }
    }

    /// <summary>Clears the diagnostic log.</summary>
    public void ClearLogs() => Logs.Clear();

    /// <summary>Formats all log entries as text for clipboard copy.</summary>
    public string ExportLogsText() => string.Join(Environment.NewLine, Logs.Select(l => l.FormatLine()));

    private ReloadMode GetReloadMode() => ForceFullReload ? ReloadMode.Full : ReloadMode.Auto;

    private TargetItemViewModel AddTargetInternal(ManagedTarget target)
    {
        _config.Targets.Add(target);
        SaveConfig();

        var vm = CreateItemViewModel(target);
        RunOnUi(() =>
        {
            Targets.Add(vm);
            SelectedTarget = vm;
            RebuildTrees();
        });
        return vm;
    }

    private TargetItemViewModel CreateItemViewModel(ManagedTarget target)
    {
        var state = _orchestrator.GetOrCreateState(target.Id);
        var vm = new TargetItemViewModel(target, state);
        vm.WatchChanged += (m, enabled) =>
        {
            SaveConfig();
            _orchestrator.UpdateWatcher(m, enabled, GetReloadMode);
        };
        vm.ConfigChanged += SaveConfig;
        return vm;
    }

    private void RebuildTrees()
    {
        var query = _searchText.Trim();
        var selectedId = SelectedTarget?.Model.Id;

        ZeroTouchTree.Clear();
        NodeModelTree.Clear();

        foreach (var target in Targets)
        {
            var ztNode = BuildTargetTreeNode(target, isNodeModelTab: false, query, selectedId);
            if (ztNode is not null)
            {
                ZeroTouchTree.Add(ztNode);
            }

            var nmNode = BuildTargetTreeNode(target, isNodeModelTab: true, query, selectedId);
            if (nmNode is not null)
            {
                NodeModelTree.Add(nmNode);
            }
        }
    }

    private static TargetTreeNode? BuildTargetTreeNode(
        TargetItemViewModel target,
        bool isNodeModelTab,
        string query,
        Guid? selectedId)
    {
        var hasQuery = query.Length > 0;
        var targetMatches = !hasQuery ||
                            target.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            target.SourcePath.Contains(query, StringComparison.OrdinalIgnoreCase);

        var rootLabel = $"[{target.KindBadge}] {target.DisplayName}  ({target.StatusBadge})";
        var root = new TargetTreeNode(rootLabel, target.SourcePath, target, isTargetRoot: true)
        {
            IsExpanded = true,
            IsSelected = selectedId == target.Model.Id
        };

        var hasRelevantAssemblies = false;
        foreach (var asmInfo in target.LoadedAssembliesSnapshot)
        {
            var types = asmInfo.DiscoveredNodes
                .Where(t => isNodeModelTab
                    ? t.Kind is "NodeModel" or "ViewExtension" or "Extension" or "NodeViewCustomization"
                    : t.Kind == "ZeroTouch")
                .ToList();

            if (types.Count == 0)
            {
                continue;
            }

            hasRelevantAssemblies = true;
            var asmMatches = targetMatches || asmInfo.AssemblyName.Contains(query, StringComparison.OrdinalIgnoreCase);
            var asmNode = new TargetTreeNode(asmInfo.AssemblyName, asmInfo.OriginalPath, target, isTargetRoot: false)
            {
                IsExpanded = true
            };

            foreach (var typeInfo in types)
            {
                var typeMatches = asmMatches ||
                                  typeInfo.FullName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                  typeInfo.Kind.Contains(query, StringComparison.OrdinalIgnoreCase);

                var typeNode = new TargetTreeNode(
                    isNodeModelTab ? $"[{typeInfo.Kind}] {typeInfo.FullName}" : typeInfo.FullName,
                    string.Empty,
                    target,
                    isTargetRoot: false)
                {
                    IsExpanded = hasQuery
                };

                foreach (var member in typeInfo.Members)
                {
                    if (typeMatches || member.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        typeNode.Children.Add(new TargetTreeNode(member, string.Empty, target, isTargetRoot: false));
                    }
                }

                if (typeMatches || typeNode.Children.Count > 0)
                {
                    asmNode.Children.Add(typeNode);
                }
            }

            if (asmNode.Children.Count > 0)
            {
                root.Children.Add(asmNode);
            }
        }

        // Always show targets that haven't been loaded yet (or match the filter) on the ZeroTouch tab
        // so the user can always select, load, reload, or remove them from the main tab.
        if (!isNodeModelTab && !hasRelevantAssemblies && targetMatches)
        {
            return root;
        }

        if (root.Children.Count > 0 || (hasRelevantAssemblies && targetMatches))
        {
            return root;
        }

        return null;
    }

    private void OnLogEmitted(DiagnosticLogEntry entry)
    {
        RunOnUi(() => AppendLog(entry));
    }

    private void AppendLog(DiagnosticLogEntry entry)
    {
        Logs.Add(entry);
        while (Logs.Count > 500)
        {
            Logs.RemoveAt(0);
        }
    }

    private void OnStateChanged(Guid targetId, LoadedTargetState state)
    {
        RunOnUi(() =>
        {
            var item = Targets.FirstOrDefault(t => t.Model.Id == targetId);
            item?.ApplyState(state);
            RebuildTrees();
            if (ReferenceEquals(item, SelectedTarget))
            {
                OnPropertyChanged(nameof(HasDefaultAlcConflicts));
            }
        });
    }

    private async Task RunBusyAsync(string message, Func<Task<bool>> action)
    {
        RunOnUi(() =>
        {
            IsBusy = true;
            StatusText = message;
        });

        try
        {
            var ok = await action().ConfigureAwait(false);
            RunOnUi(() => StatusText = ok ? "Ready" : "Completed with errors — check Listener tab.");
        }
        finally
        {
            RunOnUi(() => IsBusy = false);
        }
    }

    private void SaveConfig()
    {
        try
        {
            _configStore.Save(_config);
        }
        catch (Exception ex)
        {
            AppendLog(new DiagnosticLogEntry(DateTimeOffset.UtcNow, DiagnosticLevel.Error, string.Empty, "Failed to save config.json.", ex.ToString()));
        }
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            action();
            return;
        }

        _dispatcher.BeginInvoke(DispatcherPriority.Background, action);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Display wrapper for a single <see cref="ManagedTarget"/> and its runtime state.</summary>
public sealed class TargetItemViewModel : INotifyPropertyChanged
{
    private bool _isLoaded;
    private int _revision;
    private string _statusBadge = "Unloaded";
    private string _loadedAtText = "-";
    private string _shadowDirectory = "-";
    private string _lastReloadKind = "-";
    private string _gcSummary = "Collected: 0 | Rooted: 0";
    private string _defaultAlcConflictText = string.Empty;
    private string _lastError = string.Empty;

    /// <summary>Underlying persisted model.</summary>
    public ManagedTarget Model { get; }

    /// <summary>Display name.</summary>
    public string DisplayName => Model.DisplayName;

    /// <summary>Short kind badge (<c>PKG</c> or <c>DLL</c>).</summary>
    public string KindBadge => Model.Kind == TargetKind.PackageFolder ? "PKG" : "DLL";

    /// <summary>Kind text for details box.</summary>
    public string KindText => Model.Kind == TargetKind.PackageFolder ? "Package Folder" : "Single DLL";

    /// <summary>Source path.</summary>
    public string SourcePath => Model.SourcePath;

    /// <summary>Latest loaded assembly metadata snapshot.</summary>
    public IReadOnlyList<LoadedAssemblyInfo> LoadedAssembliesSnapshot { get; private set; } = [];

    /// <summary>Raised when Watch toggle changes.</summary>
    public event Action<ManagedTarget, bool>? WatchChanged;

    /// <summary>Raised when any persisted flag changes.</summary>
    public event Action? ConfigChanged;

    /// <summary>Whether auto-watch is enabled.</summary>
    public bool WatchEnabled
    {
        get => Model.WatchEnabled;
        set
        {
            if (Model.WatchEnabled == value) return;
            Model.WatchEnabled = value;
            OnPropertyChanged();
            WatchChanged?.Invoke(Model, value);
        }
    }

    /// <summary>Whether graph auto-runs after reloading this target.</summary>
    public bool AutoRunOnReload
    {
        get => Model.AutoRunOnReload;
        set
        {
            if (Model.AutoRunOnReload == value) return;
            Model.AutoRunOnReload = value;
            OnPropertyChanged();
            ConfigChanged?.Invoke();
        }
    }

    /// <summary>Whether this target loads automatically at startup.</summary>
    public bool LoadOnStartup
    {
        get => Model.LoadOnStartup;
        set
        {
            if (Model.LoadOnStartup == value) return;
            Model.LoadOnStartup = value;
            OnPropertyChanged();
            ConfigChanged?.Invoke();
        }
    }

    /// <summary>True when currently loaded.</summary>
    public bool IsLoaded { get => _isLoaded; private set { _isLoaded = value; OnPropertyChanged(); } }

    /// <summary>Current revision number.</summary>
    public int Revision { get => _revision; private set { _revision = value; OnPropertyChanged(); } }

    /// <summary>Status badge text.</summary>
    public string StatusBadge { get => _statusBadge; private set { _statusBadge = value; OnPropertyChanged(); } }

    /// <summary>Formatted local timestamp of last load.</summary>
    public string LoadedAtText { get => _loadedAtText; private set { _loadedAtText = value; OnPropertyChanged(); } }

    /// <summary>Current shadow directory path.</summary>
    public string ShadowDirectory { get => _shadowDirectory; private set { _shadowDirectory = value; OnPropertyChanged(); } }

    /// <summary>Kind of last reload (<c>Initial</c>, <c>Fast</c>, <c>Full</c>, <c>Unloaded</c>).</summary>
    public string LastReloadKind { get => _lastReloadKind; private set { _lastReloadKind = value; OnPropertyChanged(); } }

    /// <summary>ALC collection status summary.</summary>
    public string GcSummary { get => _gcSummary; private set { _gcSummary = value; OnPropertyChanged(); } }

    /// <summary>Warning message when assemblies are already loaded in Default ALC.</summary>
    public string DefaultAlcConflictText { get => _defaultAlcConflictText; private set { _defaultAlcConflictText = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasConflicts)); } }

    /// <summary>True when Default ALC conflicts exist.</summary>
    public bool HasConflicts => !string.IsNullOrEmpty(DefaultAlcConflictText);

    /// <summary>Last error message.</summary>
    public string LastError { get => _lastError; private set { _lastError = value; OnPropertyChanged(); } }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Initializes a view-model wrapper for <paramref name="model"/>.</summary>
    public TargetItemViewModel(ManagedTarget model, LoadedTargetState state)
    {
        Model = model;
        ApplyState(state);
    }

    /// <summary>Refreshes observable properties from <paramref name="state"/>.</summary>
    public void ApplyState(LoadedTargetState state)
    {
        IsLoaded = state.IsLoaded;
        Revision = state.Revision;
        LoadedAtText = state.LoadedAt?.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "-";
        ShadowDirectory = string.IsNullOrWhiteSpace(state.ShadowDirectory) ? "-" : state.ShadowDirectory;
        LastReloadKind = string.IsNullOrWhiteSpace(state.LastReloadKind) ? "-" : state.LastReloadKind;
        LastError = state.LastError;
        LoadedAssembliesSnapshot = state.LoadedAssemblies;

        var (collected, rooted) = state.AlcTracker.GetCounts();
        GcSummary = $"Collected: {collected} | Rooted: {rooted}";

        if (state.DefaultAlcConflicts.Count > 0)
        {
            DefaultAlcConflictText =
                $"Default ALC conflict: {string.Join(", ", state.DefaultAlcConflicts)}. Remove from Dynamo's packages folder and restart.";
            StatusBadge = "Default ALC!";
        }
        else if (!string.IsNullOrWhiteSpace(state.LastError))
        {
            DefaultAlcConflictText = string.Empty;
            StatusBadge = "Error";
        }
        else if (state.IsLoaded)
        {
            DefaultAlcConflictText = string.Empty;
            StatusBadge = $"#{state.Revision} {LastReloadKind}";
        }
        else
        {
            DefaultAlcConflictText = string.Empty;
            StatusBadge = "Unloaded";
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Tree node representing a managed target, assembly, type, or member in the CadAddinManager-style TreeView.</summary>
public sealed class TargetTreeNode : INotifyPropertyChanged
{
    private bool _isExpanded;
    private bool _isSelected;

    /// <summary>Display label.</summary>
    public string Label { get; }

    /// <summary>Optional tooltip text.</summary>
    public string TooltipText { get; }

    /// <summary>Owning target view-model.</summary>
    public TargetItemViewModel Owner { get; }

    /// <summary>True when this node represents the top-level managed target (shows Watch checkbox).</summary>
    public bool IsTargetRoot { get; }

    /// <summary>Child nodes.</summary>
    public ObservableCollection<TargetTreeNode> Children { get; } = [];

    /// <summary>Whether the node is expanded.</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set { if (_isExpanded != value) { _isExpanded = value; OnPropertyChanged(); } }
    }

    /// <summary>Whether the node is selected.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Creates a new tree node.</summary>
    public TargetTreeNode(string label, string tooltipText, TargetItemViewModel owner, bool isTargetRoot)
    {
        Label = label;
        TooltipText = tooltipText;
        Owner = owner;
        IsTargetRoot = isTargetRoot;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
