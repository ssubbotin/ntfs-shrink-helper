using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using System.Windows.Threading;
using NtfsShrinkHelper.Core;

namespace NtfsShrinkHelper.App;

public partial class MainWindow : Window
{
    const double GiB = 1L << 30;

    sealed record Snapshot(char Drive, long Clusters, int BytesPerCluster, byte[] Bitmap, IReadOnlyList<SystemStream> Streams, IReadOnlyList<string> Unreadable);

    Snapshot? _snapshot;
    int _request;

    public MainWindow()
    {
        InitializeComponent();
        foreach (var (kind, text) in new[] { (CellKind.Free, "Free"), (CellKind.Partial, "Partly used"), (CellKind.Used, "Full"), (CellKind.System, "Contains NTFS system data") })
        {
            Legend.Children.Add(new Rectangle { Width = 12, Height = 12, Fill = ClusterMapView.BrushFor(kind), Margin = new Thickness(0, 0, 5, 0) });
            Legend.Children.Add(new TextBlock { Text = text, Margin = new Thickness(0, 0, 18, 0) });
        }
        Legend.Children.Add(new TextBlock { Text = "White line: target size" });
        foreach (var drive in DriveInfo.GetDrives())
            if (drive.IsReady && drive.DriveType == DriveType.Fixed && drive.DriveFormat == "NTFS") Drives.Items.Add(drive.Name[..2]);
        Map.CellClicked += OnCellClicked;
        Loaded += async (_, _) =>
        {
            if (Drives.Items.Count == 0) { Summary.Text = "No NTFS drives found."; Refresh.IsEnabled = false; return; }
            Drives.SelectedIndex = 0;
            Drives.SelectionChanged += async (_, _) => await LoadAsync();
            await LoadAsync();
        };
    }

    async void OnRefresh(object sender, RoutedEventArgs e) => await LoadAsync();

    void OnMapSizeChanged(object sender, SizeChangedEventArgs e) => Render();

    async Task LoadAsync()
    {
        if (Drives.SelectedItem is not string name) return;
        int request = ++_request;
        Refresh.IsEnabled = false;
        Summary.Text = $"Reading {name}…";
        try
        {
            var snapshot = await Task.Run(() =>
            {
                using var volume = new NtfsVolume(name[0]);
                return Read(name[0], volume);
            });
            if (request != _request) return;
            _snapshot = snapshot;
            Details.Text = "Click a square to see what is in it.";
            Render();
        }
        catch (Win32Exception ex)
        {
            if (request != _request) return;
            _snapshot = null;
            Map.Show([], long.MaxValue);
            Summary.Text = ex.Message;
        }
        finally { if (request == _request) Refresh.IsEnabled = true; }
    }

    static Snapshot Read(char drive, NtfsVolume volume)
    {
        var streams = volume.ReadSystemStreams(out var unreadable);
        return new Snapshot(drive, volume.TotalClusters, volume.BytesPerCluster, volume.ReadBitmap(), streams, unreadable);
    }

    void Render()
    {
        if (_snapshot is not { } s) return;
        double size = s.Clusters * (double)s.BytesPerCluster / GiB;
        bool valid = TryReadTarget(s, out long target);
        string? problem = valid || string.IsNullOrWhiteSpace(TargetSize.Text) ? null : $"Enter a target between 0 and {size:F1} GB. ";

        Map.Show(ClusterMap.Build(s.Bitmap, s.Clusters, s.Streams.SelectMany(x => x.Extents), Map.Capacity), valid ? target : long.MaxValue);

        double Gb(long clusters) => clusters * (double)s.BytesPerCluster / GiB;
        long used = ClusterMap.CountUsed(s.Bitmap, 0, s.Clusters);
        var text = $"{problem}{s.Drive}: {size:F1} GB, {Gb(used):F1} GB used, {Gb(s.Clusters - used):F1} GB free.";
        if (target < s.Clusters)
        {
            var beyond = s.Streams.Select(x => (x.Name, Count: x.Extents.Count(e => e.End > target))).Where(x => x.Count > 0).ToList();
            text += $" Beyond the target: {Gb(ClusterMap.CountUsed(s.Bitmap, target, s.Clusters)):F1} GB of data; NTFS system pieces: "
                + (beyond.Count == 0 ? "none found" : string.Join(", ", beyond.Select(x => $"{x.Name} ({x.Count})"))) + ".";
        }
        if (s.Unreadable.Count > 0) text += $" Location not available: {string.Join(", ", s.Unreadable)}.";
        Summary.Text = text;
    }

