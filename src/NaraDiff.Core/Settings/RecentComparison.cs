namespace NaraDiff.Core.Settings;

public enum RecentComparisonKind
{
    File,
    Folder,
    VersionControl
}

/// <summary>The inputs needed to reopen a comparison. For Git, the left path is the repository root.</summary>
public sealed record RecentComparison(
    RecentComparisonKind Kind, string LeftPath, string? RightPath = null, string? Revision = null)
{
    internal bool IsUsable => !string.IsNullOrWhiteSpace(LeftPath) && (Kind switch
    {
        RecentComparisonKind.File or RecentComparisonKind.Folder => !string.IsNullOrWhiteSpace(RightPath) && Revision is null,
        RecentComparisonKind.VersionControl => RightPath is null && !string.IsNullOrWhiteSpace(Revision) && !Revision.StartsWith('-'),
        _ => false
    });

    internal bool SameTarget(RecentComparison other) =>
        Kind == other.Kind &&
        SamePath(LeftPath, other.LeftPath) &&
        SamePath(RightPath, other.RightPath) &&
        string.Equals(Revision, other.Revision, StringComparison.Ordinal);

    private static bool SamePath(string? left, string? right) => string.Equals(
        left is null ? null : Path.TrimEndingDirectorySeparator(left),
        right is null ? null : Path.TrimEndingDirectorySeparator(right), StringComparison.OrdinalIgnoreCase);
}
