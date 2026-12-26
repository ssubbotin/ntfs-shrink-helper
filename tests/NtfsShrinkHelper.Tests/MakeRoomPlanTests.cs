using NtfsShrinkHelper.Core;

namespace NtfsShrinkHelper.Tests;

public class MakeRoomPlanTests
{
    static byte[] AllUsedExcept(int clusters, params int[] free)
    {
        var b = new byte[(clusters + 7) / 8];
        Array.Fill(b, (byte)0xFF);
        foreach (int c in free) b[c >> 3] &= (byte)~(1 << (c & 7));
        return b;
    }

    static SystemStream Stream(string name, params Extent[] extents) => new(name, extents);

    [Fact]
    public void LeavesStreamsBelowTheTargetAlone()
    {
        var plan = MakeRoom.Plan([Stream("$X", new Extent(10, 10, 0))], AllUsedExcept(64, 1), 20);
        Assert.Empty(plan.Moves);
        Assert.Empty(plan.Blocked);
    }

    [Fact]
    public void MovesOnlyThePartBeyondTheTarget()
    {
        var plan = MakeRoom.Plan([Stream("$X", new Extent(18, 4, 100))], AllUsedExcept(64, 5, 6, 7), 20);
        Assert.Equal([new Move("$X", 102, 20, 5, 2)], plan.Moves);
    }

    [Fact]
    public void SplitsWhenNoSingleGapIsBigEnough()
    {
        var plan = MakeRoom.Plan([Stream("$X", new Extent(40, 5, 0))], AllUsedExcept(64, 3, 8, 9, 10, 15, 16), 32);
        Assert.Equal([new Move("$X", 0, 40, 8, 3), new Move("$X", 3, 43, 15, 2)], plan.Moves);
    }

    [Fact]
    public void ReportsWhenThereIsNoRoom()
    {
        // Free clusters beyond the target must not count.
        var plan = MakeRoom.Plan([Stream("$X", new Extent(40, 2, 0))], AllUsedExcept(64, 3, 50, 51), 32);
        Assert.Single(plan.Moves);
        Assert.Single(plan.Blocked);
    }

    [Theory]
    [InlineData("$MFT::$DATA")]
    [InlineData("$MFT::$BITMAP")]
    public void NeverSplitsAnMftPiece(string name)
    {
        var tooSmall = MakeRoom.Plan([Stream(name, new Extent(40, 5, 8))], AllUsedExcept(64, 3, 4, 5, 8, 9, 10), 32);
        Assert.Empty(tooSmall.Moves);
        Assert.Single(tooSmall.Blocked);

        // A piece straddling the target moves whole instead of being cut in two.
        var straddling = MakeRoom.Plan([Stream(name, new Extent(30, 5, 8))], AllUsedExcept(64, 3, 4, 5, 6, 7), 32);
        Assert.Equal([new Move(name, 8, 30, 3, 5)], straddling.Moves);
    }

    [Fact]
    public void NeverMovesTheStartOfTheMft()
    {
        var plan = MakeRoom.Plan([Stream("$MFT::$DATA", new Extent(40, 2, 0), new Extent(50, 1, 2))], AllUsedExcept(64, 3, 4, 5), 32);
        Assert.Equal([new Move("$MFT::$DATA", 2, 50, 3, 1)], plan.Moves);
        Assert.Single(plan.Blocked);
    }

    [Fact]
    public void RandomPlansUseFreeDistinctClustersBelowTheTarget()
    {
        var random = new Random(7);
        for (int round = 0; round < 300; round++)
        {
            const int clusters = 400, target = 250;
            var free = Enumerable.Range(0, clusters).Where(_ => random.Next(3) == 0).ToHashSet();
            var extents = new List<Extent>();
            long vcn = 0;
            for (int c = 200; c < clusters - 10; c += 12) { int n = random.Next(1, 10); extents.Add(new Extent(c, n, vcn)); vcn += n; for (int k = 0; k < n; k++) free.Remove(c + k); }
            var plan = MakeRoom.Plan([Stream("$X", [.. extents])], AllUsedExcept(clusters, [.. free]), target);

            var destinations = plan.Moves.SelectMany(m => Enumerable.Range(0, (int)m.Count).Select(i => (int)m.To + i)).ToList();
            Assert.Equal(destinations.Count, destinations.Distinct().Count());
            Assert.All(destinations, d => Assert.True(d < target && free.Contains(d)));
            var sources = plan.Moves.SelectMany(m => Enumerable.Range(0, (int)m.Count).Select(i => (m.Vcn + i, m.From + i))).ToHashSet();
            var expected = extents.SelectMany(e => Enumerable.Range(0, (int)e.Count).Select(i => (e.Vcn + i, e.Lcn + i))).Where(x => x.Item2 >= target).ToHashSet();
            if (plan.Blocked.Count == 0) Assert.Equal(expected, sources); else Assert.Subset(expected, sources);
        }
    }
}
