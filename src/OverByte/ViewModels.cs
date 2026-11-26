using System.Windows;
using System.Windows.Media;
using OverByte.Core;

namespace OverByte;

public sealed class DriveItem
{
    public required string Root { get; init; }
    public required string Label { get; init; }
    public required string Detail { get; init; }
    public GridLength UsedStar { get; init; }
    public GridLength FreeStar { get; init; }
}

public sealed class NodeRow
{
    public required FileNode Node { get; init; }
    public required string Name { get; init; }
    public string? SubText { get; init; }
    public required string SizeText { get; init; }
    public required string PercentText { get; init; }
    public required Brush Swatch { get; init; }
    public required string Glyph { get; init; }
    public GridLength BarStar { get; init; }
    public GridLength RestStar { get; init; }
}

public sealed class TypeRow
{
    public required string Label { get; init; }
    public required Brush Swatch { get; init; }
    public required string SizeText { get; init; }
    public required string CountText { get; init; }
    public GridLength BarStar { get; init; }
    public GridLength RestStar { get; init; }
}

/// <summary>One row of the pro-mode table. Raw values drive sorting; *Text values display.</summary>
public sealed class ProRow
{
    public required FileNode Node { get; init; }
    public required string Name { get; init; }
    public required string Glyph { get; init; }
    public required Brush Swatch { get; init; }
    public long Size { get; init; }
    public required string SizeText { get; init; }
    public long Alloc { get; init; }
    public required string AllocText { get; init; }
    public required string PercentText { get; init; }
    public long Files { get; init; }
    public required string FilesText { get; init; }
    public long Folders { get; init; }
    public required string FoldersText { get; init; }
    public long Direct { get; init; }
    public required string DirectText { get; init; }
    public required string Type { get; init; }
    public required string Ext { get; init; }
    public DateTime? Modified { get; init; }
    public DateTime? Created { get; init; }
    public DateTime? Accessed { get; init; }
    public required string Attr { get; init; }
}

internal static class Brushes2
{
    private static readonly Dictionary<uint, Brush> Cache = new();

    public static Brush FromArgb(uint argb)
    {
        if (Cache.TryGetValue(argb, out var b)) return b;
        var brush = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        brush.Freeze();
        Cache[argb] = brush;
        return brush;
    }

    public static (GridLength Filled, GridLength Empty) Bar(double fraction)
    {
        fraction = Math.Clamp(fraction, 0, 1);
        return (new GridLength(fraction, GridUnitType.Star), new GridLength(1 - fraction, GridUnitType.Star));
    }
}
