using DynAddinManager.Core.Models;

namespace DynAddinManager.Core.Loading;

/// <summary>
/// Watches a <see cref="ManagedTarget"/> for build output changes with debouncing and resilience
/// against build scripts that delete and recreate package directories.
/// </summary>
public sealed class TargetWatcher : IDisposable
{
    private readonly ManagedTarget _target;
    private readonly string _watchRoot;
    private readonly string _filterPrefix;
    private readonly bool _isSingleDll;
    private readonly int _debounceMs;
    private readonly FileSystemWatcher _watcher;
    private readonly Timer _debounceTimer;
    private readonly object _gate = new();
    private bool _disposed;

    /// <summary>Raised on a thread-pool thread once changes settle and primary DLLs are readable.</summary>
    public event Action<ManagedTarget>? TargetChanged;

    /// <summary>Associated target.</summary>
    public ManagedTarget Target => _target;

    /// <summary>
    /// Creates and activates a watcher for <paramref name="target"/>.
    /// </summary>
    public TargetWatcher(ManagedTarget target, int debounceMs = 450)
    {
        ArgumentNullException.ThrowIfNull(target);
        _target = target;
        _debounceMs = Math.Max(100, debounceMs);

        var fullSource = Path.GetFullPath(target.SourcePath);
        _isSingleDll = target.Kind == TargetKind.SingleDll;

        if (_isSingleDll)
        {
            _watchRoot = Path.GetDirectoryName(fullSource)
                ?? throw new InvalidOperationException($"Cannot determine parent directory for '{fullSource}'.");
            _filterPrefix = fullSource;
        }
        else
        {
            // Watch the parent directory so RemoveDir + MakeDir during StageDynamoPackage
            // does not kill the watcher handle.
            var parent = Directory.GetParent(fullSource.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            _watchRoot = parent?.FullName ?? fullSource;
            _filterPrefix = fullSource.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        }

        _debounceTimer = new Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);

        _watcher = new FileSystemWatcher(_watchRoot)
        {
            IncludeSubdirectories = !_isSingleDll,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            EnableRaisingEvents = false
        };

        _watcher.Changed += OnFsEvent;
        _watcher.Created += OnFsEvent;
        _watcher.Renamed += OnRenamedEvent;
        _watcher.EnableRaisingEvents = true;
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e)
    {
        if (IsRelevantPath(e.FullPath))
        {
            ScheduleDebounce();
        }
    }

    private void OnRenamedEvent(object sender, RenamedEventArgs e)
    {
        if (IsRelevantPath(e.FullPath) || IsRelevantPath(e.OldFullPath))
        {
            ScheduleDebounce();
        }
    }

    private bool IsRelevantPath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return false;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(fullPath);
        }
        catch (Exception)
        {
            return false;
        }

        if (_isSingleDll)
        {
            if (string.Equals(normalized, _filterPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var targetBase = Path.GetFileNameWithoutExtension(_filterPrefix);
            var changedName = Path.GetFileName(normalized);
            return changedName.Equals(targetBase + ".pdb", StringComparison.OrdinalIgnoreCase) ||
                   changedName.Equals(targetBase + ".xml", StringComparison.OrdinalIgnoreCase) ||
                   changedName.Equals(targetBase + "_DynamoCustomization.xml", StringComparison.OrdinalIgnoreCase);
        }

        if (!normalized.StartsWith(_filterPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var ext = Path.GetExtension(normalized);
        return ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".xml", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".json", StringComparison.OrdinalIgnoreCase);
    }

    private void ScheduleDebounce()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _debounceTimer.Change(_debounceMs, Timeout.Infinite);
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
        }

        if (!ArePrimaryFilesReady())
        {
            // Build may still be staging; retry shortly.
            lock (_gate)
            {
                if (!_disposed)
                {
                    _debounceTimer.Change(Math.Min(300, _debounceMs), Timeout.Infinite);
                }
            }

            return;
        }

        TargetChanged?.Invoke(_target);
    }

    private bool ArePrimaryFilesReady()
    {
        if (_isSingleDll)
        {
            return CanOpenRead(_filterPrefix);
        }

        var packageDir = _filterPrefix.TrimEnd(Path.DirectorySeparatorChar);
        var dlls = PackageManifest.ResolvePrimaryDllPaths(packageDir);
        return dlls.Count > 0 && dlls.All(CanOpenRead);
    }

    private static bool CanOpenRead(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return fs.Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _watcher.EnableRaisingEvents = false;
            _watcher.Changed -= OnFsEvent;
            _watcher.Created -= OnFsEvent;
            _watcher.Renamed -= OnRenamedEvent;
            _watcher.Dispose();
            _debounceTimer.Dispose();
        }
    }
}
