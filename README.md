# NTFS Shrink Helper

A Windows tool that shows an NTFS volume as a map of squares, finds the files
that stop it from shrinking to a chosen size, and moves the ones NTFS allows.

> **Experimental.** The current version is a read-only preview: it shows the map
> but does not move anything yet.

## Works now

- Cluster map: free, partly used and full squares, and NTFS system data
- Target size marker, with the NTFS system pieces found beyond it
- Click a square to see the last file in it

## Planned

- Move what is in the way through the documented `FSCTL_MOVE_FILE` interface,
  never raw disk writes
- File system check after moving
- Tests on throwaway virtual disks

Shrinking itself is left to Windows Disk Management.

## Build

Requires Windows and the .NET 10 SDK. The app needs administrator rights to read
the volume layout.

    dotnet build
    dotnet test

## License

[MIT](LICENSE)
