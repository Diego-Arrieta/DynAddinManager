using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DynAddinManager.Core.Loading;
using DynAddinManager.Core.Persistence;
using DynAddinManager.DynamoIntegration;
using DynAddinManager.UI;
using Dynamo.ViewModels;
using Dynamo.Wpf.Extensions;

namespace DynAddinManager.Extension;

/// <summary>
/// Dynamo <see cref="IViewExtension"/> entry point that installs the Harmony FFI loader patch,
/// attaches a live <see cref="Trace"/>/<see cref="Debug"/> listener, places a top-level
/// <c>DynAddinManager</c> menu next to <c>Packages</c> and <c>Help</c> with the three
/// CadAddinManager-style actions (<c>Add-In Manager Manual</c>, <c>Add-In Manager Faceless</c>,
/// <c>Show/Hide Dock Debug/Trace</c>), and hosts the floating WPF manager window.
/// </summary>
public sealed class DynAddinManagerViewExtension : IViewExtension
{
    private const BindingFlags AllInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    private ViewStartupParams? _startupParams;
    private ViewLoadedParams? _loadedParams;
    private HotReloadOrchestrator? _orchestrator;
    private DynAddinManagerViewModel? _viewModel;
    private DynAddinManagerWindow? _window;
    private LogControl? _dockLogControl;
    private bool _isDockOpen;
    private Menu? _hostMenu;
    private MenuItem? _topMenuItem;
    private ShadowCopyManager? _shadowCopyManager;
    private DiagnosticTraceListener? _traceListener;

    /// <inheritdoc />
    public string UniqueId => "7E6A3F12-9B4C-4D8E-A153-6C2F8D90B4A1";

    /// <inheritdoc />
    public string Name => "DynAddinManager";

    /// <inheritdoc />
    public void Startup(ViewStartupParams viewStartupParams)
    {
        _startupParams = viewStartupParams;
        _shadowCopyManager = new ShadowCopyManager();
        _shadowCopyManager.CleanupStaleDirectories();
        FfiLoaderPatch.Install();
    }

    /// <inheritdoc />
    public void Loaded(ViewLoadedParams viewLoadedParams)
    {
        _loadedParams = viewLoadedParams;
        if (_startupParams is null || _shadowCopyManager is null)
        {
            return;
        }

        if (viewLoadedParams.DynamoWindow is null ||
            viewLoadedParams.DynamoWindow.DataContext is not DynamoViewModel dynamoViewModel)
        {
            return;
        }

        var configStore = new ConfigStore();
        _orchestrator = new HotReloadOrchestrator(dynamoViewModel, _startupParams, viewLoadedParams, _shadowCopyManager);
        _viewModel = new DynAddinManagerViewModel(_orchestrator, configStore, viewLoadedParams.DynamoWindow.Dispatcher);

        _traceListener = new DiagnosticTraceListener(entry => _orchestrator.EmitExternalLog(entry));
        Trace.Listeners.Add(_traceListener);

        InstallTopLevelMenu(viewLoadedParams);

        viewLoadedParams.DynamoWindow.PreviewKeyDown += OnDynamoWindowKeyDown;

        // Automatically load any persisted targets marked LoadOnStartup.
        _ = _viewModel.LoadStartupTargetsAsync();
    }

    private void InstallTopLevelMenu(ViewLoadedParams viewLoadedParams)
    {
        _hostMenu = ResolveTopLevelMenu(viewLoadedParams);
        if (_hostMenu is null)
        {
            // Fallback if a future Dynamo host changes its top menu structure.
            var fallbackMenu = new MenuItem { Header = "DynAddinManager" };
            PopulateDropdownItems(fallbackMenu);
            viewLoadedParams.AddExtensionMenuItem(fallbackMenu);
            return;
        }

        _topMenuItem = new MenuItem { Header = "DynAddinManager" };

        // Mirror the style of Dynamo's existing Help / Packages top-level menu items.
        var referenceSibling = FindSiblingMenuItem(_hostMenu, "Help", "Packages");
        if (referenceSibling is not null)
        {
            if (referenceSibling.Style is not null)
            {
                _topMenuItem.Style = referenceSibling.Style;
            }

            _topMenuItem.FontSize = referenceSibling.FontSize;
            _topMenuItem.FontFamily = referenceSibling.FontFamily;
            _topMenuItem.Foreground = referenceSibling.Foreground;
            _topMenuItem.VerticalAlignment = referenceSibling.VerticalAlignment;
        }

        PopulateDropdownItems(_topMenuItem);

        // Insert directly after Help (or Packages if Help is absent), otherwise append.
        var helpIndex = FindMenuItemIndex(_hostMenu, "Help");
        var packagesIndex = FindMenuItemIndex(_hostMenu, "Packages");
        var insertIndex = helpIndex >= 0
            ? helpIndex + 1
            : packagesIndex >= 0
                ? packagesIndex + 1
                : _hostMenu.Items.Count;

        insertIndex = Math.Clamp(insertIndex, 0, _hostMenu.Items.Count);
        _hostMenu.Items.Insert(insertIndex, _topMenuItem);
    }

