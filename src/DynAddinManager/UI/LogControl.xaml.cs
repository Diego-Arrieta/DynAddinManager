using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;

namespace DynAddinManager.UI;

/// <summary>
/// Reusable Debug/Trace and diagnostic log control used both in the Manager's Listener tab
/// and in Dynamo's dockable Extensions SideBar.
/// </summary>
public partial class LogControl : UserControl
{
    private INotifyCollectionChanged? _subscribedLogs;

    /// <summary>Initializes the log control.</summary>
    public LogControl()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_subscribedLogs is not null)
        {
            _subscribedLogs.CollectionChanged -= OnLogsCollectionChanged;
            _subscribedLogs = null;
        }

        if (DataContext is DynAddinManagerViewModel vm)
        {
            _subscribedLogs = vm.Logs;
            _subscribedLogs.CollectionChanged += OnLogsCollectionChanged;
        }
    }

    private void OnLogsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add &&
            ChkAutoScroll.IsChecked == true &&
            LogListBox.Items.Count > 0)
        {
            LogListBox.ScrollIntoView(LogListBox.Items[^1]);
        }
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is DynAddinManagerViewModel vm)
        {
            vm.ClearLogs();
        }
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is DynAddinManagerViewModel vm)
        {
            var text = vm.ExportLogsText();
            if (!string.IsNullOrEmpty(text))
            {
                Clipboard.SetText(text);
            }
        }
    }

    private async void OnCheckGcClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is DynAddinManagerViewModel vm)
        {
            await vm.CheckGcAsync();
        }
    }
}
