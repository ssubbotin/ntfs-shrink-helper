using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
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
                var streams = volume.ReadSystemStreams(out var unreadable);
                return new Snapshot(name[0], volume.TotalClusters, volume.BytesPerCluster, volume.ReadBitmap(), streams, unreadable);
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

    void Render()
    {
        if (_snapshot is not { } s) return;
        double size = s.Clusters * (double)s.BytesPerCluster / GiB;
        long target = s.Clusters;
        string? problem = null;
        if (!string.IsNullOrWhiteSpace(TargetSize.Text))
        {
            if (double.TryParse(TargetSize.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double gb) && gb > 0 && gb <= size)
                target = (long)(gb * GiB / s.BytesPerCluster);
            else problem = $"Enter a target between 0 and {size:F1} GB. ";
        }

        Map.Show(ClusterMap.Build(s.Bitmap, s.Clusters, s.Streams.SelectMany(x => x.Extents), Map.Capacity), target);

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

    async void OnCellClicked(Cell cell)
    {
        if (_snapshot is not { } s) return;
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
}
