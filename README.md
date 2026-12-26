# NTFS Shrink Helper

A Windows tool that shows an NTFS volume as a map of squares, finds the files
that stop it from shrinking to a chosen size, and moves the ones NTFS allows.

![NTFS system pieces beyond the target being moved, on a demo disk](docs/make-room.gif)

*Recorded on a temporary 8 GB virtual disk with `$MFT` scattered on purpose.
Playback is slowed down.*

> **Experimental.** This tool moves critical file system data. Making room has been
> run on virtual disks and one real drive. Back up first, and save your BitLocker recovery key if
> the drive is encrypted.

## Why

Disk Management often refuses to shrink a drive that has plenty of free space,
because a small NTFS system file such as `$MFT` sits near the end and Windows
will not move it. This tool shows where those pieces are and moves them.

## Install

Download the `.msi` from [Releases](https://github.com/ssubbotin/ntfs-shrink-helper/releases)
and run it. It needs 64-bit Windows 10 or later, and .NET is included.

The installer is not code-signed, so Windows may show a SmartScreen warning.

## Use

1. Pick a drive, enter the target size in GB and press **Refresh**. Orange squares
   below the white line are NTFS system data in the way.
2. Press **Make room** and confirm. The tool checks the file system, moves the
   pieces, checks again and shows the new limit reported by Windows.
3. Press **Shrink** and confirm. Windows does the resizing and leaves the freed
   space unallocated.

Click a square to see the last file in it.

| Before | After |
|---|---|
| ![Before](docs/before.png) | ![After](docs/after.png) |

## Safety

- Moves go through the documented `FSCTL_MOVE_FILE` interface. NTFS does the
  copying; the tool never writes to the raw disk.
- Nothing moves if the file system check before it does not pass.
- `$MFT` pieces are never split across several gaps. In testing, about 240 pieces
  made `chkdsk` ask for an offline repair.

## Limits

- Ordinary files are left to Windows, which moves them while shrinking.
- The page file, hibernation file and restore points have to be turned off in
  Windows. The tool names the blocker Windows reports.
- The start of `$MFT` cannot be moved, and the locations of `$LogFile` and
  `$Bitmap` are not shown.
- Clusters smaller than 4 KB are not supported.

## Build

Requires Windows and the .NET 10 SDK. The app needs administrator rights to read
the volume layout.

    dotnet build
    dotnet test

The virtual disk tests are skipped by default. To run them, use an administrator
PowerShell window:

    $env:NTFS_SHRINK_HELPER_VHD_TESTS = "1"
    dotnet test

To build the installer:

    dotnet publish src/NtfsShrinkHelper.App -c Release -r win-x64 --self-contained -p:Version=0.1.0 -o publish/app
    dotnet build installer -c Release -p:Version=0.1.0 "-p:AppFiles=$pwd\publish\app" -o publish/msi

Pushing a tag such as `v0.1.0` builds, tests and publishes a release.

## License

[MIT](LICENSE)
