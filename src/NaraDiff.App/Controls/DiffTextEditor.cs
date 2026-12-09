using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using NaraDiff.App.Services;
using NaraDiff.Core.Settings;
using NaraDiff.Core.Text;

namespace NaraDiff.App.Controls;

/// <summary>
/// The editor used in every pane: an AvalonEdit text editor with the diff renderer attached, plus
/// the helpers the connector ribbon, the overview ruler and the merge commands need.
/// </summary>
public sealed class DiffTextEditor : TextEditor
{
    private readonly DiffBackgroundRenderer _renderer = new();

    private readonly DiffLineNumberMargin _lineNumberMargin;
    private StylusDevice? _panningStylus;
    private Point _stylusPanStart;
    private Vector _stylusScrollStart;
    private Point _lastStylusPanPoint;
    private TimeSpan _lastStylusPanTime;
    private Vector _stylusVelocity;
    private bool _isStylusPanning;
    private readonly InertialPan _stylusInertia;
    private string? _filePath;
    private bool _isBinaryContent;
    private string? _languagePath;
    private bool _syntaxColouringEnabled = true;
    private ICSharpCode.AvalonEdit.Highlighting.IHighlightingDefinition? _syntaxDefinition;
    private SyntaxPalette? _syntaxPalette;
    private ThemedHighlightingColorizer? _colorizer;

    public DiffTextEditor()
    {
        _stylusInertia = new InertialPan(delta =>
        {
            var offset = TextArea.TextView.ScrollOffset;
            ScrollToVerticalOffset(Math.Max(0, offset.Y + delta.Y));
            ScrollToHorizontalOffset(Math.Max(0, offset.X + delta.X));
        });
        ShowLineNumbers = true;
        Options.HighlightCurrentLine = false;
        Options.EnableHyperlinks = false;
        Options.EnableEmailHyperlinks = false;
        Options.AllowScrollBelowDocument = true;
        Options.ConvertTabsToSpaces = false;
        Options.EnableRectangularSelection = true;
        Options.CutCopyWholeLine = false;
        HorizontalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto;
        VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(2, 2, 0, 2);
        var separator = TextArea.LeftMargins.OfType<System.Windows.Shapes.Line>().ToList();
        foreach (var line in separator) TextArea.LeftMargins.Remove(line);
        _lineNumberMargin = new DiffLineNumberMargin(_renderer) { Margin = new Thickness(0, 0, 4, 0) };
        var existingLineNumberMargin = TextArea.LeftMargins.OfType<LineNumberMargin>().FirstOrDefault();
        if (existingLineNumberMargin is null) TextArea.LeftMargins.Insert(0, _lineNumberMargin);
        else TextArea.LeftMargins[TextArea.LeftMargins.IndexOf(existingLineNumberMargin)] = _lineNumberMargin;
        TextArea.TextView.BackgroundRenderers.Add(_renderer);
        TextArea.Caret.PositionChanged += (_, _) =>
        {
            _renderer.CurrentLine = TextArea.Caret.Line - 1;
            Redraw();
            CaretLineChanged?.Invoke(this, EventArgs.Empty);
        };
        TextArea.TextView.ScrollOffsetChanged += (_, _) => ViewChanged?.Invoke(this, EventArgs.Empty);
        SizeChanged += (_, _) => ViewChanged?.Invoke(this, EventArgs.Empty);
        TextChanged += (_, _) => UpdateSyntaxColouring();
        PreviewStylusDown += OnStylusPanDown;
        PreviewStylusMove += OnStylusPanMove;
        PreviewStylusUp += OnStylusPanUp;
        LostStylusCapture += (_, _) => EndStylusPan();
        ContextMenu = BuildContextMenu();
    }

