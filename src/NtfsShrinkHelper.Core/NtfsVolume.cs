using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NtfsShrinkHelper.Core;

public sealed record SystemStream(string Name, IReadOnlyList<Extent> Extents);

/// <summary>A mounted NTFS volume, opened read-only unless asked otherwise. Requires administrator rights.</summary>
public sealed class NtfsVolume : IDisposable
{
    const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, FileReadAttributes = 0x80;
    const uint ShareAll = 7, OpenExisting = 3, BackupSemantics = 0x02000000;
    const uint GetNtfsVolumeData = 0x90064, GetVolumeBitmap = 0x9006F, GetRetrievalPointers = 0x90073, MoveFile = 0x90074, LookupStreamFromCluster = 0x901FC;
    const int ErrorHandleEof = 38, ErrorMoreData = 234;

    static readonly string[] SystemStreamNames =
    [
        "$MFT::$DATA", "$MFT::$BITMAP", "$MftMirr", "$UpCase",
        "$Secure:$SDS:$DATA", "$Secure:$SII:$INDEX_ALLOCATION", "$Secure:$SDH:$INDEX_ALLOCATION",
        @"$Extend\$UsnJrnl:$J:$DATA", @"$Extend\$ObjId:$O:$INDEX_ALLOCATION",
        @"$Extend\$Reparse:$R:$INDEX_ALLOCATION", @"$Extend\$RmMetadata\$TxfLog\$TxfLog.blf",
    ];

    readonly SafeFileHandle _volume;
    readonly string _root;
    readonly bool _allowMoves;

    public long TotalClusters { get; }
    public int BytesPerCluster { get; }

    public NtfsVolume(char driveLetter, bool allowMoves = false)
    {
        if (!char.IsAsciiLetter(driveLetter)) throw new ArgumentException("Not a drive letter.", nameof(driveLetter));
        _allowMoves = allowMoves;
        _root = $@"\\.\{char.ToUpperInvariant(driveLetter)}:";
        _volume = Open(_root, allowMoves ? GenericRead | GenericWrite : GenericRead, 0);
        try
        {
            var data = new byte[128];
            Check(DeviceIoControl(_volume, GetNtfsVolumeData, null, 0, data, data.Length, out _, 0), "Read NTFS volume data");
            TotalClusters = BitConverter.ToInt64(data, 16);
            BytesPerCluster = BitConverter.ToInt32(data, 44);
        }
        catch { _volume.Dispose(); throw; }
    }

    /// <summary>Allocation bitmap, one bit per cluster; a set bit is in use.</summary>
    public byte[] ReadBitmap()
    {
        var buffer = new byte[checked((int)((TotalClusters + 7) / 8 + 16))];
        Check(DeviceIoControl(_volume, GetVolumeBitmap, new byte[8], 8, buffer, buffer.Length, out int returned, 0), "Read volume bitmap");
        return buffer[16..returned];
    }

    /// <summary>NTFS metadata streams whose location can be read. Streams that refuse access are listed in <paramref name="unreadable"/>.</summary>
    public IReadOnlyList<SystemStream> ReadSystemStreams(out IReadOnlyList<string> unreadable)
    {
        var found = new List<SystemStream>();
        var failed = new List<string>();
        foreach (var name in SystemStreamNames)
        {
            try
            {
                using var file = Open($@"{_root}\{name}", FileReadAttributes, BackupSemantics);
                found.Add(new SystemStream(name, ReadExtents(file)));
            }
            catch (Win32Exception) { failed.Add(name); }
        }
        unreadable = failed;
        return found;
    }

    /// <summary>Name of the stream that owns a cluster, or null if NTFS reports none.</summary>
    public string? FindOwner(long cluster)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cluster);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(cluster, TotalClusters);
        var input = new byte[16];
        BitConverter.TryWriteBytes(input.AsSpan(4), 1);
        BitConverter.TryWriteBytes(input.AsSpan(8), cluster);
        var output = new byte[70000];
        Check(DeviceIoControl(_volume, LookupStreamFromCluster, input, input.Length, output, output.Length, out int returned, 0), "Look up cluster owner");
        int offset = BitConverter.ToInt32(output, 0), matches = BitConverter.ToInt32(output, 4);
        if (matches == 0 || offset == 0 || offset + 24 >= returned) return null;
        var name = Encoding.Unicode.GetString(output, offset + 24, (returned - offset - 24) & ~1);
        int end = name.IndexOf('\0');
        return end < 0 ? name : name[..end];
    }

    /// <summary>Asks NTFS to relocate part of a stream. NTFS copies and journals the change, and refuses if the destination is in use.</summary>
    public void Move(Move move)
    {
        // Windows accepts moves through a read-only handle, so this has to be enforced here.
        if (!_allowMoves) throw new InvalidOperationException("The volume was opened without permission to move data.");
        using var file = Open($@"{_root}\{move.Stream}", FileReadAttributes, BackupSemantics);
        var data = new MoveFileData { File = file.DangerousGetHandle(), StartingVcn = move.Vcn, StartingLcn = move.To, ClusterCount = checked((uint)move.Count) };
        bool ok = DeviceIoControl(_volume, MoveFile, ref data, Marshal.SizeOf<MoveFileData>(), 0, 0, out _, 0);
        int error = ok ? 0 : Marshal.GetLastPInvokeError();
        GC.KeepAlive(file);
        if (!ok) throw new Win32Exception(error, $"Move {move.Stream}: {new Win32Exception(error).Message}");
    }

    static List<Extent> ReadExtents(SafeFileHandle file)
    {
        var extents = new List<Extent>();
        var buffer = new byte[65536];
        long vcn = 0;
        while (true)
        {
            bool ok = DeviceIoControl(file, GetRetrievalPointers, BitConverter.GetBytes(vcn), 8, buffer, buffer.Length, out _, 0);
            int error = ok ? 0 : Marshal.GetLastPInvokeError();
            if (error == ErrorHandleEof) return extents; // resident or empty
            if (!ok && error != ErrorMoreData) throw new Win32Exception(error);
            int count = BitConverter.ToInt32(buffer, 0);
            vcn = BitConverter.ToInt64(buffer, 8);
            for (int i = 0; i < count; i++)
            {
                long next = BitConverter.ToInt64(buffer, 16 + i * 16), lcn = BitConverter.ToInt64(buffer, 24 + i * 16);
                if (lcn >= 0) extents.Add(new Extent(lcn, next - vcn, vcn)); // -1 is a sparse hole
                vcn = next;
            }
            if (ok) return extents;
        }
    }

    static SafeFileHandle Open(string path, uint access, uint flags)
    {
        var handle = CreateFileW(path, access, ShareAll, 0, OpenExisting, flags, 0);
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new Win32Exception(error, $"Open {path}: {new Win32Exception(error).Message}");
    }

    static void Check(bool ok, string action)
    {
        if (ok) return;
        int error = Marshal.GetLastPInvokeError();
        throw new Win32Exception(error, $"{action}: {new Win32Exception(error).Message}");
    }

    public void Dispose() => _volume.Dispose();

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[]? input, int inputLength, byte[] output, int outputLength, out int returned, nint overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle handle, uint code, ref MoveFileData input, int inputLength, nint output, int outputLength, out int returned, nint overlapped);

    [StructLayout(LayoutKind.Sequential)]
    struct MoveFileData { public nint File; public long StartingVcn; public long StartingLcn; public uint ClusterCount; }
}
