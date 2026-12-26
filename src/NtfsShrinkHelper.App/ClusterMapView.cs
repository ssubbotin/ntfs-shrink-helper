using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using NtfsShrinkHelper.Core;

namespace NtfsShrinkHelper.App;

/// <summary>Draws cells as rows of squares, with a marker at the target size.</summary>
public sealed class ClusterMapView : FrameworkElement
{
    public const int Pitch = 11;
    static readonly Brush Background = Frozen(0x1E, 0x1E, 0x1E);
    static readonly Pen TargetPen = new(Frozen(0xFF, 0xFF, 0xFF), 2);
    static readonly Pen SelectedPen = new(Frozen(0xFF, 0xEB, 0x3B), 2);

    Cell[] _cells = [];
    long _target = long.MaxValue;
    int _selected = -1;

    public event Action<Cell>? CellClicked;

    public static Brush BrushFor(CellKind kind) => kind switch
    {
        CellKind.Free => FreeBrush,
        CellKind.Partial => PartialBrush,
        CellKind.Used => UsedBrush,
        _ => SystemBrush,
    };

    static readonly Brush FreeBrush = Frozen(0x4A, 0x4A, 0x4A), PartialBrush = Frozen(0x7F, 0xB2, 0xE5),
        UsedBrush = Frozen(0x2F, 0x6F, 0xB5), SystemBrush = Frozen(0xF2, 0x8C, 0x28);

    int Columns => Math.Max(1, (int)(ActualWidth / Pitch));
    public int Capacity => Columns * Math.Max(1, (int)(ActualHeight / Pitch));

    public void Show(Cell[] cells, long targetCluster)
    {
        _cells = cells;
        _target = targetCluster;
        _selected = -1;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Background, null, new Rect(RenderSize));
        int columns = Columns;
        for (int i = 0; i < _cells.Length; i++)
        {
            double x = i % columns * Pitch, y = i / columns * Pitch;
            dc.DrawRectangle(BrushFor(_cells[i].Kind), i == _selected ? SelectedPen : null, new Rect(x + 1, y + 1, Pitch - 2, Pitch - 2));
            if (_cells[i].Start < _target && _target <= _cells[i].End)
            {
                // Step line: everything after it is beyond the target size.
                double right = x + Pitch, bottom = y + Pitch, width = columns * Pitch;
                dc.DrawLine(TargetPen, new Point(right, y), new Point(right, bottom));
                dc.DrawLine(TargetPen, new Point(0, bottom), new Point(right, bottom));
                dc.DrawLine(TargetPen, new Point(right, y), new Point(width, y));
            }
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);
        int column = (int)(p.X / Pitch), index = (int)(p.Y / Pitch) * Columns + column;
        if (column >= Columns || index >= _cells.Length) return;
        _selected = index;
        InvalidateVisual();
        CellClicked?.Invoke(_cells[index]);
    }

    static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
