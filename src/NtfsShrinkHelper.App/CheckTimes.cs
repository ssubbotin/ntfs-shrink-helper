using System.Globalization;
using System.IO;

namespace NtfsShrinkHelper.App;

/// <summary>Remembers how long the last file system check of each drive took, to estimate the next one.</summary>
static class CheckTimes
{
    static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NtfsShrinkHelper");

    static string FileFor(char drive) => Path.Combine(Folder, $"check-seconds-{drive}.txt");

    public static TimeSpan? Read(char drive)
    {
        try
        {
            return double.TryParse(File.ReadAllText(FileFor(drive)), NumberStyles.Float, CultureInfo.InvariantCulture, out double s) && s is >= 1 and < 86400
                ? TimeSpan.FromSeconds(s) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static void Save(char drive, TimeSpan time)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FileFor(drive), time.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // only an estimate
    }
}
