using System.Diagnostics;
using System.Security.Cryptography;
using NtfsShrinkHelper.Core;
using Xunit.Abstractions;

namespace NtfsShrinkHelper.Tests;

/// <summary>Runs only when asked, because it needs administrator rights and attaches a virtual disk.</summary>
public sealed class VirtualDiskFactAttribute : FactAttribute
{
    public VirtualDiskFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("NTFS_SHRINK_HELPER_VHD_TESTS") != "1")
            Skip = "Set NTFS_SHRINK_HELPER_VHD_TESTS=1 and run as administrator.";
    }
}

public class VirtualDiskTests(ITestOutputHelper log)
{
    const long MiB = 1 << 20;

    [VirtualDiskFact]
    public void MakesRoomSoWindowsCanShrink()
    {
        using var disk = new VirtualDisk(1024);
        string root = $@"{disk.Letter}:\";
        for (int i = 0; i < 4000; i++) File.WriteAllText($"{root}small{i}.txt", $"file {i}");
        var random = new Random(3);
        for (int i = 0; i < 8; i++) { var data = new byte[4 * MiB]; random.NextBytes(data); File.WriteAllBytes($"{root}big{i}.bin", data); }
        var before = Hashes(root);

        using var volume = new NtfsVolume(disk.Letter, allowMoves: true);
        Assert.InRange(volume.TotalClusters * volume.BytesPerCluster, 900 * MiB, 1100 * MiB); // only ever the test disk
        long target = 700 * MiB / volume.BytesPerCluster;

        // Recreate the real-world problem: scatter $MFT and its bitmap near the end of the volume.
        long high = 900 * MiB / volume.BytesPerCluster;
        var streams = volume.ReadSystemStreams(out _);
        var mft = streams.Single(s => s.Name == "$MFT::$DATA").Extents.MaxBy(e => e.Count);
        long skip = mft.Vcn == 0 ? 64 : 0, piece = (mft.Count - skip) / 3;
        Assert.True(piece > 0);
        for (int i = 0; i < 3; i++) volume.Move(new Move("$MFT::$DATA", mft.Vcn + skip + i * piece, mft.Lcn + skip + i * piece, high + i * 4096, piece));
        var bits = streams.Single(s => s.Name == "$MFT::$BITMAP").Extents[0];
        volume.Move(new Move("$MFT::$BITMAP", bits.Vcn, bits.Lcn, high + 16000, bits.Count));

        var limitBefore = WindowsTools.ReadShrinkLimit(disk.Letter);
        log.WriteLine($"Before: minimum {limitBefore.MinimumBytes / MiB} MB, blocker {limitBefore.Blocker}");
        Assert.True(limitBefore.MinimumBytes > 700 * MiB, "The test layout should block the shrink.");
        Assert.NotNull(limitBefore.Blocker);
        Assert.True(MakeRoom.Plan(volume, target).Moves.Count >= 4);

        var result = MakeRoom.Run(volume, target);
        log.WriteLine($"Moved {result.Moved}; problems: {string.Join("; ", result.Problems)}");
        Assert.True(result.Complete);
        Assert.Empty(result.Problems);

        Assert.True(WindowsTools.FileSystemIsHealthy(disk.Letter));
        var limitAfter = WindowsTools.ReadShrinkLimit(disk.Letter);
        log.WriteLine($"After: minimum {limitAfter.MinimumBytes / MiB} MB, blocker {limitAfter.Blocker}");
        Assert.True(limitAfter.MinimumBytes <= 700 * MiB);

        volume.Dispose();
        disk.Shrink(700 * MiB);
        Assert.InRange(new DriveInfo(root).TotalSize, 690 * MiB, 700 * MiB);
        Assert.Equal(before, Hashes(root));
        Assert.True(WindowsTools.FileSystemIsHealthy(disk.Letter));
    }

    [VirtualDiskFact]
    public void ReadOnlyVolumeRefusesToMove()
    {
        using var disk = new VirtualDisk(256);
        using var volume = new NtfsVolume(disk.Letter);
        var bits = volume.ReadSystemStreams(out _).Single(s => s.Name == "$MFT::$BITMAP").Extents[0];
        Assert.Throws<InvalidOperationException>(() => volume.Move(new Move("$MFT::$BITMAP", bits.Vcn, bits.Lcn, volume.TotalClusters - 100, bits.Count)));
    }

    static SortedDictionary<string, string> Hashes(string root)
    {
        var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in Directory.GetFiles(root)) { using var s = File.OpenRead(f); hashes[f] = Convert.ToHexString(SHA256.HashData(s)); }
        return hashes;
    }

    /// <summary>A temporary virtual disk with one NTFS volume, deleted on dispose.</summary>
    sealed class VirtualDisk : IDisposable
    {
        readonly string _folder = Directory.CreateTempSubdirectory("nsh-test-").FullName;
        string FilePath => Path.Combine(_folder, "test.vhdx");
        public char Letter { get; }

        public VirtualDisk(int megabytes)
        {
            var taken = DriveInfo.GetDrives().Select(d => d.Name[0]).ToHashSet();
            Letter = Enumerable.Range(0, 20).Select(i => (char)('Z' - i)).First(c => !taken.Contains(c));
            try
            {
                // Every step after "select vdisk" acts on this file only; diskpart stops at the first error.
                DiskPart($"create vdisk file=\"{FilePath}\" maximum={megabytes} type=expandable", $"select vdisk file=\"{FilePath}\"", "attach vdisk",
                    "convert gpt", "create partition primary", "format fs=ntfs unit=4096 label=NSHTEST quick", $"assign letter={Letter}");
                if (new DriveInfo($"{Letter}:").VolumeLabel != "NSHTEST") throw new InvalidOperationException("The test volume did not appear.");
            }
            catch { Dispose(); throw; }
        }

        public void Shrink(long bytes)
        {
            string script = $"$ErrorActionPreference='Stop'; if ((Get-Volume -DriveLetter {Letter}).FileSystemLabel -ne 'NSHTEST') {{ throw 'Not the test disk' }}; Resize-Partition -DriveLetter {Letter} -Size {bytes}";
            Start("powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script);
        }

        public void Dispose()
        {
            if (File.Exists(FilePath))
            {
                try { DiskPart($"select vdisk file=\"{FilePath}\"", "detach vdisk"); } catch (InvalidOperationException) { }
            }
            Directory.Delete(_folder, recursive: true);
        }

        void DiskPart(params string[] lines)
        {
            string script = Path.Combine(_folder, "script.txt");
            File.WriteAllLines(script, lines);
            Start("diskpart.exe", "/s", script);
        }

        static void Start(string tool, params string[] arguments)
        {
            var info = new ProcessStartInfo(tool, arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            info.Environment.Remove("PSModulePath");
            using var process = Process.Start(info)!;
            var error = process.StandardError.ReadToEndAsync();
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0) throw new InvalidOperationException($"{tool} failed ({process.ExitCode}): {output}{error.Result}");
        }
    }
}