    private void PopulateDropdownItems(MenuItem root)
    {
        var manualItem = new MenuItem
        {
            Header = "Add-In Manager Manual",
            InputGestureText = "Ctrl+Shift+M",
            ToolTip = "Open the Dynamo Add-In Manager window to load, inspect, and hot-reload DLLs or packages."
        };
        manualItem.Click += (_, _) => ShowOrActivateWindow();

        var facelessItem = new MenuItem
        {
            Header = "Add-In Manager Faceless",
            InputGestureText = "Ctrl+Shift+R",
            ToolTip = "Hot-reload and run the last target (or all loaded targets) without opening the window."
        };
        facelessItem.Click += async (_, _) => await RunFacelessAsync();

        var dockItem = new MenuItem
        {
            Header = "Show/Hide Dock Debug/Trace",
            ToolTip = "Show or hide the dockable Debug/Trace listener panel in Dynamo's side bar."
        };
        dockItem.Click += (_, _) => ToggleDockDebugTrace();

        root.Items.Add(manualItem);
        root.Items.Add(facelessItem);
        root.Items.Add(dockItem);
    }

    private async Task RunFacelessAsync()
    {
        if (_viewModel is null)
        {
            return;
        }

        var ran = await _viewModel.RunFacelessAsync();
        if (!ran)
        {
            ShowOrActivateWindow();
        }
    }

    private void ToggleDockDebugTrace()
    {
        if (_loadedParams is null || _viewModel is null)
        {
            return;
        }

        if (_isDockOpen)
        {
            _loadedParams.CloseExtensioninInSideBar(this);
            _isDockOpen = false;
            return;
        }

        _dockLogControl ??= new LogControl { DataContext = _viewModel };
        _loadedParams.AddToExtensionsSideBar(this, _dockLogControl);
        _isDockOpen = true;
    }

    private void OnDynamoWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != (ModifierKeys.Control | ModifierKeys.Shift))
        {
            return;
        }

        if (e.Key == Key.M)
        {
            ShowOrActivateWindow();
            e.Handled = true;
        }
        else if (e.Key == Key.R && _viewModel is not null)
        {
            _ = RunFacelessAsync();
            e.Handled = true;
        }
    }

    private void ShowOrActivateWindow()
    {
        if (_viewModel is null || _loadedParams is null)
        {
            return;
        }

        if (_window is null || !_window.IsLoaded)
        {
            _window = new DynAddinManagerWindow(_viewModel)
            {
                Owner = _loadedParams.DynamoWindow
            };
            _window.Closed += (_, _) => _window = null;
            _window.Show();
        }
        else
        {
            if (_window.WindowState == WindowState.Minimized)
            {
                _window.WindowState = WindowState.Normal;
            }

            _window.Activate();
        }
    }

    private static Menu? ResolveTopLevelMenu(ViewLoadedParams viewLoadedParams)
    {
        if (typeof(ViewLoadedParams).GetField("dynamoMenu", AllInstance)?.GetValue(viewLoadedParams) is Menu menuFromParams)
        {
            return menuFromParams;
        }

        var dynamoView = typeof(ViewLoadedParams).GetField("dynamoView", AllInstance)?.GetValue(viewLoadedParams)
                         ?? viewLoadedParams.DynamoWindow;

        if (dynamoView is not null &&
            dynamoView.GetType().GetField("menu1", AllInstance)?.GetValue(dynamoView) is Menu menuFromView)
        {
            return menuFromView;
        }

        if (viewLoadedParams.DynamoWindow is not null)
        {
            return FindVisualChild<Menu>(viewLoadedParams.DynamoWindow);
        }

        return null;
    }

    private static MenuItem? FindSiblingMenuItem(Menu menu, params string[] headerNames)
    {
        foreach (var header in headerNames)
        {
            var idx = FindMenuItemIndex(menu, header);
            if (idx >= 0 && menu.Items[idx] is MenuItem mi)
            {
                return mi;
            }
        }

        return menu.Items.OfType<MenuItem>().FirstOrDefault();
    }

    private static int FindMenuItemIndex(Menu menu, string headerName)
    {
        for (var i = 0; i < menu.Items.Count; i++)
        {
            if (menu.Items[i] is MenuItem mi && mi.Header is string rawHeader)
            {
                var clean = rawHeader.Replace("_", string.Empty, StringComparison.Ordinal).Trim();
                if (string.Equals(clean, headerName, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                return match;
            }

            var nested = FindVisualChild<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public void Shutdown()
    {
        if (_loadedParams?.DynamoWindow is not null)
        {
            _loadedParams.DynamoWindow.PreviewKeyDown -= OnDynamoWindowKeyDown;
        }

        if (_isDockOpen && _loadedParams is not null)
        {
            try
            {
                _loadedParams.CloseExtensioninInSideBar(this);
            }
            catch (Exception)
            {
                // Ignore host teardown races.
            }

            _isDockOpen = false;
        }

        if (_hostMenu is not null && _topMenuItem is not null)
        {
            _hostMenu.Items.Remove(_topMenuItem);
            _topMenuItem = null;
            _hostMenu = null;
        }

        if (_traceListener is not null)
        {
            Trace.Listeners.Remove(_traceListener);
            _traceListener.Dispose();
            _traceListener = null;
        }

        _window?.Close();
        _window = null;
        _dockLogControl = null;
        _viewModel = null;
        _orchestrator?.Dispose();
        _orchestrator = null;
        FfiLoaderPatch.Uninstall();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Shutdown();
    }
}
