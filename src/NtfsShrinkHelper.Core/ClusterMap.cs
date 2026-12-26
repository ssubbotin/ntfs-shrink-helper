using System.Numerics;

namespace NtfsShrinkHelper.Core;

/// <summary>A contiguous run of clusters on the volume. <paramref name="Vcn"/> is its position inside the stream.</summary>
public readonly record struct Extent(long Lcn, long Count, long Vcn = 0)
{
    public long End => Lcn + Count;
}

public enum CellKind { Free, Partial, Used, System }

/// <summary>One square of the map: clusters [Start, End).</summary>
public readonly record struct Cell(long Start, long End, long Used, bool HasSystem)
{
    public CellKind Kind =>
        HasSystem ? CellKind.System
        : Used == 0 ? CellKind.Free
        : Used == End - Start ? CellKind.Used
        : CellKind.Partial;
}

public static class ClusterMap
{
    /// <summary>Summarizes an NTFS allocation bitmap (bit set = in use) into at most <paramref name="cellCount"/> cells.</summary>
    public static Cell[] Build(byte[] bitmap, long clusters, IEnumerable<Extent> systemExtents, int cellCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(clusters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cellCount);
        if (bitmap.LongLength < (clusters + 7) / 8) throw new ArgumentException("Bitmap is too short.", nameof(bitmap));

        int n = (int)Math.Min(cellCount, clusters);
        var system = new bool[n];
        foreach (var e in systemExtents)
        {
            if (e.Count <= 0 || e.Lcn < 0 || e.Lcn >= clusters) continue;
            int last = CellOf(Math.Min(e.End, clusters) - 1, clusters, n);
            for (int i = CellOf(e.Lcn, clusters, n); i <= last; i++) system[i] = true;
        }

        var cells = new Cell[n];
        for (int i = 0; i < n; i++)
        {
            long start = StartOf(i, clusters, n), end = StartOf(i + 1, clusters, n);
            cells[i] = new Cell(start, end, CountUsed(bitmap, start, end), system[i]);
        }
        return cells;
    }

    /// <summary>The last used cluster in [start, end), or -1 when the range is free.</summary>
    public static long LastUsed(byte[] bitmap, long start, long end)
    {
        for (long c = end - 1; c >= start; c--)
        {
            if ((c & 7) == 7 && c - 7 >= start && bitmap[c >> 3] == 0) { c -= 7; continue; }
            if ((bitmap[c >> 3] & (1 << (int)(c & 7))) != 0) return c;
        }
        return -1;
    }

    public static long CountUsed(byte[] bitmap, long start, long end)
    {
        long used = 0, c = start;
        for (; c < end && (c & 7) != 0; c++) used += (bitmap[c >> 3] >> (int)(c & 7)) & 1;
        for (; c + 8 <= end; c += 8) used += BitOperations.PopCount(bitmap[c >> 3]);
        for (; c < end; c++) used += (bitmap[c >> 3] >> (int)(c & 7)) & 1;
        return used;
    }

    static long StartOf(long cell, long clusters, int n) => (long)((Int128)cell * clusters / n);

    static int CellOf(long cluster, long clusters, int n)
    {
        int i = (int)((Int128)cluster * n / clusters);
        while (i + 1 < n && StartOf(i + 1, clusters, n) <= cluster) i++;
        return i;
    }
}
