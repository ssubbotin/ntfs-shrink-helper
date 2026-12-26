# NTFS Shrink Helper

A Windows tool that shows an NTFS volume as a map of squares, finds the files
that stop it from shrinking to a chosen size, and moves the ones NTFS allows.

> **Experimental.** This project is at an early stage and does not do any of
> this yet. It will move critical file system data, so back up first.

## Planned

- Cluster map: free space, files, movable system files, fixed files
- Target size marker and a list of what is in the way
- Moves through the documented `FSCTL_MOVE_FILE` interface, never raw disk writes
- File system check after moving
- Tests on throwaway virtual disks

Shrinking itself is left to Windows Disk Management.

## Build

Requires Windows and the .NET 10 SDK.

    dotnet build
    dotnet test

## License

[MIT](LICENSE)
