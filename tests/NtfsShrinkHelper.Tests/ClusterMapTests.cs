using NtfsShrinkHelper.Core;

namespace NtfsShrinkHelper.Tests;

public class ClusterMapTests
{
    static byte[] Bitmap(long clusters, params long[] used)
    {
        var b = new byte[(clusters + 7) / 8];
        foreach (var c in used) b[c >> 3] |= (byte)(1 << (int)(c & 7));
        return b;
    }

    [Fact]
    public void ClassifiesCells()
    {
        var cells = ClusterMap.Build(Bitmap(40, 10, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 35), 40, [new Extent(35, 1)], 4);
        Assert.Equal([CellKind.Free, CellKind.Partial, CellKind.Used, CellKind.System], cells.Select(c => c.Kind));
    }

    [Theory]
    [InlineData(1000, 7)]
    [InlineData(1001, 64)]
    [InlineData(5, 100)]
    public void CellsCoverEveryClusterOnce(long clusters, int count)
    {
        var random = new Random(1);
        var used = Enumerable.Range(0, (int)clusters).Where(_ => random.Next(2) == 0).Select(i => (long)i).ToArray();
        var cells = ClusterMap.Build(Bitmap(clusters, used), clusters, [], count);
        Assert.Equal(0, cells[0].Start);
        Assert.Equal(clusters, cells[^1].End);
        for (int i = 1; i < cells.Length; i++) Assert.Equal(cells[i - 1].End, cells[i].Start);
        foreach (var c in cells) Assert.Equal(used.Count(u => u >= c.Start && u < c.End), c.Used);
    }

    [Fact]
    public void SystemExtentMarksExactlyTheCellsItTouches()
    {
        for (long lcn = 0; lcn < 101; lcn++)
        {
            var cells = ClusterMap.Build(Bitmap(101), 101, [new Extent(lcn, 5)], 13);
            foreach (var c in cells) Assert.Equal(c.Start < lcn + 5 && c.End > lcn, c.HasSystem);
        }
    }

    [Fact]
    public void LastUsedMatchesSimpleScan()
    {
        long[] used = [3, 17, 40];
        var b = Bitmap(64, used);
        for (long s = 0; s < 64; s++)
            for (long e = s; e <= 64; e++)
                Assert.Equal(used.Where(u => u >= s && u < e).DefaultIfEmpty(-1).Max(), ClusterMap.LastUsed(b, s, e));
    }

    [Fact]
    public void RejectsShortBitmap() => Assert.Throws<ArgumentException>(() => ClusterMap.Build(new byte[1], 9, [], 1));
}
