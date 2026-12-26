using System.ComponentModel;

namespace NtfsShrinkHelper.Core;

/// <summary>Relocate <paramref name="Count"/> clusters of a stream, starting at <paramref name="Vcn"/>, between volume positions.</summary>
public readonly record struct Move(string Stream, long Vcn, long From, long To, long Count);

/// <param name="Moves">Moves in the order they should run.</param>
/// <param name="Blocked">Reasons why some pieces cannot be moved.</param>
public sealed record MovePlan(IReadOnlyList<Move> Moves, IReadOnlyList<string> Blocked);

public sealed record MakeRoomResult(int Moved, IReadOnlyList<string> Problems, MovePlan Remaining)
{
    public bool Complete => Remaining.Moves.Count == 0 && Remaining.Blocked.Count == 0;
}

/// <summary>
/// Moves NTFS system streams that lie beyond a target size to free space below it.
/// Ordinary files are left alone, because Windows relocates those itself when it shrinks a volume.
/// </summary>
public static class MakeRoom
{
    const int MaxPasses = 3;

    public static MovePlan Plan(IEnumerable<SystemStream> streams, byte[] bitmap, long target)
    {
        var free = FreeRuns(bitmap, target);
        var moves = new List<Move>();
        var blocked = new List<string>();
        foreach (var stream in streams)
        {
            // A heavily fragmented $MFT makes chkdsk demand an offline repair (seen at about 240 pieces),
            // so its pieces are moved whole into a single gap or not at all.
            bool isMft = stream.Name.StartsWith("$MFT::", StringComparison.OrdinalIgnoreCase);
            foreach (var extent in stream.Extents.Where(e => e.End > target))
            {
                // Otherwise only the part beyond the target has to go. The first $MFT piece cannot move whole.
                long skip = isMft && extent.Vcn > 0 ? 0 : Math.Max(0, target - extent.Lcn);
                long vcn = extent.Vcn + skip, lcn = extent.Lcn + skip, left = extent.Count - skip;
                if (vcn == 0 && stream.Name.Equals("$MFT::$DATA", StringComparison.OrdinalIgnoreCase))
                {
                    blocked.Add("The start of $MFT is beyond the target, and NTFS does not allow moving it.");
                    continue;
                }
                while (left > 0)
                {
                    int slot = free.FindIndex(f => f.Count >= left);
                    if (slot < 0 && isMft) { blocked.Add($"No single gap below the target is big enough for a piece of {stream.Name}."); break; }
                    if (slot < 0) slot = Largest(free);
                    if (slot < 0) { blocked.Add($"Not enough free space below the target for {stream.Name}."); break; }
                    long count = Math.Min(Math.Min(left, free[slot].Count), uint.MaxValue);
                    moves.Add(new Move(stream.Name, vcn, lcn, free[slot].Lcn, count));
                    if (count == free[slot].Count) free.RemoveAt(slot);
                    else free[slot] = new Extent(free[slot].Lcn + count, free[slot].Count - count);
                    vcn += count; lcn += count; left -= count;
                }
            }
        }
        return new MovePlan(moves, blocked);
    }

    public static MovePlan Plan(NtfsVolume volume, long target)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(target);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(target, volume.TotalClusters);
        if (volume.BytesPerCluster < 4096)
            return new MovePlan([], [$"Volumes with {volume.BytesPerCluster}-byte clusters are not supported."]);
        return Plan(volume.ReadSystemStreams(out _), volume.ReadBitmap(), target);
    }

    /// <summary>
    /// Runs the moves. The layout can change while this works, so it plans again after each pass
    /// <paramref name="beforeMove"/> is called on the same thread before each move, with the pieces done and the total for this pass.
    /// It stops when nothing is left, a pass achieves nothing, or the pass limit is reached.
    /// </summary>
    public static MakeRoomResult Run(NtfsVolume volume, long target, Action<int, int>? beforeMove = null)
    {
        int moved = 0;
        List<string> problems = [];
        var plan = Plan(volume, target);
        for (int pass = 0; pass < MaxPasses && plan.Moves.Count > 0; pass++)
        {
            int movedBefore = moved;
            problems = [];
            for (int i = 0; i < plan.Moves.Count; i++)
            {
                beforeMove?.Invoke(i, plan.Moves.Count);
                try { volume.Move(plan.Moves[i]); moved++; }
                catch (Win32Exception ex) { problems.Add(ex.Message); }
            }
            plan = Plan(volume, target);
            if (moved == movedBefore) break;
        }
        return new MakeRoomResult(moved, plan.Moves.Count == 0 ? [] : problems.Distinct().ToList(), plan);
    }

    static int Largest(List<Extent> free)
    {
        int best = -1;
        for (int i = 0; i < free.Count; i++) if (best < 0 || free[i].Count > free[best].Count) best = i;
        return best;
    }

    static List<Extent> FreeRuns(byte[] bitmap, long end)
    {
        var runs = new List<Extent>();
        long start = -1;
        for (long c = 0; c < end; c++)
        {
            if ((c & 7) == 0 && c + 8 <= end)
            {
                byte b = bitmap[c >> 3];
                if (b == 0xFF && start < 0 || b == 0 && start >= 0) { c += 7; continue; }
            }
            bool used = (bitmap[c >> 3] & (1 << (int)(c & 7))) != 0;
            if (!used && start < 0) start = c;
            else if (used && start >= 0) { runs.Add(new Extent(start, c - start)); start = -1; }
        }
        if (start >= 0) runs.Add(new Extent(start, end - start));
        return runs;
    }
}