    /// <summary>
    /// The menu a right click opens. Each item is bound to the standard editing command, so it does
    /// what the keyboard shortcut does, and it is greyed out exactly when that shortcut would do nothing.
    /// </summary>
    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(EditItem("_Undo", ApplicationCommands.Undo, "Ctrl+Z"));
        menu.Items.Add(EditItem("_Redo", ApplicationCommands.Redo, "Ctrl+Y"));
        menu.Items.Add(new Separator());
        menu.Items.Add(EditItem("Cu_t", ApplicationCommands.Cut, "Ctrl+X"));
        menu.Items.Add(EditItem("_Copy", ApplicationCommands.Copy, "Ctrl+C"));
        menu.Items.Add(EditItem("_Paste", ApplicationCommands.Paste, "Ctrl+V"));
        menu.Items.Add(EditItem("_Delete", EditingCommands.Delete, "Del"));
        menu.Items.Add(new Separator());
        menu.Items.Add(EditItem("Select _All", ApplicationCommands.SelectAll, "Ctrl+A"));
        return menu;
    }

    private MenuItem EditItem(string header, ICommand command, string gesture) => new()
    {
        Header = header,
        Command = command,
        CommandTarget = TextArea,
        InputGestureText = gesture,
    };

    private bool _scrollBarOnLeft;
    private ScrollViewer? _scrollViewer;

    /// <summary>
    /// Moves this editor's vertical scroll bar from its usual right edge to the left edge, so the
    /// right edge stays free for the connector ribbon and the diff block backgrounds are not clipped
    /// underneath the scroll bar. Done through <see cref="ScrollBarPlacement"/> on the editor's own
    /// internal ScrollViewer, which swaps which grid column the scroll bar and the content occupy in
    /// that ScrollViewer's own template - not by mirroring this control with FlowDirection, which used
    /// to also flip the coordinate space a stylus reports through GetPosition and reversed the
    /// direction of pen-drag panning on this editor while mouse dragging stayed correct.
    /// </summary>
    public void PlaceScrollBarOnTheLeft()
    {
        _scrollBarOnLeft = true;
        ApplyScrollBarPlacement();
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _scrollViewer = FindScrollViewer(this);
        ApplyScrollBarPlacement();
    }

    private void ApplyScrollBarPlacement()
    {
        if (_scrollViewer is not null) ScrollBarPlacement.SetIsOnLeft(_scrollViewer, _scrollBarOnLeft);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer scrollViewer) return scrollViewer;
            var nested = FindScrollViewer(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private static bool IsDescendantOfScrollBar(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is ScrollBar) return true;
            element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }
        return false;
    }

    private void OnStylusPanDown(object sender, StylusDownEventArgs e)
    {
        if (e.StylusDevice.TabletDevice.Type != TabletDeviceType.Stylus) return;
        // A pen press on the scroll bar itself (either orientation) must drag that scroll bar the
        // same way a mouse would, not be swallowed into panning the content underneath it.
        if (IsDescendantOfScrollBar(e.OriginalSource as DependencyObject)) return;
        _panningStylus = e.StylusDevice;
        BeginPan(e.GetPosition(this));
    }

    private void OnStylusPanMove(object sender, StylusEventArgs e)
    {
        if (!ReferenceEquals(e.StylusDevice, _panningStylus)) return;
        if (!UpdatePan(e.GetPosition(this))) return;
        if (!IsStylusCaptured) CaptureStylus();
        e.Handled = true;
    }

    private void OnStylusPanUp(object sender, StylusEventArgs e)
    {
        if (!ReferenceEquals(e.StylusDevice, _panningStylus)) return;
        var wasPanning = _isStylusPanning;
        EndStylusPan();
        if (wasPanning) e.Handled = true;
    }

    private void EndStylusPan()
    {
        if (IsStylusCaptured) ReleaseStylusCapture();
        _panningStylus = null;
        EndPan();
    }

    /// <summary>
    /// Starts a drag that pans this editor. Kept apart from the stylus events so the panning itself
    /// carries no dependency on a device that only a real pen can raise.
    /// </summary>
    public void BeginPan(Point origin)
    {
        _stylusInertia.Stop();
        _stylusPanStart = origin;
        _lastStylusPanPoint = origin;
        _lastStylusPanTime = PanClock();
        _stylusVelocity = new Vector();
        _stylusScrollStart = TextArea.TextView.ScrollOffset;
        _isStylusPanning = false;
        PanStarted?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Moves the drag on. False until it passes the threshold that tells a pan from a tap.</summary>
    public bool UpdatePan(Point position)
    {
        var delta = position - _stylusPanStart;
        if (!_isStylusPanning && delta.Length < 3) return false;
        _isStylusPanning = true;
        ScrollToVerticalOffset(Math.Max(0, _stylusScrollStart.Y - delta.Y));
        ScrollToHorizontalOffset(Math.Max(0, _stylusScrollStart.X - delta.X));
        var now = PanClock();
        var elapsedMilliseconds = (now - _lastStylusPanTime).TotalMilliseconds;
        if (elapsedMilliseconds > 0)
        {
            var movement = position - _lastStylusPanPoint;
            var instantaneousVelocity = new Vector(-movement.X / elapsedMilliseconds, -movement.Y / elapsedMilliseconds);
            _stylusVelocity = _stylusVelocity * 0.35 + instantaneousVelocity * 0.65;
        }
        _lastStylusPanPoint = position;
        _lastStylusPanTime = now;
        return true;
    }

    /// <summary>Ends the drag, letting a pan that was still moving coast to a stop.</summary>
    public void EndPan()
    {
        var wasPanning = _isStylusPanning;
        _isStylusPanning = false;
        if (wasPanning) _stylusInertia.Start(_stylusVelocity);
    }

    private static TimeSpan PanClock() => TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);

    /// <summary>
    /// Raised when a pen starts dragging this editor. A pen reports stylus events only, so a view that
    /// synchronises two editors cannot learn from the mouse events which pane the user is working in.
    /// </summary>
    public event EventHandler? PanStarted;

    /// <summary>Raised when the visible region changed and the connectors must be recalculated.</summary>
    public event EventHandler? ViewChanged;

    public event EventHandler? CaretLineChanged;

    /// <summary>Where the loaded content came from; used in the header and for saving.</summary>
    public string? FilePath
    {
        get => _filePath;
        set
        {
            _filePath = value;
            UpdateSyntaxColouring();
        }
    }

    public EncodingChoice EncodingChoice { get; set; } = EncodingCatalog.Utf8;

    public LineEndingKind LineEnding { get; set; } = LineEndingKind.Lf;

    public bool IsBinaryContent
    {
        get => _isBinaryContent;
        set
        {
            _isBinaryContent = value;
            UpdateSyntaxColouring();
        }
    }

    public void UseLanguageOf(string? path)
    {
        _languagePath = path;
        UpdateSyntaxColouring();
    }

    private void UpdateSyntaxColouring()
    {
        var wanted = _syntaxColouringEnabled && !_isBinaryContent && Document?.TextLength <= SyntaxCatalogue.MaximumCharacters
            ? SyntaxCatalogue.ForFile(_languagePath ?? _filePath)
            : null;
        var palette = SyntaxPalette.Current;
        if (ReferenceEquals(wanted, _syntaxDefinition) && ReferenceEquals(palette, _syntaxPalette)) return;
        if (_colorizer is not null) TextArea.TextView.LineTransformers.Remove(_colorizer);
        _colorizer = wanted is null ? null : new ThemedHighlightingColorizer(wanted, palette);
        if (_colorizer is not null) TextArea.TextView.LineTransformers.Add(_colorizer);
        _syntaxDefinition = wanted;
        _syntaxPalette = palette;
        TextArea.TextView.Redraw();
    }

    public DiffDecorationSet Decorations
    {
        get => _renderer.Decorations;
        set
        {
            _renderer.Decorations = value;
            Redraw();
        }
    }

    /// <summary>Zero-based range on this side of the active change. A zero count selects its insertion boundary.</summary>
    internal (int Start, int Count)? ActiveBlockRange
    {
        get => _renderer.ActiveBlockRange;
        set
        {
            if (_renderer.ActiveBlockRange == value) return;
            _renderer.ActiveBlockRange = value;
            Redraw();
        }
    }

    public DiffDecorationSet SearchMatches
    {
        get => _renderer.SearchMatches;
        set
        {
            _renderer.SearchMatches = value;
            Redraw();
        }
    }

    public int CaretLineIndex => Math.Max(0, TextArea.Caret.Line - 1);

    public int DocumentLineCount => Document?.LineCount ?? 0;

    /// <summary>The document as loss free lines, ready for the diff engine.</summary>
    public IReadOnlyList<TextLine> GetLines() => LineEndings.Split(Text);

    public void ApplyAppearance(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        FontFamily = new FontFamily(settings.EditorFontFamily);
        FontSize = settings.EditorFontSize;
        ShowLineNumbers = settings.ShowLineNumbers;
        WordWrap = settings.WordWrap;
        Options.ShowSpaces = settings.ShowWhitespace;
        Options.ShowTabs = settings.ShowWhitespace;
        Options.ShowEndOfLine = settings.ShowWhitespace;
        Options.IndentationSize = Math.Max(1, settings.DiffOptions.TabWidth);
        Background = ThemeService.Brush("EditorBackground");
        Foreground = ThemeService.Brush("EditorForeground");
        LineNumbersForeground = ThemeService.Brush("EditorLineNumber");
        TextArea.SelectionBrush = ThemeService.Brush("EditorSelection");
        TextArea.SelectionBorder = null;
        TextArea.SelectionForeground = null;
        TextArea.Caret.CaretBrush = ThemeService.Brush("EditorForeground");
        _renderer.CurrentLineBrush = ThemeService.Brush("EditorCurrentLine");
        _syntaxColouringEnabled = settings.SyntaxColouring;
        UpdateSyntaxColouring();
        Redraw();
    }

    public void Redraw()
    {
        TextArea.TextView.InvalidateLayer(ICSharpCode.AvalonEdit.Rendering.KnownLayer.Background);
        _lineNumberMargin.InvalidateVisual();
    }

    /// <summary>Replaces the whole document without adding an undo step for the load.</summary>
    public void SetContent(string text)
    {
        var document = new TextDocument(text);
        document.UndoStack.ClearAll();
        Document = document;
        IsModified = false;
    }

    /// <summary>Top of a line in the coordinate system of the text view, adjusted for scrolling.</summary>
    public double GetLineTop(int lineIndex)
    {
        var view = TextArea.TextView;
        var document = Document;
        if (document is null) return 0;
        var clamped = Math.Clamp(lineIndex, 0, Math.Max(0, document.LineCount - 1));
        try
        {
            if (lineIndex >= document.LineCount)
                return view.DocumentHeight - view.ScrollOffset.Y + (lineIndex - document.LineCount) * view.DefaultLineHeight;
            return view.GetVisualTopByDocumentLine(clamped + 1) - view.ScrollOffset.Y;
        }
        catch (ArgumentException)
        {
            return 0;
        }
    }

    /// <summary>Bottom of a line range, so a block of zero lines collapses to a single position.</summary>
    public double GetLineBottom(int lineIndex) => GetLineTop(lineIndex + 1);

    public double LineHeight => TextArea.TextView.DefaultLineHeight;

    /// <summary>
    /// The zero based document line at the top of the viewport. Lines are looked up by their real
    /// visual position, because with word wrap a long line is several rows tall and dividing the
    /// scroll offset by the line height would run ahead of the document.
    /// </summary>
    public int FirstVisibleLine => DocumentLineAtVisualTop(TextArea.TextView.ScrollOffset.Y);

    /// <summary>The number of document lines that are at least partly in the viewport.</summary>
    public int VisibleLineCount
    {
        get
        {
            var view = TextArea.TextView;
            var last = DocumentLineAtVisualTop(view.ScrollOffset.Y + Math.Max(0, view.ActualHeight - 1));
            return Math.Max(1, last - FirstVisibleLine + 1);
        }
    }

    private int DocumentLineAtVisualTop(double visualTop)
    {
        var document = Document;
        if (document is null || document.LineCount == 0) return 0;
        var view = TextArea.TextView;
        var top = Math.Clamp(visualTop, 0, Math.Max(0, view.DocumentHeight - 1));
        var line = view.GetDocumentLineByVisualTop(top);
        return line is null ? 0 : line.LineNumber - 1;
    }

    public void ScrollToLineIndex(int lineIndex, bool center = true)
    {
        var count = Math.Max(1, DocumentLineCount);
        var line = Math.Clamp(lineIndex + 1, 1, count);
        if (center) ScrollTo(line, 0);
        else ScrollToVerticalOffset(Math.Max(0, TextArea.TextView.GetVisualTopByDocumentLine(line)));
    }

    public void MoveCaretToLine(int lineIndex)
    {
        var count = Math.Max(1, DocumentLineCount);
        var line = Math.Clamp(lineIndex + 1, 1, count);
        TextArea.Caret.Line = line;
        TextArea.Caret.Column = 1;
        TextArea.Caret.BringCaretToView();
    }

    public double ScrollViewportHeight => Math.Max(0, ((IScrollInfo)TextArea.TextView).ViewportHeight);

    public double GetSyncFraction(double verticalOffset)
    {
        var page = ScrollViewportHeight;
        var range = TextArea.TextView.DocumentHeight - page;
        if (page <= 0 || range <= 0) return 0;
        if (verticalOffset <= PositionTolerance) return 0;
        if (verticalOffset >= range - PositionTolerance) return 1;
        var ramp = Math.Min(page, range) / 2;
        var fraction = 0.5 * Math.Min(1, verticalOffset / ramp) + 0.5 * Math.Max(0, (verticalOffset - (range - ramp)) / ramp);
        return Math.Min(1, fraction);
    }

    private const double PositionTolerance = 1e-6;

    public void StopInertia() => _stylusInertia.Stop();

    public double GetLineAtViewportFraction(double verticalOffset, double fraction) =>
        GetLineAtDocumentY(verticalOffset + fraction * ScrollViewportHeight);

    public double GetOffsetPlacingLineAt(double line, double viewportY) => ClampToReachable(GetDocumentYOfLine(line) - viewportY);

    public double GetCenteredOffset(double line) => ClampToReachable(GetDocumentYOfLine(line) - ScrollViewportHeight / 2);

    public double ClampToReachable(double offset)
    {
        var view = TextArea.TextView;
        var max = Options.AllowScrollBelowDocument
            ? view.DocumentHeight - Math.Max(view.DefaultLineHeight, 30)
            : view.DocumentHeight - ScrollViewportHeight;
        return Math.Clamp(offset, 0, Math.Max(0, max));
    }

    private double GetLineAtDocumentY(double y)
    {
        var view = TextArea.TextView;
        var document = Document;
        var lineHeight = view.DefaultLineHeight;
        if (document is null || document.LineCount == 0 || lineHeight <= 0) return 0;
        if (y <= PositionTolerance) return Math.Min(0, y / lineHeight);
        var height = view.DocumentHeight;
        if (y >= height - PositionTolerance) return document.LineCount + Math.Max(0, y - height) / lineHeight;
        var line = view.GetDocumentLineByVisualTop(y);
        var top = view.GetVisualTopByDocumentLine(line.LineNumber);
        var bottom = line.LineNumber < document.LineCount ? view.GetVisualTopByDocumentLine(line.LineNumber + 1) : height;
        var span = bottom - top;
        return line.LineNumber - 1 + (span > 0 ? Math.Clamp((y - top) / span, 0, 1) : 0);
    }

    public double GetDocumentYOfLine(double line)
    {
        var view = TextArea.TextView;
        var document = Document;
        var lineHeight = view.DefaultLineHeight;
        if (document is null || document.LineCount == 0 || lineHeight <= 0) return 0;
        if (line <= 0) return line * lineHeight;
        var count = document.LineCount;
        var height = view.DocumentHeight;
        if (line >= count) return height + (line - count) * lineHeight;
        var index = (int)Math.Floor(line);
        var top = view.GetVisualTopByDocumentLine(index + 1);
        var bottom = index + 1 < count ? view.GetVisualTopByDocumentLine(index + 2) : height;
        return top + (line - index) * (bottom - top);
    }
}
