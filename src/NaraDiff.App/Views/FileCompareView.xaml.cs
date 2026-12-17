using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using NaraDiff.App.Controls;
using NaraDiff.App.Services;
using NaraDiff.Core.Diff;
using NaraDiff.Core.Services;
using NaraDiff.Core.Settings;
using NaraDiff.Core.Text;
using NaraDiff.Infrastructure.IO;
using NaraDiff.Infrastructure.Logging;

namespace NaraDiff.App.Views;

/// <summary>
/// The two file comparison: two editors, the curved connectors between them, the overview ruler and
/// the hunk commands. Comparisons run in the background and are debounced while typing.
/// </summary>
public partial class FileCompareView : UserControl, IComparisonView, IDisposable
{
    private readonly ITextFileService _files = new TextFileService();
    private readonly FileChangeWatcher _watcher = new();
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly FileLogger _logger;
    private readonly List<(int Line, TextSpan Span)> _leftMatches = [];
    private readonly List<(int Line, TextSpan Span)> _rightMatches = [];

    private AppSettings _settings;
    private DiffOptions _options;
    private DiffResult _diff = DiffResult.Empty;
    private CancellationTokenSource? _comparison;
    private byte[]? _leftBytes;
    private byte[]? _rightBytes;
    private DiffTextEditor? _scrollLeader;
    private DiffTextEditor? _lastFocusedEditor;
    private int _programmaticScrolls;
    private bool _realignPending;
    private bool _realignForced;
    private bool _appliedWordWrap;
    private PaneNavigation? _pendingNavigation;
    private (DiffBlock Block, DiffTextEditor Editor, int CaretOffset)? _navigatedBoundary;
    private readonly PaneFollower _leftFollower = new();
    private readonly PaneFollower _rightFollower = new();
    private readonly Dictionary<DiffTextEditor, Vector> _lastOffsets = [];
    private bool _loading;
    private int _openingFiles;
    private bool _disposed;
    private string? _pendingReloadPath;
    private int _matchIndex = -1;

    public FileCompareView(AppSettings settings, FileLogger logger)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        _settings = settings;
        _logger = logger;
        _options = settings.DiffOptions.Sanitized();
        InitializeComponent();
        LeftEditor.PlaceScrollBarOnTheLeft();
        RightEditor.Padding = new Thickness(0, RightEditor.Padding.Top, RightEditor.Padding.Right, RightEditor.Padding.Bottom);

        LeftHeader.BrowseRequested += (_, _) => Browse(true);
        RightHeader.BrowseRequested += (_, _) => Browse(false);
        LeftHeader.ReloadRequested += async (_, _) => await ReloadAsync(true);
        RightHeader.ReloadRequested += async (_, _) => await ReloadAsync(false);
        LeftHeader.SaveRequested += async (_, _) => await SaveSideAsync(true);
        RightHeader.SaveRequested += async (_, _) => await SaveSideAsync(false);
        LeftHeader.StageRequested += async (_, _) => await StageSideAsync(true);
        RightHeader.StageRequested += async (_, _) => await StageSideAsync(false);
        LeftHeader.PathCommitted += async (_, path) => await LoadSideAsync(true, path);
        RightHeader.PathCommitted += async (_, path) => await LoadSideAsync(false, path);
        LeftSettings.EncodingChanged += async (_, choice) => await ReinterpretAsync(true, choice);
        RightSettings.EncodingChanged += async (_, choice) => await ReinterpretAsync(false, choice);
        LeftSettings.LineEndingChanged += (_, _) => UpdateHeaders();
        RightSettings.LineEndingChanged += (_, _) => UpdateHeaders();

        Connector.LeftEditor = LeftEditor;
        Connector.RightEditor = RightEditor;
        Connector.Action += Connector_Action;
        Connector.LinkActivated += (_, link) => { if (link.Tag is DiffBlock block) GoToBlock(block); };
        Ruler.Editor = RightEditor;
        Ruler.LineRequested += (_, line) => ScrollBothToRightLine(line);

