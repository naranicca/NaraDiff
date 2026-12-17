using System.IO;
using System.Windows;
using System.Windows.Controls;
using NaraDiff.App.Services;
using NaraDiff.Core.Settings;

namespace NaraDiff.App.Controls;

public partial class RecentComparisonsList : UserControl
{
    public RecentComparisonsList() => InitializeComponent();

    internal event EventHandler<RecentComparison>? OpenRequested;

    internal void SetComparisons(IEnumerable<RecentComparison> comparisons) =>
        Rows.ItemsSource = comparisons.Select(comparison => new Row(comparison)).ToArray();

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Row row }) OpenRequested?.Invoke(this, row.Comparison);
    }

    private sealed class Row(RecentComparison comparison)
    {
        public RecentComparison Comparison => comparison;

        public string LeftName => comparison.Revision is { } revision
            ? $"{NameOf(comparison.LeftPath)} · {GitRevision.ShortName(revision)}"
            : NameOf(comparison.LeftPath);

        public string? RightName => comparison.RightPath is { } path ? NameOf(path) : null;

        public string Description => comparison.Revision is { } revision
            ? $"Git: {comparison.LeftPath}\n{revision} ↔ working tree"
            : $"{comparison.Kind} comparison\nLeft: {comparison.LeftPath}\nRight: {comparison.RightPath}";

        private static string NameOf(string path)
        {
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            return string.IsNullOrEmpty(name) ? path : name;
        }
    }
}
