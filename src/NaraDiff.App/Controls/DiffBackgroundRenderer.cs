using System.Windows;
using ICSharpCode.AvalonEdit;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;
using System.Reflection.Metadata;

namespace NaraDiff.App.Controls;

/// <summary>
/// Paints changed line backgrounds, the coloured edge bar of each hunk, the inline word ranges, the
/// search matches and the current line. Only the visible lines are drawn, so the cost does not grow
/// with the size of the file.
/// </summary>
public sealed class DiffBackgroundRenderer : IBackgroundRenderer
{
    private static readonly Pen NoPen = CreatePen(Brushes.Transparent, 0);

    public DiffDecorationSet Decorations { get; set; } = DiffDecorationSet.Empty;

    internal (int Start, int Count)? ActiveBlockRange { get; set; }

    public DiffDecorationSet SearchMatches { get; set; } = DiffDecorationSet.Empty;

    public Brush? CurrentLineBrush { get; set; }

    public bool ShowCurrentLine { get; set; } = true;

    public int CurrentLine { get; set; } = -1;

    public KnownLayer Layer => KnownLayer.Background;
    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(textView);
        ArgumentNullException.ThrowIfNull(drawingContext);
        if (textView.VisualLinesValid is false || textView.Document is null) return;
        var width = Math.Max(textView.ActualWidth, 0);
        var scroll = textView.ScrollOffset.Y;
        VisualLine? lastVisualLine = null;
        foreach (var visualLine in textView.VisualLines)
        {
            var documentLine = visualLine.FirstDocumentLine;
            var lineIndex = documentLine.LineNumber - 1;
            var topRaw = visualLine.VisualTop - scroll;
            var top = Math.Round(topRaw, MidpointRounding.AwayFromZero);
            var height = Math.Round(topRaw + visualLine.Height, MidpointRounding.AwayFromZero) - top;
            if (ShowCurrentLine && lineIndex == CurrentLine && CurrentLineBrush is not null)
                drawingContext.DrawRectangle(CurrentLineBrush, null, new Rect(0, top, width, height));
            if (Decorations.TryGet(lineIndex, out var decoration) && decoration is not null)
            {
                DrawBlockLine(drawingContext, decoration, lineIndex, top, height, width);
                DrawInline(textView, drawingContext, documentLine, decoration);
            }
            if (SearchMatches.TryGet(lineIndex, out var match) && match is not null) DrawInline(textView, drawingContext, documentLine, match);
            DrawBoundaryMarker(drawingContext, lineIndex, top, width);
            lastVisualLine = visualLine;
        }
        if (EndBoundaryY(textView, lastVisualLine) is { } endBoundary)
            DrawBoundaryMarker(drawingContext, textView.Document.LineCount, endBoundary, width);
    }

    internal static double? EndBoundaryY(TextView textView, VisualLine? lastVisualLine)
    {
        if (lastVisualLine is null || textView.Document is null) return null;
        if (lastVisualLine.LastDocumentLine.LineNumber != textView.Document.LineCount) return null;
        return Math.Round(lastVisualLine.VisualTop + lastVisualLine.Height - textView.ScrollOffset.Y, MidpointRounding.AwayFromZero);
    }

    internal static double BlockEdgeThickness(bool active) => active ? 2 : 1;

    internal static double BoundaryMarkerThickness(bool active) => active ? 3 : 2;

    // Centre the ribbon strokes just inside the block, level with the solid edges below.
    internal static double SnapRowAfterBoundary(double boundary, double thickness = 1) =>
        Math.Round(boundary, MidpointRounding.AwayFromZero) + thickness / 2;

    internal static double SnapRowBeforeBoundary(double boundary, double thickness = 1) =>
        Math.Round(boundary, MidpointRounding.AwayFromZero) - thickness / 2;

    internal void DrawBlockLine(DrawingContext drawingContext, LineDecoration decoration, int lineIndex, double top, double height, double width)
    {
        drawingContext.DrawRectangle(decoration.Fill, null, new Rect(0, top, width, height));
        if (decoration.EdgeStroke is not { } stroke || !(decoration.IsBlockStart || decoration.IsBlockEnd)) return;
        var active = ActiveBlockRange is { } range && lineIndex >= range.Start && lineIndex - range.Start < range.Count;
        var thickness = BlockEdgeThickness(active);
        if (decoration.IsBlockStart)
            drawingContext.DrawRectangle(stroke, null, new Rect(0, top, width, thickness));
        if (decoration.IsBlockEnd)
            drawingContext.DrawRectangle(stroke, null, new Rect(0, top + height - thickness, width, thickness));
    }

    internal void DrawBoundaryMarker(DrawingContext drawingContext, int lineIndex, double boundaryY, double width)
    {
        if (!Decorations.TryGetBoundaryMarker(lineIndex, out var brush) || brush is null) return;
        var thickness = BoundaryMarkerThickness(ActiveBlockRange == (lineIndex, 0));
        drawingContext.DrawRectangle(brush, null, new Rect(0, boundaryY, width, thickness));
    }

    private static void DrawInline(TextView textView, DrawingContext drawingContext, DocumentLine documentLine, LineDecoration decoration)
    {
        if (decoration.Inline is null || decoration.InlineBrush is null) return;
        foreach (var span in decoration.Inline)
        {
            var start = documentLine.Offset + Math.Clamp(span.Start, 0, documentLine.Length);
            var end = Math.Min(documentLine.EndOffset, documentLine.Offset + span.End);
            if (span.Length == 0)
            {
                // A deletion has no characters on this side. Mark its exact insertion boundary
                // so a missing word, such as "b" in "a b c" versus "a c", remains visible.
                var position = textView.GetVisualPosition(new TextViewPosition(documentLine.LineNumber, start - documentLine.Offset + 1), VisualYPosition.LineTop);
                var scroll = textView.ScrollOffset;
                drawingContext.DrawRoundedRectangle(decoration.InlineBrush, NoPen,
                    new Rect(position.X - scroll.X - 1, position.Y - scroll.Y, 3, textView.DefaultLineHeight), 1.5, 1.5);
                continue;
            }
            if (end <= start) continue;
            var segment = new TextSegment { StartOffset = start, EndOffset = end };
            foreach (var rectangle in BackgroundGeometryBuilder.GetRectsForSegment(textView, segment))
                drawingContext.DrawRoundedRectangle(decoration.InlineBrush, NoPen, rectangle, 2, 2);
        }
    }

    private static Pen CreatePen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness);
        pen.Freeze();
        return pen;
    }
}
