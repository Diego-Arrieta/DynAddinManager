using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using DynAddinManager.Core.Models;
using DynAddinManager.Core.Persistence;
using DynAddinManager.DynamoIntegration;

namespace DynAddinManager.UI;

/// <summary>
/// View-model backing the CadAddinManager-style floating window.
/// </summary>
public sealed class DynAddinManagerViewModel : INotifyPropertyChanged
{
    private readonly HotReloadOrchestrator _orchestrator;
    private readonly ConfigStore _configStore;
    private readonly ManagerConfig _config;
    private readonly Dispatcher? _dispatcher;

    private TargetItemViewModel? _selectedTarget;
    private bool _forceFullReload;
    private bool _isBusy;
    private string _statusText = "Ready";

    /// <summary>Observable list of managed targets.</summary>
    public ObservableCollection<TargetItemViewModel> Targets { get; } = [];

    /// <summary>Observable list of timestamped diagnostic log lines.</summary>
    public ObservableCollection<DiagnosticLogEntry> Logs { get; } = [];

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

    /// <summary>True when a target is selected in the list.</summary>
    public bool HasSelectedTarget => SelectedTarget is not null;

    /// <summary>True when the selected target has assemblies pinned in <c>AssemblyLoadContext.Default</c>.</summary>
    public bool HasDefaultAlcConflicts => SelectedTarget?.DefaultAlcConflictText.Length > 0;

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

    /// <summary>Short status summary displayed in the footer.</summary>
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

        AppendLog(new DiagnosticLogEntry(DateTimeOffset.UtcNow, DiagnosticLevel.Info, string.Empty, $"DynAddinManager ready ({Targets.Count} configured target(s)). Config: {_configStore.ConfigPath}"));
    }

    /// <summary>Adds a single DLL target.</summary>
    public async Task AddSingleDllAsync(string dllPath)
    {
        var fullPath = Path.GetFullPath(dllPath);
        if (Targets.Any(t => string.Equals(t.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase)))
        {
            SelectedTarget = Targets.First(t => string.Equals(t.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase));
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

        AddTargetInternal(target);
        await LoadTargetAsync(SelectedTarget!).ConfigureAwait(false);
    }

    /// <summary>Adds a Dynamo package folder target.</summary>
    public async Task AddPackageFolderAsync(string folderPath)
    {
        var fullPath = Path.GetFullPath(folderPath);
        if (Targets.Any(t => string.Equals(t.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase)))
        {
            SelectedTarget = Targets.First(t => string.Equals(t.SourcePath, fullPath, StringComparison.OrdinalIgnoreCase));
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

        AddTargetInternal(target);
        await LoadTargetAsync(SelectedTarget!).ConfigureAwait(false);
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

    /// <summary>Reloads a target with optional graph run.</summary>
    public async Task ReloadTargetAsync(TargetItemViewModel item, bool forceRunGraph)
    {
        var runAfter = forceRunGraph || item.AutoRunOnReload;
        await RunBusyAsync($"Reloading {item.DisplayName}...", () =>
            _orchestrator.ReloadTargetAsync(item.Model, GetReloadMode(), runAfter)).ConfigureAwait(false);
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
            StatusText = $"Removed {item.DisplayName}.";
        });
    }

    /// <summary>Runs GC check on the selected target (or all targets if none selected).</summary>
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

    /// <summary>Clears the diagnostic log.</summary>
    public void ClearLogs() => Logs.Clear();

    /// <summary>Formats all log entries as text for clipboard copy.</summary>
    public string ExportLogsText() => string.Join(Environment.NewLine, Logs.Select(l => l.FormatLine()));

    private ReloadMode GetReloadMode() => ForceFullReload ? ReloadMode.Full : ReloadMode.Auto;

    private void AddTargetInternal(ManagedTarget target)
    {
        _config.Targets.Add(target);
        SaveConfig();

        RunOnUi(() =>
        {
            var vm = CreateItemViewModel(target);
            Targets.Add(vm);
            SelectedTarget = vm;
        });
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
            RunOnUi(() => StatusText = ok ? "Ready" : "Completed with errors — see log below.");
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
    private string _statusKind = "idle";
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

    /// <summary>Source path.</summary>
    public string SourcePath => Model.SourcePath;

    /// <summary>Expandable assembly and type tree items.</summary>
    public ObservableCollection<AssemblyTreeItem> Assemblies { get; } = [];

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

    /// <summary>Status pill text.</summary>
    public string StatusBadge { get => _statusBadge; private set { _statusBadge = value; OnPropertyChanged(); } }

    /// <summary>Status category for styling (<c>loaded</c>, <c>conflict</c>, <c>error</c>, <c>idle</c>).</summary>
    public string StatusKind { get => _statusKind; private set { _statusKind = value; OnPropertyChanged(); } }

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

        var (collected, rooted) = state.AlcTracker.GetCounts();
        GcSummary = $"Collected: {collected} | Rooted: {rooted}";

        if (state.DefaultAlcConflicts.Count > 0)
        {
            DefaultAlcConflictText =
                $"Default ALC conflict detected: {string.Join(", ", state.DefaultAlcConflicts)}. " +
                "Remove this package from Dynamo's auto-loaded packages folder and restart Dynamo for full hot reload.";
            StatusBadge = "Default ALC!";
            StatusKind = "conflict";
        }
        else if (!string.IsNullOrWhiteSpace(state.LastError))
        {
            DefaultAlcConflictText = string.Empty;
            StatusBadge = "Error";
            StatusKind = "error";
        }
        else if (state.IsLoaded)
        {
            DefaultAlcConflictText = string.Empty;
            StatusBadge = $"Loaded #{state.Revision}";
            StatusKind = "loaded";
        }
        else
        {
            DefaultAlcConflictText = string.Empty;
            StatusBadge = "Unloaded";
            StatusKind = "idle";
        }

        Assemblies.Clear();
        foreach (var asmInfo in state.LoadedAssemblies)
        {
            var roles = new List<string>();
            if (asmInfo.HasZeroTouch) roles.Add("ZeroTouch");
            if (asmInfo.HasNodeModels) roles.Add("NodeModel");
            if (asmInfo.HasViewExtensions) roles.Add("ViewExt");
            if (asmInfo.HasExtensions) roles.Add("Ext");

            var asmNode = new AssemblyTreeItem(
                $"{asmInfo.AssemblyName}  [{string.Join(", ", roles)}]",
                asmInfo.OriginalPath);

            foreach (var typeInfo in asmInfo.DiscoveredNodes)
            {
                var typeNode = new AssemblyTreeItem($"[{typeInfo.Kind}] {typeInfo.FullName}", string.Empty);
                foreach (var member in typeInfo.Members)
                {
                    typeNode.Children.Add(new AssemblyTreeItem(member, string.Empty));
                }

                asmNode.Children.Add(typeNode);
            }

            Assemblies.Add(asmNode);
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Tree node representing a loaded assembly, type, or member.</summary>
public sealed class AssemblyTreeItem
{
    /// <summary>Node display label.</summary>
    public string Label { get; }

    /// <summary>Optional tooltip text.</summary>
    public string TooltipText { get; }

    /// <summary>Child nodes.</summary>
    public ObservableCollection<AssemblyTreeItem> Children { get; } = [];

    /// <summary>Creates a new tree node.</summary>
    public AssemblyTreeItem(string label, string tooltipText)
    {
        Label = label;
        TooltipText = tooltipText;
    }
}