        foreach (var editor in new[] { LeftEditor, RightEditor })
        {
            var pane = editor;
            var isLeftPane = ReferenceEquals(pane, LeftEditor);
            editor.ViewChanged += Editor_ViewChanged;
            editor.TextArea.TextView.VisualLinesChanged += (_, _) => ScheduleRealign();
            editor.TextChanged += Editor_TextChanged;
            editor.CaretLineChanged += (_, _) => UpdateCaretState();
            // Whoever the user touches last leads the synchronised scrolling, and touching a pane
            // ends any jump that was still being re-applied while word-wrapped lines got measured.
            editor.PreviewMouseWheel += (_, _) => TakeLead(pane);
            editor.PreviewMouseDown += (_, _) => TakeLead(pane);
            editor.PanStarted += (_, _) => TakeLead(pane);
            editor.PreviewKeyDown += (_, _) => TakeLead(pane);
            editor.GotKeyboardFocus += (_, _) =>
            {
                _lastFocusedEditor = pane;
                TakeLead(pane);
                UpdateCaretState();
            };
            editor.AllowDrop = true;
            editor.PreviewDragEnter += (_, e) => SetFileDropEffect(e);
            editor.PreviewDragOver += (_, e) => SetFileDropEffect(e);
            editor.PreviewDrop += (_, e) => HandleFileDrop(isLeftPane, e);
        }
        _debounce.Tick += async (_, _) => { _debounce.Stop(); await CompareAsync(); };
        _watcher.FileChanged += (_, path) => Dispatcher.BeginInvoke(() => OnDiskChange(path));
        ThemeService.Changed += OnThemeChanged;
        ApplySettings(settings);
        UpdateHeaders();
        UpdateFooter();
    }

    public event EventHandler? TitleChanged;

    public event EventHandler? StatusChanged;

    internal event EventHandler<RecentComparison>? ComparisonCompleted;

    public event EventHandler<(string? Left, string? Right)>? FolderComparisonRequested;

    private string? _leftLabel;
    private string? _rightLabel;
    /// <summary>The repository this comparison was opened from in version-control mode; null otherwise.</summary>
    private string? _gitRoot;
    private GitRepository? _gitRepository;
    /// <summary>The status of each side's file against HEAD, as last read; null when it has no changes or is not in the repository.</summary>
    private GitStatusEntry? _leftGitStatus;
    private GitStatusEntry? _rightGitStatus;
    private int _gitStatusVersion;
    private bool _goToFirstChange;

    public string Title
    {
        get
        {
            if (_leftLabel is not null && _rightLabel is not null)
                return $"{ComparedFileName()} ({_leftLabel}, {_rightLabel})";
            var (left, right) = PathNaming.Shorten(LeftEditor.FilePath, RightEditor.FilePath);
            return $"{left} — {right}";
        }
    }

    private string ComparedFileName()
    {
        var name = System.IO.Path.GetFileName(LeftEditor.FilePath);
        if (string.IsNullOrEmpty(name)) name = System.IO.Path.GetFileName(RightEditor.FilePath);
        return string.IsNullOrEmpty(name) ? "untitled" : name;
    }

    public void SetPaneLabels(string? left, string? right)
    {
        _leftLabel = left;
        _rightLabel = right;
        UpdateHeaders();
        TitleChanged?.Invoke(this, EventArgs.Empty);
    }

    public string StatusText { get; private set; } = "No comparison yet";

    public bool HasUnsavedChanges => LeftEditor.IsModified || RightEditor.IsModified;

    public bool CanApplyChanges => true;

    public DiffResult CurrentDiff => _diff;

    private bool IsBinaryMode => LeftEditor.IsBinaryContent || RightEditor.IsBinaryContent;

    private DiffTextEditor ActiveEditor =>
        RightEditor.TextArea.IsKeyboardFocusWithin ? RightEditor
        : LeftEditor.TextArea.IsKeyboardFocusWithin ? LeftEditor
        : _lastFocusedEditor ?? LeftEditor;

    /// <summary>Loads both sides and runs the first comparison.</summary>
    public async Task OpenAsync(string? leftPath, string? rightPath)
    {
        _openingFiles++;
        try
        {
            if (!string.IsNullOrWhiteSpace(leftPath)) await LoadSideAsync(true, leftPath);
            if (!string.IsNullOrWhiteSpace(rightPath)) await LoadSideAsync(false, rightPath);
        }
        finally
        {
            _openingFiles--;
        }
        _goToFirstChange = true;
        await CompareAsync();
    }

    public void ApplySettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        _options = settings.DiffOptions.Sanitized();
        LeftEditor.ApplyAppearance(settings);
        RightEditor.ApplyAppearance(settings);
        Connector.ShowRibbons = settings.ShowConnectors;
        _debounce.Interval = TimeSpan.FromMilliseconds(Math.Max(1, settings.DiffDebounceMilliseconds));
        _watcher.IsEnabled = settings.WatchFilesForChanges;
        UpdateVisuals();
        // Switching word wrap changes every line's height; line the panes up again once that is laid out.
        if (settings.WordWrap != _appliedWordWrap) ScheduleRealign(force: true);
        _appliedWordWrap = settings.WordWrap;
    }

    public void ApplyDiffOptions(DiffOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Sanitized();
        ScheduleCompare(immediate: true);
    }

    public Task RefreshAsync() => ReloadBothAsync();

    public async Task<bool> SaveAsync()
    {
        var saved = true;
        if (LeftEditor.IsModified) saved &= await SaveSideAsync(true);
        if (RightEditor.IsModified) saved &= await SaveSideAsync(false);
        return saved;
    }

    public void NextChange() => Navigate(true);

    public void PreviousChange() => Navigate(false);

    public void ApplyToRight() => ApplyBlocks(BlocksForCommand(), ConnectorDirection.ToRight);

    public void ApplyToLeft() => ApplyBlocks(BlocksForCommand(), ConnectorDirection.ToLeft);

    public void ApplyAllToRight() => ApplyAll(ConnectorDirection.ToRight);

    public void ApplyAllToLeft() => ApplyAll(ConnectorDirection.ToLeft);

    public void FocusSearch()
    {
        SearchBar.Visibility = Visibility.Visible;
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    public void Close() => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ThemeService.Changed -= OnThemeChanged;
        _debounce.Stop();
        _comparison?.Cancel();
        _watcher.Dispose();
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        LeftEditor.ApplyAppearance(_settings);
        RightEditor.ApplyAppearance(_settings);
        UpdateVisuals();
    }

    // ---------- loading and saving ----------

    private void Browse(bool left)
    {
        var dialog = new OpenFileDialog
        {
            Title = left ? "Select the left file" : "Select the right file",
            CheckFileExists = true
        };
        var current = left ? LeftEditor.FilePath : RightEditor.FilePath;
        if (!string.IsNullOrEmpty(current)) dialog.InitialDirectory = System.IO.Path.GetDirectoryName(current);
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        _ = LoadSideAsync(left, dialog.FileName);
    }

    private static void SetFileDropEffect(DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void HandleFileDrop(bool droppedOnLeft, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
        e.Handled = true;
        var folder = paths.FirstOrDefault(System.IO.Directory.Exists);
        if (folder is not null)
        {
            var target = droppedOnLeft ? LeftEditor : RightEditor;
            var other = droppedOnLeft ? RightEditor : LeftEditor;
            if (!string.IsNullOrEmpty(other.FilePath))
            {
                ShowNotice("A folder cannot be compared with the file already open on the other side.", null);
                return;
            }
            if (!string.IsNullOrEmpty(target.FilePath))
            {
                ShowNotice("Clear the open file before switching this comparison to folders.", null);
                return;
            }
            FolderComparisonRequested?.Invoke(this, droppedOnLeft ? (Left: folder, Right: (string?)null) : (Left: (string?)null, Right: folder));
            return;
        }

        var files = paths.Where(System.IO.File.Exists).ToArray();
        if (files.Length == 0) return;
        if (files.Length >= 2) _ = OpenAsync(files[0], files[1]);
        else _ = LoadSideAsync(droppedOnLeft, files[0]);
    }

    private async Task LoadSideAsync(bool left, string path, EncodingChoice? encoding = null)
    {
        var header = left ? LeftHeader : RightHeader;
        var settings = left ? LeftSettings : RightSettings;
        var editor = left ? LeftEditor : RightEditor;
        try
        {
            var result = await _files.LoadAsync(path, encoding);
            if (result.Failed)
            {
                header.PathText = path;
                header.SetState(result.Error ?? "The file could not be loaded.", false, false);
                ShowNotice($"{System.IO.Path.GetFileName(path)}: {result.Error}", null);
                return;
            }
            _loading = true;
            editor.FilePath = result.Path;
            editor.EncodingChoice = result.Content.Encoding;
            editor.LineEnding = result.Content.LineEnding;
            editor.IsBinaryContent = result.Content.IsBinary;
            editor.IsReadOnly = result.IsReadOnly || result.Content. IsBinary;
            if (left) _leftBytes = result.Content.Bytes; else _rightBytes = result.Content.Bytes;
            editor.SetContent(result.Content.IsBinary ? string.Empty : result.Content.Text);
            header.PathText = result.Path;
            settings.SetEncoding(result.Content.Encoding);
            _settings.RememberFile(result.Path);
            _loading = false;
            UpdateWatcher();
            UpdateHeaders();
            TitleChanged?.Invoke(this, EventArgs.Empty);
            await CompareAsync();
        }
        catch (Exception ex)
        {
            _loading = false;
            _logger.Error("load", ex);
            ShowNotice($"{System.IO.Path.GetFileName(path)}: {TextFileService.Describe(ex)}", null);
        }
    }

    private async Task ReinterpretAsync(bool left, EncodingChoice choice)
    {
        var editor = left ? LeftEditor : RightEditor;
        if (string.IsNullOrEmpty(editor.FilePath)) return;
        if (editor.IsModified &&
            MessageBox.Show(Window.GetWindow(this), "Reading the file again with another encoding discards the current edits. Continue?",
                "NaraDiff", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
        {
            (left ? LeftSettings : RightSettings).SetEncoding(editor.EncodingChoice);
            return;
        }
        await LoadSideAsync(left, editor.FilePath!, choice);
    }

    private async Task ReloadAsync(bool left)
    {
        var editor = left ? LeftEditor : RightEditor;
        if (string.IsNullOrEmpty(editor.FilePath)) return;
        await LoadSideAsync(left, editor.FilePath!, editor.EncodingChoice);
    }

    private async Task ReloadBothAsync()
    {
        if (!string.IsNullOrEmpty(LeftEditor.FilePath)) await ReloadAsync(true);
        if (!string.IsNullOrEmpty(RightEditor.FilePath)) await ReloadAsync(false);
        await CompareAsync();
    }

    private async Task<bool> SaveSideAsync(bool left)
    {
        var editor = left ? LeftEditor : RightEditor;
        var header = left ? LeftHeader : RightHeader;
        var settings = left ? LeftSettings : RightSettings;
        if (editor.IsBinaryContent)
        {
            ShowNotice("Binary files are compared read-only and cannot be saved from NaraDiff.", null);
            return false;
        }
        var path = editor.FilePath;
        if (string.IsNullOrEmpty(path))
        {
            var dialog = new SaveFileDialog { Title = left ? "Save the left file" : "Save the right file" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return false;
            path = dialog.FileName;
        }
        var lines = editor.GetLines();
        var mode = settings.SelectedLineEndingMode;
        var target = mode switch
        {
            SaveLineEndingMode.Lf => LineEndingKind.Lf,
            SaveLineEndingMode.CrLf => LineEndingKind.CrLf,
            SaveLineEndingMode.Cr => LineEndingKind.Cr,
            _ => LineEndingKind.None
        };
        var encoding = settings.SelectedEncoding;
        var conversions = new List<string>();
        var detected = LineEndings.Detect(lines);
        if (target != LineEndingKind.None && target != detected)
            conversions.Add($"line endings {LineEndings.DisplayName(detected)} to {LineEndings.DisplayName(target)}");
        if (encoding.Id != editor.EncodingChoice.Id)
            conversions.Add($"encoding {editor.EncodingChoice.DisplayName} to {encoding.DisplayName}");
        if (conversions.Count > 0 &&
            MessageBox.Show(Window.GetWindow(this), $"Saving {System.IO.Path.GetFileName(path)} converts {string.Join(" and ", conversions)}.\n\nContinue?",
                "NaraDiff", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK)
            return false;
        var result = await _files.SaveAsync(new FileSaveRequest
        {
            Path = path!,
            Lines = lines,
            Encoding = encoding,
            LineEnding = target,
            CreateBackup = false
        });
        if (!result.Succeeded)
        {
            MessageBox.Show(Window.GetWindow(this), result.Error ?? "The file could not be saved.", "NaraDiff", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        editor.FilePath = result.Path;
        editor.EncodingChoice = encoding;
        editor.LineEnding = target == LineEndingKind.None ? detected : target;
        editor.IsModified = false;
        header.PathText = result.Path;
        UpdateWatcher();
        UpdateHeaders();
        // Saving changes the file on disk, which is what Git compares with the index.
        _ = RefreshGitStageStateAsync();
        TitleChanged?.Invoke(this, EventArgs.Empty);
        ReportComparisonCompleted();
        return true;
    }

    private void UpdateWatcher() => _watcher.Watch([LeftEditor.FilePath, RightEditor.FilePath]);

    private void OnDiskChange(string path)
    {
        if (_disposed) return;
        var isLeft = string.Equals(path, LeftEditor.FilePath, StringComparison.OrdinalIgnoreCase);
        var isRight = string.Equals(path, RightEditor.FilePath, StringComparison.OrdinalIgnoreCase);
        if (!isLeft && !isRight) return;
        var editor = isLeft ? LeftEditor : RightEditor;
        var name = System.IO.Path.GetFileName(path);
        if (editor.IsModified)
        {
            _pendingReloadPath = path;
            ShowNotice($"{name} changed on disk, and this side has unsaved edits.", "Reload anyway");
            return;
        }
        _ = LoadSideAsync(isLeft, path, editor.EncodingChoice);
        ShowNotice($"{name} changed on disk and was reloaded.", null);
    }

    // ---------- comparison ----------

    private void ScheduleCompare(bool immediate = false)
    {
        if (_loading) return;
        _debounce.Stop();
        if (immediate || _settings.DiffDebounceMilliseconds <= 0)
        {
            _ = CompareAsync();
            return;
        }
        _debounce.Start();
    }

    private async Task CompareAsync()
    {
        if (_disposed) return;
        _comparison?.Cancel();
        _comparison = null;
        if (IsBinaryMode)
        {
            BusyOverlay.Visibility = Visibility.Collapsed;
            ShowBinaryComparison();
            ReportComparisonCompleted();
            return;
        }
        var left = LeftEditor.GetLines();
        var right = RightEditor.GetLines();
        var heavy = left.Count + right.Count > 120_000;
        using var source = new CancellationTokenSource();
        _comparison = source;
        BusyOverlay.Visibility = heavy ? Visibility.Visible : Visibility.Collapsed;
        try
        {
            var comparison = DiffEngine.CompareAsync(left, right, _options, source.Token);
            if (!heavy && !comparison.IsCompleted)
            {
                await Task.WhenAny(comparison, Task.Delay(300, source.Token));
                if (!comparison.IsCompleted && !source.IsCancellationRequested)
                    BusyOverlay.Visibility = Visibility.Visible;
            }
            var result = await comparison;
            if (source.IsCancellationRequested) return;
            _diff = result;
            _navigatedBoundary = null;
            // Lines map differently now; start the next alignment from where the panes are.
            ForgetAlignment();
            UpdateVisuals();
            ReportComparisonCompleted();
            // Loads, reloads after an outside change and edits all end here; the file may have become stageable or not.
            _ = RefreshGitStageStateAsync();
            if (_goToFirstChange)
            {
                _goToFirstChange = false;
                GoToFirstChangeWhenReady();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.Error("compare", ex);
            ShowNotice($"The comparison failed: {ex.Message}", null);
        }
        finally
        {
            if (ReferenceEquals(_comparison, source))
            {
                BusyOverlay.Visibility = Visibility.Collapsed;
                _comparison = null;
            }
        }
    }

    private void ReportComparisonCompleted()
    {
        if (_openingFiles == 0 && !_disposed && ComparisonCompleted is { } completed &&
            LeftEditor.FilePath is { Length: > 0 } left && RightEditor.FilePath is { Length: > 0 } right)
            completed(this, new RecentComparison(RecentComparisonKind.File, left, right));
    }

    private void UpdateVisuals()
    {
        if (IsBinaryMode) return;
        var palette = ThemeService.Palette;
        LeftEditor.Decorations = DiffDecorationSet.FromDiff(_diff, true, palette);
        RightEditor.Decorations = DiffDecorationSet.FromDiff(_diff, false, palette);
        var links = new List<ConnectorLink>(_diff.Blocks.Count);
        var marks = new List<OverviewMark>(_diff.Blocks.Count);
        foreach (var block in _diff.Blocks)
        {
            links.Add(new ConnectorLink
            {
                LeftStart = block.LeftStart,
                LeftCount = block.LeftCount,
                RightStart = block.RightStart,
                RightCount = block.RightCount,
                Fill = palette.RibbonFor(block.Kind, block.IsMoved),
                Stroke = palette.StrokeFor(block.Kind, block.IsMoved),
                AllowToRight = !RightEditor.IsReadOnly,
                AllowToLeft = !LeftEditor.IsReadOnly,
                Tooltip = DescribeBlock(block),
                Tag = block
            });
            marks.Add(new OverviewMark
            {
                Start = Math.Min(block.RightStart, Math.Max(0, RightEditor.DocumentLineCount - 1)),
                Count = Math.Max(1, block.RightCount),
                Brush = palette.StrokeFor(block.Kind, block.IsMoved)
            });
        }
        Connector.SetLinks(links);
        Ruler.SetMarks(marks);
        UpdateCaretState();
        UpdateHeaders();
    }

    private static string DescribeBlock(DiffBlock block)
    {
        var kind = block.IsMoved ? "Moved" : block.Kind switch
        {
            DiffBlockKind.Insert => "Added on the right",
            DiffBlockKind.Delete => "Removed on the right",
            _ => "Changed"
        };
        return $"{kind}: left lines {block.LeftStart + 1}-{Math.Max(block.LeftStart + 1, block.LeftEnd)}, right lines {block.RightStart + 1}-{Math.Max(block.RightStart + 1, block.RightEnd)}";
    }

    /// <summary>Shows two hex dumps when at least one side is not text.</summary>
    private void ShowBinaryComparison()
    {
        var left = _leftBytes ?? [];
        var right = _rightBytes ?? [];
        var summary = Core.Text.BinaryComparer.Compare(left, right);
        var leftRows = Core.Text.BinaryComparer.BuildRows(left, right);
        var rightRows = Core.Text.BinaryComparer.BuildRows(right, left);
        _loading = true;
        LeftEditor.IsReadOnly = true;
        RightEditor.IsReadOnly = true;
        LeftEditor.SetContent(BuildHexText(leftRows));
        RightEditor.SetContent(BuildHexText(rightRows));
        LeftEditor.Decorations = BuildHexDecorations(leftRows);
        RightEditor.Decorations = BuildHexDecorations(rightRows);
        _loading = false;
        Connector.SetLinks([]);
        UpdateCaretState();
        Ruler.SetMarks([.. rightRows.Select((row, index) => (row, index)).Where(entry => entry.row.HasDifference)
            .Select(entry => new OverviewMark { Start = entry.index, Count = 1, Brush = ThemeService.Palette.ModifyStroke })]);
        StatusText = summary.Identical
            ? $"Binary files are identical ({summary.LeftLength:N0} bytes)"
            : $"Binary files differ: {summary.DifferentByteCount:N0} bytes, first difference at offset 0x{summary.FirstDifferenceOffset:X}";
        FooterText.Text = StatusText;
        FooterRightText.Text = $"SHA-256 {summary.LeftHash} / {summary.RightHash}";
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private static string BuildHexText(IReadOnlyList<Core.Text.HexRow> rows)
    {
        var builder = new StringBuilder();
        foreach (var row in rows) builder.Append(row.OffsetText).Append("  ").Append(row.HexText.PadRight(49)).Append(" |").Append(row.AsciiText).Append("|\n");
        return builder.ToString();
    }

    private static DiffDecorationSet BuildHexDecorations(IReadOnlyList<Core.Text.HexRow> rows)
    {
        var set = new DiffDecorationSet();
        var palette = ThemeService.Palette;
        for (var i = 0; i < rows.Count; i++)
        {
            if (!rows[i].HasDifference) continue;
            set.Set(i, new LineDecoration { Fill = palette.ModifyFill, EdgeStroke = palette.ModifyStroke, IsBlockStart = true, IsBlockEnd = true });
        }
        return set;
    }

    // ---------- navigation and hunk commands ----------

    private void UpdateCaretState()
    {
        var editor = ActiveEditor;
        var line = editor.CaretLineIndex;
        if (_navigatedBoundary is { } boundary &&
            (boundary.Editor != editor || boundary.CaretOffset != editor.CaretOffset))
            _navigatedBoundary = null;

        DiffBlock? block = null;
        if (!IsBinaryMode)
            block = _navigatedBoundary?.Block ??
                (editor == LeftEditor ? _diff.BlockAtLeftLine(line) : _diff.BlockAtRightLine(line));

        LeftEditor.ActiveBlockRange = block is null ? null : (block.LeftStart, block.LeftCount);
        RightEditor.ActiveBlockRange = block is null ? null : (block.RightStart, block.RightCount);
        Connector.ActiveBlockIndex = block?.Index;
        UpdateFooter();
    }

    private DiffBlock? CurrentBlock()
    {
        if (_navigatedBoundary is { } boundary) return boundary.Block;
        if (_diff.Blocks.Count == 0) return null;
        var active = ActiveEditor;
        var line = active == LeftEditor ? active.CaretLineIndex : (int)Math.Round(_diff.MapRightToLeft(active.CaretLineIndex));
        return _diff.BlockAtLeftLine(line) ?? _diff.BlockAtOrAfterLeftLine(line) ?? _diff.Blocks[^1];
    }

    private void Navigate(bool forward)
    {
        var blocks = _diff.Blocks;
        if (blocks.Count == 0) return;
        if (_navigatedBoundary is { } boundary)
        {
            var step = forward ? 1 : -1;
            GoToBlock(blocks[(boundary.Block.Index + step + blocks.Count) % blocks.Count]);
            return;
        }

        var active = ActiveEditor;
        var line = active == LeftEditor ? active.CaretLineIndex : (int)Math.Round(_diff.MapRightToLeft(active.CaretLineIndex));
        var block = forward
            ? _diff.NextBlockAfterLeftLine(line) ?? blocks[0]
            : _diff.PreviousBlockBeforeLeftLine(line) ?? blocks[^1];
        GoToBlock(block);
    }

    private void GoToFirstChangeWhenReady()
    {
        if (IsBinaryMode || _diff.Blocks.Count == 0) return;
        var opened = _diff;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            // Anything that happened in the meantime - an edit, a reload - owns the view now.
            if (_disposed || !ReferenceEquals(_diff, opened) || _diff.Blocks.Count == 0) return;
            GoToBlock(_diff.Blocks[0]);
        }));
    }

    private void GoToBlock(DiffBlock block)
    {
        var leader = ActiveEditor;
        var leaderIsRight = ReferenceEquals(leader, RightEditor);
        BeginProgrammaticScroll();
        LeftEditor.MoveCaretToLine(block.LeftStart);
        RightEditor.MoveCaretToLine(block.RightStart);
        // A one-sided block has no caret line in the active pane. Keep the navigation target
        // selected until the user moves the caret away from the boundary.
        _navigatedBoundary = (leaderIsRight ? block.RightCount : block.LeftCount) == 0
            ? (block, leader, leader.CaretOffset)
            : null;
        var navigation = new PaneNavigation(leader,
            leaderIsRight ? block.RightStart : block.LeftStart,
            leaderIsRight ? block.LeftStart : block.RightStart,
            leader.TextArea.TextView.ScrollOffset.X);
        Navigate(navigation);
        UpdateCaretState();
    }

    private void Connector_Action(object? sender, ConnectorActionEventArgs e)
    {
        if (e.Link.Tag is DiffBlock block) ApplyBlocks([block], e.Direction);
    }

    /// <summary>
    /// The blocks a copy command works on: every change that the selection touches, or the change at
    /// the caret when nothing is selected.
    /// </summary>
    private List<DiffBlock> BlocksForCommand()
    {
        var editor = ActiveEditor;
        var document = editor.Document;
        if (document is not null && editor.SelectionLength > 0)
        {
            var isLeft = ReferenceEquals(editor, LeftEditor);
            var first = document.GetLineByOffset(Math.Clamp(editor.SelectionStart, 0, document.TextLength)).LineNumber - 1;
            var last = document.GetLineByOffset(Math.Clamp(editor.SelectionStart + editor.SelectionLength, 0, document.TextLength)).LineNumber - 1;
            var hits = _diff.Blocks
                .Where(block => Overlaps(isLeft ? block.LeftStart : block.RightStart, isLeft ? block.LeftCount : block.RightCount, first, last))
                .ToList();
            if (hits.Count > 0) return hits;
        }
        var single = CurrentBlock();
        return single is null ? [] : [single];
    }

    private static bool Overlaps(int start, int count, int first, int last) =>
        count == 0 ? start >= first && start <= last + 1 : start <= last && start + count - 1 >= first;

    private void ApplyBlocks(List<DiffBlock> blocks, ConnectorDirection direction)
    {
        if (blocks.Count == 0 || IsBinaryMode) return;
        var target = direction == ConnectorDirection.ToRight ? RightEditor : LeftEditor;
        if (target.IsReadOnly)
        {
            ShowNotice($"The {(direction == ConnectorDirection.ToRight ? "right" : "left")} file is read-only.", null);
            return;
        }
        var document = target.Document;
        if (document is null) return;
        using (document.RunUpdate())
        {
            foreach (var block in blocks.OrderByDescending(block => direction == ConnectorDirection.ToRight ? block.RightStart : block.LeftStart))
            {
                if (direction == ConnectorDirection.ToRight)
                    DocumentEditing.ReplaceLines(document, block.RightStart, block.RightCount,
                        DocumentEditing.ReadLines(_diff.LeftLines, block.LeftStart, block.LeftCount), EffectiveLineEnding(RightEditor));
                else
                    DocumentEditing.ReplaceLines(document, block.LeftStart, block.LeftCount,
                        DocumentEditing.ReadLines(_diff.RightLines, block.RightStart, block.RightCount), EffectiveLineEnding(LeftEditor));
            }
        }
        if (blocks.Count > 1) ShowNotice($"{blocks.Count} changes were copied to the {(direction == ConnectorDirection.ToRight ? "right" : "left")} file.", null);
        ScheduleCompare(immediate: true);
    }

    private void ApplyAll(ConnectorDirection direction)
    {
        if (IsBinaryMode || _diff.Blocks.Count == 0) return;
        var target = direction == ConnectorDirection.ToRight ? RightEditor : LeftEditor;
        if (target.IsReadOnly)
        {
            ShowNotice($"The {(direction == ConnectorDirection.ToRight ? "right" : "left")} file is read-only.", null);
            return;
        }
        var document = target.Document;
        if (document is null) return;
        var answer = MessageBox.Show(Window.GetWindow(this),
            $"Copy all {_diff.Blocks.Count} changes to the {(direction == ConnectorDirection.ToRight ? "right" : "left")} file?",
            "NaraDiff", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK) return;
        using (document.RunUpdate())
        {
            foreach (var block in _diff.Blocks.OrderByDescending(item => direction == ConnectorDirection.ToRight ? item.RightStart : item.LeftStart))
            {
                if (direction == ConnectorDirection.ToRight)
                    DocumentEditing.ReplaceLines(document, block.RightStart, block.RightCount,
                        DocumentEditing.ReadLines(_diff.LeftLines, block.LeftStart, block.LeftCount), EffectiveLineEnding(RightEditor));
                else
                    DocumentEditing.ReplaceLines(document, block.LeftStart, block.LeftCount,
                        DocumentEditing.ReadLines(_diff.RightLines, block.RightStart, block.RightCount), EffectiveLineEnding(LeftEditor));
            }
        }
        ScheduleCompare(immediate: true);
    }

    private LineEndingKind EffectiveLineEnding(DiffTextEditor editor) =>
        editor.LineEnding is LineEndingKind.None or LineEndingKind.Mixed ? LineEndingKind.Lf : editor.LineEnding;

    // ---------- scrolling and status ----------

    private void Editor_ViewChanged(object? sender, EventArgs e)
    {
        if (sender is DiffTextEditor source)
        {
            var offset = source.TextArea.TextView.ScrollOffset;
            var previous = _lastOffsets.TryGetValue(source, out var seen) ? seen : offset;
            _lastOffsets[source] = offset;
            var scrolled = Math.Abs(offset.Y - previous.Y) >= 1 || Math.Abs(offset.X - previous.X) >= 1;
            if (scrolled && _programmaticScrolls == 0) _pendingNavigation = null;
            if (scrolled && CanSynchronizeFrom(source)) Synchronize(source, previous.Y, offset.Y, offset.X);
        }
        Connector.Refresh();
        Ruler.Refresh();
    }

    /// <summary>
    /// Only the pane the user is working in drives the synchronisation, and the scroll it causes on
    /// the other pane is ignored when it comes back. Without both rules the two panes push each other:
    /// a scroll request reaches the text view one layout pass later, and mapping a position back
    /// through a one sided change does not return the position it came from, so the panes drift.
    /// </summary>
    private bool CanSynchronizeFrom(DiffTextEditor source) =>
        _settings.SynchronizeScrolling
        && !IsBinaryMode
        && _programmaticScrolls == 0
        && (_scrollLeader is null || ReferenceEquals(_scrollLeader, source));

    private void Synchronize(DiffTextEditor source, double previousOffset, double offset, double? offsetX)
    {
        var other = OtherPane(source);
        if (source.LineHeight <= 0 || other.LineHeight <= 0) return;
        var target = FollowerFor(other).Step(source, other, previousOffset, offset, sourceOffset => CanonicalOffset(source, other, sourceOffset));
        ScrollPane(other, target, offsetX);
    }

    private double CanonicalOffset(DiffTextEditor source, DiffTextEditor other, double sourceOffset)
    {
        var fraction = source.GetSyncFraction(sourceOffset);
        var sourceLine = source.GetLineAtViewportFraction(sourceOffset, fraction);
        var targetLine = ReferenceEquals(source, LeftEditor) ? _diff.MapLeftToRight(sourceLine, fraction) : _diff.MapRightToLeft(sourceLine, fraction);
        return other.GetOffsetPlacingLineAt(targetLine, fraction * source.ScrollViewportHeight);
    }

    private DiffTextEditor OtherPane(DiffTextEditor pane) => ReferenceEquals(pane, LeftEditor) ? RightEditor : LeftEditor;

    private PaneFollower FollowerFor(DiffTextEditor pane) => ReferenceEquals(pane, LeftEditor) ? _leftFollower : _rightFollower;

    private void ForgetAlignment()
    {
        _pendingNavigation = null;
        _leftFollower.Reset();
        _rightFollower.Reset();
    }

    private void TakeLead(DiffTextEditor pane)
    {
        _scrollLeader = pane;
        _pendingNavigation = null;
        OtherPane(pane).StopInertia();
    }

    private void ScrollPane(DiffTextEditor pane, double offsetY, double? offsetX)
    {
        var current = pane.TextArea.TextView.ScrollOffset;
        var moveVertically = Math.Abs(current.Y - offsetY) >= 1;
        var moveHorizontally = offsetX is { } x && Math.Abs(current.X - x) >= 1;
        if (!moveVertically && !moveHorizontally) return;
        BeginProgrammaticScroll();
        if (moveVertically) pane.ScrollToVerticalOffset(offsetY);
        if (moveHorizontally) pane.ScrollToHorizontalOffset(offsetX!.Value);
    }

    private sealed record PaneNavigation(DiffTextEditor Leader, double LeaderLine, double OtherLine, double? OffsetX);

    private void Navigate(PaneNavigation navigation)
    {
        var (leader, leaderLine, otherLine, offsetX) = navigation;
        var other = OtherPane(leader);
        LeftEditor.StopInertia();
        RightEditor.StopInertia();
        ForgetAlignment();
        _scrollLeader = leader;
        _pendingNavigation = _settings.WordWrap ? navigation : null;
        var leaderOffset = leader.GetCenteredOffset(leaderLine);
        var otherOffset = CanonicalOffset(leader, other, leaderOffset);
        var shownAt = other.GetDocumentYOfLine(otherLine) - otherOffset;
        if (shownAt < 0 || shownAt > other.ScrollViewportHeight - other.LineHeight)
            otherOffset = other.GetOffsetPlacingLineAt(otherLine, leader.GetDocumentYOfLine(leaderLine) - leaderOffset);
        ScrollPane(leader, leaderOffset, null);
        ScrollPane(other, otherOffset, offsetX);
        Connector.Refresh();
        Ruler.Refresh();
    }

    private void ScheduleRealign(bool force = false)
    {
        _realignForced |= force;
        if ((!_settings.WordWrap && !_realignForced) || _realignPending) return;
        _realignPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Realign));
    }

    private void Realign()
    {
        _realignPending = false;
        if (_disposed || IsBinaryMode)
        {
            _realignForced = false;
            return;
        }
        // Scrolls requested from code are still on their way; come back once they have landed rather
        // than dropping the correction.
        if (_programmaticScrolls != 0)
        {
            ScheduleRealign();
            return;
        }
        _realignForced = false;
        if (_pendingNavigation is { } navigation)
        {
            Navigate(navigation);
            return;
        }
        if (_scrollLeader is not { } leader || !CanSynchronizeFrom(leader)) return;
        var other = OtherPane(leader);
        var follower = FollowerFor(other);
        if (!follower.IsTracking(leader, other)) return;
        var offset = leader.TextArea.TextView.ScrollOffset.Y;
        ScrollPane(other, follower.Step(leader, other, offset, offset, sourceOffset => CanonicalOffset(leader, other, sourceOffset)), null);
    }

    /// <summary>
    /// Marks the scrolls started from code so the events they raise, which arrive after the next
    /// layout pass, do not start another synchronisation.
    /// </summary>
    private void BeginProgrammaticScroll()
    {
        _programmaticScrolls++;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => _programmaticScrolls = Math.Max(0, _programmaticScrolls - 1)));
    }

    private void ScrollBothToRightLine(int rightLine) =>
        Navigate(new PaneNavigation(RightEditor, rightLine + 0.5, _diff.MapRightToLeft(rightLine + 0.5, 0.5), null));

    private void Editor_TextChanged(object? sender, EventArgs e)
    {
        // A remembered jump or alignment refers to the lines as they were.
        _navigatedBoundary = null;
        ForgetAlignment();
        if (_loading) return;
        UpdateHeaders();
        ScheduleCompare();
    }

    private void UpdateHeaders()
    {
        LeftHeader.PathText = HeaderPath(LeftEditor, _leftLabel);
        RightHeader.PathText = HeaderPath(RightEditor, _rightLabel);
        LeftSettings.SetState(Describe(LeftEditor), LeftEditor.IsReadOnly, LeftEditor.IsModified);
        RightSettings.SetState(Describe(RightEditor), RightEditor.IsReadOnly, RightEditor.IsModified);
        LeftHeader.CanSave = !LeftEditor.IsReadOnly;
        RightHeader.CanSave = !RightEditor.IsReadOnly;
        // Stage goes on the side holding the working-tree file; the other side is a snapshot of a revision
        // in a temporary folder. Checked on every update because the sides can be swapped or reloaded.
        LeftHeader.ShowStage = GitRelativePath(LeftEditor) is not null;
        RightHeader.ShowStage = GitRelativePath(RightEditor) is not null;
        UpdateStageButton(LeftHeader, LeftEditor, _leftGitStatus);
        UpdateStageButton(RightHeader, RightEditor, _rightGitStatus);
    }

    /// <summary>
    /// Stage is available when the file on disk differs from the index, or when the editor has unsaved
    /// edits (Stage offers to save them first). Otherwise it is greyed out with the reason as tooltip.
    /// </summary>
    private static void UpdateStageButton(FilePaneHeader header, DiffTextEditor editor, GitStatusEntry? status)
    {
        if (!header.ShowStage) return;
        if (editor.IsModified)
            header.SetStageState(true, "Save this file and stage it in its Git repository (git add)");
        else if (status?.HasUnstagedChanges == true)
            header.SetStageState(true, "Stage this file in its Git repository (git add)");
        else if (status?.IsStaged == true)
            header.SetStageState(false, "Nothing to stage: every change of this file is already staged");
        else
            header.SetStageState(false, "Nothing to stage: this file has no changes");
    }

    /// <summary>Re-reads the Git status of both sides' files and updates the Stage buttons.</summary>
    public async Task RefreshGitStageStateAsync()
    {
        if (_gitRoot is null || _disposed) return;
        var version = ++_gitStatusVersion;
        var leftPath = GitRelativePath(LeftEditor);
        var rightPath = GitRelativePath(RightEditor);
        try
        {
            _gitRepository ??= await GitRepository.OpenAsync(_gitRoot);
            if (_gitRepository is null) return;
            var left = leftPath is null ? null : await _gitRepository.PathStatusAsync(leftPath);
            var right = rightPath is null ? null : await _gitRepository.PathStatusAsync(rightPath);
            // A later refresh started while this one ran; its answer is the current one.
            if (version != _gitStatusVersion) return;
            _leftGitStatus = left;
            _rightGitStatus = right;
            UpdateHeaders();
        }
        catch (Exception ex)
        {
            _logger.Error("git-status", ex);
        }
    }

    /// <summary>
    /// The repository-relative path of the editor's file when this comparison was opened from a Git
    /// repository and the file lies inside it; null otherwise.
    /// </summary>
    private string? GitRelativePath(DiffTextEditor editor)
    {
        if (_gitRoot is null || string.IsNullOrEmpty(editor.FilePath)) return null;
        var relative = System.IO.Path.GetRelativePath(_gitRoot, System.IO.Path.GetFullPath(editor.FilePath));
        if (relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || System.IO.Path.IsPathRooted(relative)) return null;
        // Nothing in .git itself is a working-tree file.
        if (relative.Equals(".git", StringComparison.OrdinalIgnoreCase) || relative.StartsWith(".git" + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
        return relative.Replace(System.IO.Path.DirectorySeparatorChar, '/');
    }

    /// <summary>Marks this comparison as coming from the Git repository at <paramref name="root"/>, which enables Stage.</summary>
    public void EnableGitStaging(string root)
    {
        _gitRoot = System.IO.Path.GetFullPath(root);
        _gitRepository = null;
        UpdateHeaders();
        _ = RefreshGitStageStateAsync();
    }

    /// <summary>Raised with the repository root after a file of it was staged, so other views can refresh.</summary>
    public event EventHandler<string>? GitIndexChanged;

    private async Task StageSideAsync(bool left)
    {
        var editor = left ? LeftEditor : RightEditor;
        var header = left ? LeftHeader : RightHeader;
        var relative = GitRelativePath(editor);
        if (_gitRoot is null || relative is null) return;
        var name = System.IO.Path.GetFileName(editor.FilePath);
        if (editor.IsModified)
        {
            // Git stages what is on disk, so unsaved edits would silently be left out.
            var answer = MessageBox.Show(Window.GetWindow(this), $"{name} has unsaved changes. Git stages the file as it is on disk.\n\nSave it first?",
                "Stage", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel) return;
            if (answer == MessageBoxResult.Yes && !await SaveSideAsync(left)) return;
        }
        header.CanStage = false;
        try
        {
            var repository = _gitRepository ??= await GitRepository.OpenAsync(_gitRoot) ?? throw new GitException($"{_gitRoot} is no longer a Git repository.");
            await repository.StagePathsAsync([relative]);
            await RefreshGitStageStateAsync();
            FooterText.Text = $"Staged {relative}.";
            StatusText = FooterText.Text;
            StatusChanged?.Invoke(this, EventArgs.Empty);
            GitIndexChanged?.Invoke(this, repository.Root);
        }
        catch (Exception ex)
        {
            _logger.Error("git-stage", ex);
            MessageBox.Show(Window.GetWindow(this), $"{name} could not be staged.\n\n{ex.Message}", "NaraDiff", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            // Back to what the file's status allows, not simply enabled.
            UpdateHeaders();
        }
    }

    private static string HeaderPath(DiffTextEditor editor, string? label)
    {
        var path = editor.FilePath ?? string.Empty;
        return label is not null && path.StartsWith(System.IO.Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)
            ? $"{System.IO.Path.GetFileName(path)} — {label}"
            : path;
    }

    private static string Describe(DiffTextEditor editor)
    {
        if (string.IsNullOrEmpty(editor.FilePath)) return "no file";
        var lines = Math.Max(0, editor.DocumentLineCount);
        var eol = LineEndings.DisplayName(editor.LineEnding);
        return editor.IsBinaryContent ? "binary, shown as hex" : $"{lines:N0} lines, {eol}";
    }

    private void UpdateFooter()
    {
        if (IsBinaryMode) return;
        var statistics = _diff.Statistics;
        StatusText = _diff.AreIdentical
            ? "The files are identical with the current options"
            : $"{statistics.BlockCount} changes: {statistics.Inserted} added, {statistics.Deleted} removed, {statistics.Modified} modified, {statistics.Moved} moved " +
              $"({statistics.ChangedLeftLines} left and {statistics.ChangedRightLines} right lines affected)";
        var caret = ActiveEditor;
        var side = caret == LeftEditor ? "left" : "right";
        var block = CurrentBlock();
        var position = block is null || _diff.Blocks.Count == 0
            ? "no changes"
            : $"change {block.Index + 1} of {_diff.Blocks.Count}";
        FooterText.Text = $"{position}  ·  {side} line {caret.CaretLineIndex + 1} of {Math.Max(1, caret.DocumentLineCount)}";
        FooterRightText.Text = $"{LeftEditor.EncodingChoice.DisplayName} {LineEndings.DisplayName(LeftEditor.LineEnding)}  ⇄  {RightEditor.EncodingChoice.DisplayName} {LineEndings.DisplayName(RightEditor.LineEnding)}  ·  {_options.Describe()}";
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ShowNotice(string text, string? actionLabel)
    {
        NoticeText.Text = text;
        NoticeActionButton.Visibility = actionLabel is null ? Visibility.Collapsed : Visibility.Visible;
        if (actionLabel is not null) NoticeActionButton.Content = actionLabel;
        NoticeBar.Visibility = Visibility.Visible;
    }

    private void NoticeAction_Click(object sender, RoutedEventArgs e)
    {
        NoticeBar.Visibility = Visibility.Collapsed;
        if (_pendingReloadPath is null) return;
        var isLeft = string.Equals(_pendingReloadPath, LeftEditor.FilePath, StringComparison.OrdinalIgnoreCase);
        var path = _pendingReloadPath;
        _pendingReloadPath = null;
        _ = LoadSideAsync(isLeft, path, (isLeft ? LeftEditor : RightEditor).EncodingChoice);
    }

    private void NoticeDismiss_Click(object sender, RoutedEventArgs e)
    {
        NoticeBar.Visibility = Visibility.Collapsed;
        _pendingReloadPath = null;
    }

    private void Swap_Click(object sender, RoutedEventArgs e)
    {
        if (HasUnsavedChanges &&
            MessageBox.Show(Window.GetWindow(this), "Swapping the sides reloads both files and discards unsaved edits. Continue?",
                "NaraDiff", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        var left = LeftEditor.FilePath;
        var right = RightEditor.FilePath;
        SetPaneLabels(_rightLabel, _leftLabel);
        _ = OpenAsync(right, left);
    }

    // ---------- search ----------

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RunSearch();

    private void SearchOption_Changed(object sender, RoutedEventArgs e) => RunSearch();

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SearchClose_Click(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            MoveToMatch(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
            e.Handled = true;
        }
    }

    private void SearchNext_Click(object sender, RoutedEventArgs e) => MoveToMatch(1);

    private void SearchPrevious_Click(object sender, RoutedEventArgs e) => MoveToMatch(-1);

    private void SearchClose_Click(object sender, RoutedEventArgs e)
    {
        SearchBar.Visibility = Visibility.Collapsed;
        _leftMatches.Clear();
        _rightMatches.Clear();
        LeftEditor.SearchMatches = DiffDecorationSet.Empty;
        RightEditor.SearchMatches = DiffDecorationSet.Empty;
        ActiveEditor.Focus();
    }

    private void RunSearch()
    {
        _leftMatches.Clear();
        _rightMatches.Clear();
        _matchIndex = -1;
        var pattern = SearchBox.Text;
        if (string.IsNullOrEmpty(pattern))
        {
            SearchCountText.Text = string.Empty;
            LeftEditor.SearchMatches = DiffDecorationSet.Empty;
            RightEditor.SearchMatches = DiffDecorationSet.Empty;
            return;
        }
        Regex regex;
        try
        {
            var body = SearchRegexToggle.IsChecked == true ? pattern : Regex.Escape(pattern);
            var options = RegexOptions.CultureInvariant | (SearchCaseToggle.IsChecked == true ? RegexOptions.None : RegexOptions.IgnoreCase);
            regex = new Regex(body, options);
        }
        catch (ArgumentException ex)
        {
            SearchCountText.Text = ex.Message;
            return;
        }
        Collect(LeftEditor, regex, _leftMatches);
        Collect(RightEditor, regex, _rightMatches);
        var brush = ThemeService.Brush("EditorSearchMatch");
        LeftEditor.SearchMatches = DiffDecorationSet.FromMatches(_leftMatches, brush);
        RightEditor.SearchMatches = DiffDecorationSet.FromMatches(_rightMatches, brush);
        SearchCountText.Text = $"{_leftMatches.Count} left / {_rightMatches.Count} right";
    }

    private static void Collect(DiffTextEditor editor, Regex regex, List<(int Line, TextSpan Span)> target)
    {
        var document = editor.Document;
        if (document is null) return;
        for (var number = 1; number <= document.LineCount; number++)
        {
            var line = document.GetLineByNumber(number);
            var text = document.GetText(line.Offset, line.Length);
            foreach (var match in regex.Matches(text).Cast<Match>())
            {
                if (match.Length == 0) continue;
                target.Add((number - 1, new TextSpan(match.Index, match.Length)));
                if (target.Count > 20000) return;
            }
        }
    }

    private void MoveToMatch(int direction)
    {
        var editor = ActiveEditor;
        var matches = editor == LeftEditor ? _leftMatches : _rightMatches;
        if (matches.Count == 0) return;
        _matchIndex = _matchIndex < 0
            ? matches.FindIndex(match => match.Line >= editor.CaretLineIndex)
            : _matchIndex + direction;
        if (_matchIndex < 0) _matchIndex = matches.Count - 1;
        if (_matchIndex >= matches.Count) _matchIndex = 0;
        var (line, span) = matches[_matchIndex];
        TakeLead(editor);
        editor.ScrollToLineIndex(line);
        editor.MoveCaretToLine(line);
        var documentLine = editor.Document?.GetLineByNumber(Math.Min(line + 1, Math.Max(1, editor.DocumentLineCount)));
        if (documentLine is not null) editor.Select(documentLine.Offset + span.Start, span.Length);
        SearchCountText.Text = $"{_matchIndex + 1} of {matches.Count} in the {(editor == LeftEditor ? "left" : "right")} file";
    }
}
