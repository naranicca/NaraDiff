using System.Windows.Media;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace NaraDiff.App.Controls;

/// <summary>
/// Paints the changed-line background below the line numbers, bridging a connector that terminates
/// at the editor edge to the normal diff background in the text view.
/// </summary>
internal sealed class DiffLineNumberMargin(DiffBackgroundRenderer renderer) : LineNumberMargin
{
    protected override void OnRender(DrawingContext drawingContext)
    {
        var textView = TextView;
        if (textView?.VisualLinesValid == true && textView.Document is not null)
        {
            // The right margin is deliberate breathing room between the line number and text.
            // Paint through it so a changed block remains visually continuous.
            var width = Math.Max(ActualWidth + Margin.Right, 0);
            var scroll = textView.ScrollOffset.Y;
            VisualLine? lastVisualLine = null;
            foreach (var visualLine in textView.VisualLines)
            {
                var lineIndex = visualLine.FirstDocumentLine.LineNumber - 1;
                var topRaw = visualLine.VisualTop - scroll;
                var top = Math.Round(topRaw, MidpointRounding.AwayFromZero);
                if (renderer.Decorations.TryGet(lineIndex, out var decoration) && decoration is not null)
                {
                    var height = Math.Round(topRaw + visualLine.Height, MidpointRounding.AwayFromZero) - top;
                    renderer.DrawBlockLine(drawingContext, decoration, lineIndex, top, height, width);
                }
                renderer.DrawBoundaryMarker(drawingContext, lineIndex, top, width);
                lastVisualLine = visualLine;
            }
            if (DiffBackgroundRenderer.EndBoundaryY(textView, lastVisualLine) is { } endBoundary)
                renderer.DrawBoundaryMarker(drawingContext, textView.Document.LineCount, endBoundary, width);
        }
        base.OnRender(drawingContext);
    }
}
