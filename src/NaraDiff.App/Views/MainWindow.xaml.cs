using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using NaraDiff.App.Controls;
using NaraDiff.App.Services;
using NaraDiff.Core.Services;
using NaraDiff.Core.Settings;
using NaraDiff.Infrastructure.Logging;

namespace NaraDiff.App.Views;

/// <summary>
/// The application window: the toolbar, the comparison tabs, the options flyout and the status bar.
/// Every toolbar command is routed to the active tab through <see cref="IComparisonView"/>.
/// </summary>
public partial class MainWindow : Window
{
    private const int StartRecentLimit = 5;
    private readonly ISettingsStore _store;
    private readonly FileLogger _logger;
    private readonly AppSettings _settings;
    private DiffOptionsPanel? _optionsPanel;
    private TabItem? _recentTab;

    public MainWindow(AppSettings settings, ISettingsStore store, FileLogger logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(logger);
        _settings = settings;
        _store = store;
        _logger = logger;
        InitializeComponent();
        Width = Math.Max(760, settings.WindowWidth);
        Height = Math.Max(480, settings.WindowHeight);
        if (settings.WindowMaximized) WindowState = WindowState.Maximized;
        VersionText.Text = $"NaraDiff {Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0"}";
        OptionSummary.Text = settings.DiffOptions.Describe();
        StartRecentList.OpenRequested += Recent_OpenRequested;
        RefreshRecentComparisons();
        Closing += MainWindow_Closing;
        SourceInitialized += (_, _) => WindowChrome.ApplyTheme(this, _settings.Theme);
        ThemeService.Changed += (_, _) => WindowChrome.ApplyTheme(this, _settings.Theme);
        // Coming back from a terminal or another Git tool: the index may have changed there.
        Activated += (_, _) => { if (ActiveView is FileCompareView fileView) _ = fileView.RefreshGitStageStateAsync(); };
    }

    private IComparisonView? ActiveView => (Tabs.SelectedItem as TabItem)?.Content as IComparisonView;

    /// <summary>
    /// Opens what the command line asked for: two files, two folders, or a three way merge
    /// (<c>NaraDiff base local remote [merged]</c>). With no paths nothing is opened and the window
    /// starts empty, on its start screen.
    /// </summary>
    public async Task HandleCommandLineAsync(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var paths = args.Where(argument => !argument.StartsWith('-') && !argument.StartsWith('/')).ToList();
        var merge = args.Any(argument => argument is "-m" or "--merge" or "/m");
        try
        {
            if (paths.Count >= 3 || (merge && paths.Count == 3))
            {
                await NewMergeAsync(paths[0], paths[1], paths[2], paths.Count > 3 ? paths[3] : paths[1]);
                return;
            }
            if (paths.Count == 2)
            {
                if (Directory.Exists(paths[0]) && Directory.Exists(paths[1])) await NewFolderCompareAsync(paths[0], paths[1]);
                else await NewFileCompareAsync(paths[0], paths[1]);
                return;
            }
            if (paths.Count == 1)
            {
                if (Directory.Exists(paths[0])) await NewFolderCompareAsync(paths[0], null);
                else await NewFileCompareAsync(paths[0], null);
            }
            // Nothing on the command line opens nothing: the window starts on the start screen, where
            // the three tiles ask what to compare, rather than on an empty file comparison.
        }
        catch (Exception ex)
        {
            _logger.Error("command-line", ex);
            MessageBox.Show(this, $"The command line could not be opened: {ex.Message}", "NaraDiff", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (Tabs.Items.Count != 0 || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void Window_PreviewDrop(object sender, DragEventArgs e)
    {
        if (Tabs.Items.Count != 0 || e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
        e.Handled = true;
        var folders = paths.Where(Directory.Exists).ToArray();
        if (folders.Length > 0)
        {
            await NewFolderCompareAsync(folders[0], folders.Length > 1 ? folders[1] : null);
            return;
        }
        var files = paths.Where(File.Exists).ToArray();
        if (files.Length > 0) await NewFileCompareAsync(files[0], files.Length > 1 ? files[1] : null);
    }

    // ---------- tabs ----------

    private TabItem AddTab(FrameworkElement view, string? tabTitle = null)
    {
        var api = view as IComparisonView;
        var item = new TabItem { Content = view };
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Text = api?.Title ?? tabTitle, MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis };
        var close = new IconButton
        {
            Icon = TryFindResource("IconClose") as System.Windows.Media.Geometry,
            Margin = new Thickness(6, 0, -4, 0),
            Height = 20,
            MinWidth = 20,
            LayoutTransform = new System.Windows.Media.ScaleTransform(0.5, 0.5),
            ToolTip = "Close this tab (Ctrl+W)"
        };
        close.Click += (_, _) => CloseTab(item);
        Grid.SetColumn(close, 1);
        header.Children.Add(title);
        header.Children.Add(close);
        item.Header = header;
        if (api is not null)
        {
            api.TitleChanged += (_, _) => title.Text = api.Title;
            api.StatusChanged += (_, _) =>
            {
                if (ReferenceEquals(ActiveView, api)) StatusText.Text = api.StatusText;
            };
        }
        Tabs.Items.Add(item);
        Tabs.SelectedItem = item;
        StartPanel.Visibility = Visibility.Collapsed;
        UpdateCommandState();
        return item;
    }

    private void CloseTab(TabItem item)
    {
        if (item.Content is IComparisonView view)
        {
            if (view.HasUnsavedChanges &&
                MessageBox.Show(this, "This comparison has unsaved changes. Close it anyway?", "NaraDiff", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
                return;
            view.Close();
        }
        if (ReferenceEquals(item, _recentTab)) _recentTab = null;
        Tabs.Items.Remove(item);
        StartPanel.Visibility = Tabs.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = ActiveView?.StatusText ?? string.Empty;
        UpdateCommandState();
    }

    private async Task NewFileCompareAsync(string? left, string? right, string? leftLabel = null,
        string? rightLabel = null, string? gitRoot = null, bool rememberComparison = true)
    {
        var view = new FileCompareView(_settings, _logger);
        if (rememberComparison) view.ComparisonCompleted += TrackComparison();
        view.FolderComparisonRequested += async (_, pair) => await SwitchToFolderCompareAsync(view, pair.Left, pair.Right);
        if (leftLabel is not null || rightLabel is not null) view.SetPaneLabels(leftLabel, rightLabel);
        if (gitRoot is not null)
        {
            view.EnableGitStaging(gitRoot);
            // Keep the "staged" labels of every version-control tab on that repository current.
            view.GitIndexChanged += async (_, root) =>
            {
                foreach (var folder in Tabs.Items.OfType<TabItem>().Select(tab => tab.Content).OfType<FolderCompareView>().ToList())
                    await folder.RefreshGitStatusAsync(root);
            };
        }
        AddTab(view);
        await view.OpenAsync(left, right);
    }

    private async Task SwitchToFolderCompareAsync(FileCompareView source, string? left, string? right)
    {
        var item = Tabs.Items.OfType<TabItem>().FirstOrDefault(tab => ReferenceEquals(tab.Content, source));
        if (item is null) return;
        Tabs.Items.Remove(item);
        source.Close();
        StartPanel.Visibility = Tabs.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        await NewFolderCompareAsync(left, right);
    }

    private async Task NewFolderCompareAsync(string? left, string? right)
    {
        var view = new FolderCompareView(_settings, _logger);
        TrackFolderComparison(view);
        AddTab(view);
        await view.OpenAsync(left, right);
    }

    private async Task NewMergeAsync(string? basePath, string? left, string? right, string? output)
    {
        var view = new MergeView(_settings, _logger);
        AddTab(view);
        await view.OpenAsync(basePath, left, right, output);
    }

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, Tabs)) return;
        StatusText.Text = ActiveView?.StatusText ?? string.Empty;
        // The index may have changed in another tab (staging from the version-control tree).
        if (ActiveView is FileCompareView fileView) _ = fileView.RefreshGitStageStateAsync();
        UpdateCommandState();
    }

    /// <summary>The copy commands are only enabled for views that can apply changes.</summary>
    private void UpdateCommandState()
    {
        var canApply = ActiveView?.CanApplyChanges == true;
        ToRightButton.IsEnabled = canApply;
        ToLeftButton.IsEnabled = canApply;
        AllToRightButton.IsEnabled = canApply;
        AllToLeftButton.IsEnabled = canApply;
    }

    // ---------- toolbar ----------

    private async void NewFileCompare_Click(object sender, RoutedEventArgs e) => await NewFileCompareAsync(null, null);

    private async void NewFolderCompare_Click(object sender, RoutedEventArgs e) => await NewFolderCompareAsync(null, null);

    private async void NewVersionControl_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Select a Git repository" };
        var recent = _settings.RecentFolders.FirstOrDefault(Directory.Exists);
        if (recent is not null) dialog.InitialDirectory = recent;
        if (dialog.ShowDialog(this) != true) return;
        await NewVersionControlAsync(dialog.FolderName);
    }

    private async Task NewVersionControlAsync(string? folder, string? revision = null)
    {
        var view = new FolderCompareView(_settings, _logger, versionControl: true);
        TrackFolderComparison(view);
        AddTab(view);
        await view.OpenAsync(folder, null, revision);
    }

    private void TrackFolderComparison(FolderCompareView view)
    {
        view.ComparisonCompleted += TrackComparison();
        view.FileComparisonRequested += async (_, pair) =>
            await NewFileCompareAsync(pair.Left, pair.Right, pair.LeftLabel, pair.RightLabel, pair.GitRoot, rememberComparison: false);
    }

    private EventHandler<RecentComparison> TrackComparison()
    {
        RecentComparison? lastComparison = null;
        return (_, comparison) =>
        {
            // A tab can recompute its comparison as the user types or changes options.
            if (comparison == lastComparison) return;
            lastComparison = comparison;
            if (_settings.RememberComparison(comparison)) RefreshRecentComparisons();
        };
    }

    private void RefreshRecentComparisons()
    {
        var comparisons = _settings.RecentComparisons;
        StartRecentList.SetComparisons(comparisons.Take(StartRecentLimit));
        StartHistory.Visibility = comparisons.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_recentTab?.Content is ScrollViewer { Content: RecentComparisonsList list })
            list.SetComparisons(comparisons);
    }

    private void Recent_Click(object sender, RoutedEventArgs e)
    {
        if (_recentTab is not null)
        {
            Tabs.SelectedItem = _recentTab;
            return;
        }

        var list = new RecentComparisonsList { MaxWidth = 900 };
        list.OpenRequested += Recent_OpenRequested;
        list.SetComparisons(_settings.RecentComparisons);
        var scroll = new ScrollViewer
        {
            Content = list, Padding = new Thickness(20), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        scroll.SetResourceReference(Control.BackgroundProperty, "StartBackground");
        _recentTab = AddTab(scroll, "Recent comparisons");
    }

    private async void Recent_OpenRequested(object? sender, RecentComparison comparison)
    {
        var missingPath = await Task.Run(() =>
        {
            bool Exists(string path) => comparison.Kind == RecentComparisonKind.File ? File.Exists(path) : Directory.Exists(path);
            if (!Exists(comparison.LeftPath)) return comparison.LeftPath;
            return comparison.RightPath is { } right && !Exists(right) ? right : null;
        });
        if (missingPath is not null)
        {
            MessageBox.Show(this, $"This comparison path is unavailable:\n\n{missingPath}",
                "NaraDiff", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        switch (comparison.Kind)
        {
            case RecentComparisonKind.File:
                await NewFileCompareAsync(comparison.LeftPath, comparison.RightPath);
                break;
            case RecentComparisonKind.Folder:
                await NewFolderCompareAsync(comparison.LeftPath, comparison.RightPath);
                break;
            case RecentComparisonKind.VersionControl:
                await NewVersionControlAsync(comparison.LeftPath, comparison.Revision);
                break;
        }
    }

    private async void NewMerge_Click(object sender, RoutedEventArgs e) => await NewMergeAsync(null, null, null, null);

    private async void Open_Click(object sender, RoutedEventArgs e) => await NewFileCompareAsync(PickFile("Select the left file"), null);

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveView is null) return;
        await ActiveView.SaveAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveView is null) return;
        await ActiveView.RefreshAsync();
    }

    private void Previous_Click(object sender, RoutedEventArgs e) => ActiveView?.PreviousChange();

    private void Next_Click(object sender, RoutedEventArgs e) => ActiveView?.NextChange();

    private void ToRight_Click(object sender, RoutedEventArgs e) => ActiveView?.ApplyToRight();

    private void ToLeft_Click(object sender, RoutedEventArgs e) => ActiveView?.ApplyToLeft();

    private void AllToRight_Click(object sender, RoutedEventArgs e) => ActiveView?.ApplyAllToRight();

    private void AllToLeft_Click(object sender, RoutedEventArgs e) => ActiveView?.ApplyAllToLeft();

    private void Search_Click(object sender, RoutedEventArgs e) => ActiveView?.FocusSearch();

    private void OptionsToggle_Click(object sender, RoutedEventArgs e) => ShowOptions(OptionsToggle.IsChecked == true);

    private void ShowOptions(bool visible)
    {
        OptionsToggle.IsChecked = visible;
        if (!visible)
        {
            OptionsHost.Visibility = Visibility.Collapsed;
            return;
        }
        if (_optionsPanel is null)
        {
            _optionsPanel = new DiffOptionsPanel(_settings);
            _optionsPanel.OptionsChanged += (_, options) =>
            {
                OptionSummary.Text = options.Describe();
                foreach (var item in Tabs.Items.OfType<TabItem>())
                    if (item.Content is IComparisonView view) view.ApplyDiffOptions(options);
            };
            _optionsPanel.CloseRequested += (_, _) => ShowOptions(false);
            OptionsHost.Content = _optionsPanel;
        }
        _optionsPanel.Load(_settings.DiffOptions);
        OptionsHost.Visibility = Visibility.Visible;
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var window = new SettingsWindow(_settings) { Owner = this };
        window.SettingsApplied += (_, _) =>
        {
            foreach (var item in Tabs.Items.OfType<TabItem>())
                if (item.Content is IComparisonView view) view.ApplySettings(_settings);
        };
        window.ShowDialog();
        _ = _store.SaveAsync(_settings);
    }

    // ---------- keyboard ----------

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var control = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var alt = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        switch (e.Key)
        {
            case Key.F7 when !shift:
                ActiveView?.NextChange();
                break;
            case Key.F7 when shift:
                ActiveView?.PreviousChange();
                break;
            case Key.F8 when ActiveView is MergeView merge && !shift:
                merge.NextConflict();
                break;
            case Key.F8 when ActiveView is MergeView previous && shift:
                previous.PreviousConflict();
                break;
            case Key.F5:
                _ = ActiveView?.RefreshAsync();
                break;
            case Key.S when control:
                _ = ActiveView?.SaveAsync();
                break;
            case Key.F when control:
                ActiveView?.FocusSearch();
                break;
            case Key.P when control:
                ShowOptions(OptionsToggle.IsChecked != true);
                break;
            case Key.N when control && shift:
                NewFolderCompare_Click(sender, e);
                break;
            case Key.N when control:
                NewFileCompare_Click(sender, e);
                break;
            case Key.M when control:
                NewMerge_Click(sender, e);
                break;
            case Key.G when control:
                NewVersionControl_Click(sender, e);
                break;
            case Key.W when control:
                if (Tabs.SelectedItem is TabItem item) CloseTab(item);
                break;
            case Key.Right when alt && control:
                if (ActiveView?.CanApplyChanges == true) ActiveView.ApplyAllToRight();
                break;
            case Key.Left when alt && control:
                if (ActiveView?.CanApplyChanges == true) ActiveView.ApplyAllToLeft();
                break;
            case Key.Right when alt:
                if (ActiveView?.CanApplyChanges == true) ActiveView.ApplyToRight();
                break;
            case Key.Left when alt:
                if (ActiveView?.CanApplyChanges == true) ActiveView.ApplyToLeft();
                break;
            case Key.D1 when alt && ActiveView is MergeView left:
                left.TakeLeft();
                break;
            case Key.D2 when alt && ActiveView is MergeView baseView:
                baseView.TakeBase();
                break;
            case Key.D3 when alt && ActiveView is MergeView right:
                right.TakeRight();
                break;
            case Key.B when alt && ActiveView is MergeView both:
                both.TakeBoth();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    // ---------- helpers ----------

    private string? PickFile(string title, string? initialDirectory = null)
    {
        var dialog = new OpenFileDialog { Title = title, CheckFileExists = true };
        if (!string.IsNullOrEmpty(initialDirectory) && Directory.Exists(initialDirectory)) dialog.InitialDirectory = initialDirectory;
        else if (_settings.RecentFiles.Count > 0)
        {
            var directory = Path.GetDirectoryName(_settings.RecentFiles[0]);
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory)) dialog.InitialDirectory = directory;
        }
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        var unsaved = Tabs.Items.OfType<TabItem>().Select(item => item.Content).OfType<IComparisonView>().Count(view => view.HasUnsavedChanges);
        if (unsaved > 0 &&
            MessageBox.Show(this, $"{unsaved} comparison(s) have unsaved changes. Exit anyway?", "NaraDiff", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
        {
            e.Cancel = true;
            return;
        }
        _settings.WindowMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            _settings.WindowWidth = Width;
            _settings.WindowHeight = Height;
        }
        foreach (var view in Tabs.Items.OfType<TabItem>().Select(item => item.Content).OfType<IComparisonView>()) view.Close();
        // Saving has to finish before the process ends, but waiting on the dispatcher thread would
        // deadlock the continuations, so the write runs on the thread pool.
        try
        {
            Task.Run(() => _store.SaveAsync(_settings)).Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException ex)
        {
            _logger.Error("settings-save", ex);
        }
    }
}
