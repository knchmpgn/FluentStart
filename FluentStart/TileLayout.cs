using System;

namespace FluentStart;

/// <summary>
/// Window-width arithmetic for the Start menu. The tile grid is <c>columns</c> small cells wide (a Medium tile is 2 cells, Wide/Large 4),
/// so only even column counts keep every tile whole; the window snaps to those widths when resized.
/// </summary>
public static class TileLayout
{
    public const double Rail = 48, Pad = 32, Cell = 52;   // Pad: 14 left of the first tile column (12 content margin + 2 tile margin) + 22 right of the last (32 - 10)
    public const int MinColumns = 6, MaxColumns = 16;

    /// <summary>Window width in DIPs for a column count.</summary>
    public static double WidthFor(int columns) => Rail + columns * Cell + Pad;

    /// <summary>Even columns within [6, 16].</summary>
    public static int Normalize(int columns) => Math.Clamp(columns - columns % 2, MinColumns, MaxColumns);

    /// <summary>Allowed column count whose window width is closest to <paramref name="widthDip"/> (never wider than <paramref name="maxWidthDip"/> unless even the minimum is).</summary>
    public static int Nearest(double widthDip, double maxWidthDip = double.MaxValue)
    {
        int best = MinColumns;
        double bestDiff = double.MaxValue;
        for (int c = MinColumns; c <= MaxColumns; c += 2)
        {
            double w = WidthFor(c);
            if (w > maxWidthDip && c > MinColumns) break;
            double diff = Math.Abs(w - widthDip);
            if (diff < bestDiff) { bestDiff = diff; best = c; }
        }
        return best;
    }

    /// <summary>Largest allowed column count not exceeding <paramref name="preferred"/> that fits in <paramref name="maxWidthDip"/>.</summary>
    public static int Fit(int preferred, double maxWidthDip)
    {
        for (int c = Normalize(preferred); c > MinColumns; c -= 2)
            if (WidthFor(c) <= maxWidthDip) return c;
        return MinColumns;
    }
}
