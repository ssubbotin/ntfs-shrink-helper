using System.Diagnostics;
using System.Globalization;

namespace NtfsShrinkHelper.Core;

/// <param name="MinimumBytes">Smallest partition size Windows will currently shrink to.</param>
/// <param name="Blocker">Last file Windows considers unmovable, if it reported one.</param>
public sealed record ShrinkLimit(long MinimumBytes, string? Blocker);

/// <summary>Checks that are left to Windows' own tools.</summary>
public static class WindowsTools
{
    /// <summary>Online, read-only file system scan. True when chkdsk reports no problems.</summary>
    public static bool FileSystemIsHealthy(char drive) =>
        Run("chkdsk.exe", [$"{Letter(drive)}:", "/scan", "/perf"]).ExitCode == 0;

    public static ShrinkLimit ReadShrinkLimit(char drive)
    {
        char d = Letter(drive);
        string script = $$"""
            $ErrorActionPreference = 'Stop'
            $since = Get-Date
            $min = (Get-PartitionSupportedSize -DriveLetter {{d}}).SizeMin
            $id = (Get-Volume -DriveLetter {{d}}).UniqueId.TrimEnd('\')
            $file = ''
            try {
                $file = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'Microsoft-Windows-Defrag'; Id = 259; StartTime = $since.AddSeconds(-1) } |
                    Where-Object { "$($_.Properties[1].Value)".TrimEnd('\') -eq $id } | Select-Object -First 1 | ForEach-Object { $_.Properties[2].Value }
            } catch { }
            "RESULT|$min|$file"
            """;
        var (code, output, error) = Run("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script]);
        var parts = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("RESULT|"))?.Split('|', 3);
        if (code != 0 || parts is null || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long minimum))
            throw new InvalidOperationException($"Windows did not report a shrink limit. {error.Trim()}");
        return new ShrinkLimit(minimum, parts[2].Length == 0 ? null : parts[2]);
    }

    static char Letter(char drive) =>
        char.IsAsciiLetter(drive) ? char.ToUpperInvariant(drive) : throw new ArgumentException("Not a drive letter.", nameof(drive));

    static (int ExitCode, string Output, string Error) Run(string tool, string[] arguments)
    {
        string path = tool == "powershell.exe"
            ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", tool)
            : Path.Combine(Environment.SystemDirectory, tool);
        var info = new ProcessStartInfo(path, arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        // A PowerShell 7 parent would otherwise make Windows PowerShell load incompatible modules.
        info.Environment.Remove("PSModulePath");
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output, error.Result);
    }
}