    bool TryReadTarget(Snapshot s, out long target)
    {
        double size = s.Clusters * (double)s.BytesPerCluster / GiB;
        target = s.Clusters;
        if (!double.TryParse(TargetSize.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double gb) || !(gb > 0 && gb < size)) return false;
        target = Math.Max(1, (long)(gb * GiB / s.BytesPerCluster));
        return true;
    }

    async void OnMakeRoom(object sender, RoutedEventArgs e)
    {
        await LoadAsync();
        if (_snapshot is not { } s) return;
        if (!TryReadTarget(s, out long target))
        {
            Details.Text = "Enter a target size smaller than the drive first.";
            TargetSize.Focus();
            return;
        }

        char drive = s.Drive;
        SetWorking(true);
        try
        {
            Details.Text = "Planning…";
            var plan = await Task.Run(() => { using var volume = new NtfsVolume(drive); return MakeRoom.Plan(volume, target); });
            string moved = "Nothing needed moving.";
            if (plan.Moves.Count > 0)
            {
                if (!Confirm(plan, s)) { Details.Text = "Cancelled. Nothing was moved."; return; }

                if (!await CheckAsync(drive, "Step 1 of 4: checking the file system before moving anything"))
                {
                    Details.Text = $"Nothing was moved, because the file system check did not pass. Run \"chkdsk {drive}: /scan\" to see why.";
                    return;
                }

                var result = await Task.Run(() =>
                {
                    using var volume = new NtfsVolume(drive, allowMoves: true);
                    return MakeRoom.Run(volume, target, (done, total) =>
                    {
                        var now = Read(drive, volume);
                        Dispatcher.Invoke(() => { _snapshot = now; Render(); Busy.IsIndeterminate = false; Busy.Value = 100.0 * done / total; Details.Text = $"Step 2 of 4: moving piece {done + 1} of {total}"; }, DispatcherPriority.Background);
                    });
                });
                await LoadAsync();

                bool healthy = await CheckAsync(drive, $"Step 3 of 4: moved {result.Moved} pieces, checking the file system again");
                moved = $"Moved {result.Moved} pieces. " + (healthy ? "The file system check found no problems." : $"The file system check did not pass. Run \"chkdsk {drive}: /scan\" before doing anything else.");
                if (result.Problems.Count > 0) moved += $" Some pieces could not be moved: {string.Join("; ", result.Problems)}.";
                if (!healthy) { Details.Text = moved; return; }
            }
            if (plan.Blocked.Count > 0) moved += " " + string.Join(" ", plan.Blocked);

            Busy.IsIndeterminate = true;
            Details.Text = moved + (plan.Moves.Count > 0 ? " Step 4 of 4: asking" : " Asking") + " Windows for the new shrink limit. This usually takes under a minute…";
            var limit = await Task.Run(() => WindowsTools.ReadShrinkLimit(drive));
            double minimum = limit.MinimumBytes / GiB;
            Details.Text = moved + (limit.MinimumBytes <= target * (double)s.BytesPerCluster
                ? $" Windows can now shrink {drive}: to {minimum:F1} GB. Press Shrink to do it."
                : $" Windows can only shrink {drive}: to {minimum:F1} GB{(limit.Blocker is null ? "" : $", because of {limit.Blocker}")}.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException) { Details.Text = ex.Message; }
        finally { SetWorking(false); }
    }

    async void OnShrink(object sender, RoutedEventArgs e)
    {
        await LoadAsync();
        if (_snapshot is not { } s) return;
        if (!TryReadTarget(s, out long target))
        {
            Details.Text = "Enter a target size smaller than the drive first.";
            TargetSize.Focus();
            return;
        }

        char drive = s.Drive;
        long bytes = target * s.BytesPerCluster;
        double current = s.Clusters * (double)s.BytesPerCluster / GiB, wanted = bytes / GiB;
        SetWorking(true);
        try
        {
            var limit = await TimedAsync("Asking Windows for the shrink limit", () => WindowsTools.ReadShrinkLimit(drive));
            if (limit.MinimumBytes > bytes)
            {
                Details.Text = $"Windows can only shrink {drive}: to {limit.MinimumBytes / GiB:F1} GB{(limit.Blocker is null ? "" : $", because of {limit.Blocker}")}. Try Make room, or choose a larger target.";
                return;
            }

            long used = ClusterMap.CountUsed(s.Bitmap, 0, s.Clusters);
            string text = $"Shrink {drive}: from {current:F1} GB to {wanted:F1} GB?\n\n"
                + $"About {wanted - used * (double)s.BytesPerCluster / GiB:F1} GB will stay free on {drive}:, and {current - wanted:F1} GB will become unallocated space.\n\n"
                + "Windows may need to move files first, so this can take a while. Do not turn off the computer. Continue only if you have a backup.";
            if (MessageBox.Show(this, text, Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                Details.Text = "Cancelled. The drive was not changed.";
                return;
            }

            long now = await TimedAsync($"Windows is shrinking {drive}: to {wanted:F1} GB. Do not turn off the computer", () => WindowsTools.Shrink(drive, bytes));
            TargetSize.Clear();
            await LoadAsync();
            Details.Text = $"{drive}: is now {now / GiB:F1} GB. The {current - now / GiB:F1} GB taken from it is unallocated. If you turned off the page file, turn it back on.";
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException) { Details.Text = ex.Message; }
        finally { SetWorking(false); }
    }

    /// <summary>Runs work that reports no progress of its own, showing the time it has taken.</summary>
    async Task<T> TimedAsync<T>(string step, Func<T> work)
    {
        var clock = Stopwatch.StartNew();
        void Show() => Details.Text = $"{step}… ({clock.Elapsed:m\\:ss} so far)";
        Busy.IsIndeterminate = true;
        Show();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Show();
        timer.Start();
        try { return await Task.Run(work); }
        finally { timer.Stop(); }
    }

    async Task<bool> CheckAsync(char drive, string step)
    {
        var clock = Stopwatch.StartNew();
        var expected = CheckTimes.Read(drive);
        void Show()
        {
            var elapsed = clock.Elapsed;
            Busy.IsIndeterminate = expected is null || elapsed >= expected;
            Busy.Value = expected is { } e ? Math.Min(100, 100 * (elapsed / e)) : 0;
            string estimate = expected is not { } total ? "This can take several minutes on a large drive"
                : elapsed < total ? $"About {total - elapsed:m\\:ss} left, based on the last check"
                : "Taking longer than last time, still working";
            Details.Text = $"{step}. {estimate} ({elapsed:m\\:ss} so far)";
        }

        Show();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Show();
        timer.Start();
        try
        {
            bool healthy = await Task.Run(() => WindowsTools.FileSystemIsHealthy(drive));
            if (healthy) CheckTimes.Save(drive, clock.Elapsed);
            return healthy;
        }
        finally { timer.Stop(); }
    }

    bool Confirm(MovePlan plan, Snapshot s)
    {
        var lines = plan.Moves.GroupBy(m => m.Stream).Select(g => $"  {g.Key}: {g.Count()} pieces, {g.Sum(m => m.Count) * (double)s.BytesPerCluster / (1 << 20):F1} MB");
        string text = $"Move these NTFS system pieces to free space below the target on {s.Drive}:?\n\n{string.Join("\n", lines)}\n\n"
            + "This is critical file system data, and this tool is experimental. Continue only if you have a backup.";
        return MessageBox.Show(this, text, Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    void SetWorking(bool working)
    {
        _working = working;
        Controls.IsEnabled = !working;
        Busy.IsIndeterminate = true;
        Busy.Visibility = working ? Visibility.Visible : Visibility.Hidden;
        _clicks++; // drop any owner lookup still running
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_working)
        {
            e.Cancel = true;
            MessageBox.Show(this, "Please wait until the current work has finished.", Title);
        }
        base.OnClosing(e);
    }

    async void OnCellClicked(Cell cell)
    {
        if (_working || _snapshot is not { } s) return;
        string range = $"{cell.Start * (double)s.BytesPerCluster / GiB:F2}–{cell.End * (double)s.BytesPerCluster / GiB:F2} GB, {100.0 * cell.Used / (cell.End - cell.Start):F0}% used";
        var system = s.Streams.Where(x => x.Extents.Any(e => e.Lcn < cell.End && e.End > cell.Start)).Select(x => x.Name).ToList();
        string text = range + (system.Count > 0 ? $". System data: {string.Join(", ", system)}" : "");
        long last = ClusterMap.LastUsed(s.Bitmap, cell.Start, cell.End);
        Details.Text = last < 0 ? text : text + ". Looking up the last file…";
        if (last < 0) return;
        int request = ++_clicks;
        string owner;
        try
        {
            owner = await Task.Run(() => { using var volume = new NtfsVolume(s.Drive); return volume.FindOwner(last); }) ?? "not reported by NTFS";
        }
        catch (Exception ex) when (ex is Win32Exception or ArgumentOutOfRangeException) { owner = ex.Message; }
        if (request == _clicks && ReferenceEquals(s, _snapshot)) Details.Text = $"{text}. Last file in this square: {owner}";
    }

    int _clicks;
    bool _working;
}
