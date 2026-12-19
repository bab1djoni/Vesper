using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Vesper;

// The shared ScrollViewer also contains the hero, filters and local shelves.
// Preserve its pixel offset and materialize only the rows around its viewport.
public sealed class PosterPanel : VirtualizingPanel
{
    public double TileWidth { get; set; }
    public double TileHeight { get; set; }
    private double WidthPerItem => TileWidth > 0 ? TileWidth : (Window.GetWindow(this) as MainWindow)?.CardWidth ?? 200;
    private ScrollViewer? scroll;
    private double pitch, top = double.NaN;
    private int columns, first;

    public PosterPanel()
    {
        Loaded += (_, _) =>
        {
            if (scroll != null) return;
            for (DependencyObject? p = this; p != null; p = VisualTreeHelper.GetParent(p))
            {
                if (p is not ScrollViewer viewer) continue;
                scroll = viewer;
                viewer.ScrollChanged += ViewportChanged;
                LayoutUpdated += UpdateViewport;
                break;
            }
            InvalidateMeasure();
        };
        Unloaded += (_, _) =>
        {
            if (scroll != null) scroll.ScrollChanged -= ViewportChanged;
            LayoutUpdated -= UpdateViewport;
            scroll = null;
        };
    }

    private void ViewportChanged(object sender, ScrollChangedEventArgs e) => UpdateViewport(sender, e);
    private void UpdateViewport(object? sender, EventArgs e)
    {
        if (scroll == null || !IsVisible || !scroll.IsAncestorOf(this)) return;
        var y = -TranslatePoint(new Point(), scroll).Y;
        if (!double.IsNaN(top) && Math.Abs(top - y) < pitch * .5) return;
        top = y;
        InvalidateMeasure();
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs e)
    {
        base.OnItemsChanged(sender, e);
        if (e.ItemUICount > 0 && e.Position.Index >= 0)
            RemoveInternalChildRange(e.Position.Index, e.ItemUICount);
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size size)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        if (owner == null || owner.Items.Count == 0) return default;
        var width = WidthPerItem;
        var available = double.IsFinite(size.Width) ? size.Width : width;
        columns = Math.Max(1, (int)(available / width));
        pitch = TileHeight > 0 ? TileHeight : Math.Round((width - 18) * 1.5) + 104;
        var count = owner.Items.Count;
        var start = double.IsNaN(top) ? 0 : Math.Max(0, top);
        var height = Math.Max(600, scroll?.ViewportHeight ?? 0);
        first = Math.Min((count-1)/columns, Math.Max(0, (int)(start / pitch) - 2)) * columns;
        var end = Math.Min(count, ((int)Math.Ceiling((start + height) / pitch) + 3) * columns);
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        for (int i = children.Count - 1; i >= 0; i--)
        {
            var pos = new GeneratorPosition(i, 0);
            var index = generator.IndexFromGeneratorPosition(pos);
            if (index >= first && index < end) continue;
            generator.Remove(pos, 1);
            RemoveInternalChildRange(i, 1);
        }
        var from = generator.GeneratorPositionFromIndex(first);
        using (generator.StartAt(from, GeneratorDirection.Forward, true))
        {
            for (int i = first; i < end; i++)
            {
                var child = (UIElement)generator.GenerateNext(out var created);
                if (created)
                {
                    if (i - first == children.Count) AddInternalChild(child);
                    else InsertInternalChild(i - first, child);
                    generator.PrepareItemContainer(child);
                }
                child.Measure(new Size(width, pitch));
            }
        }
        return new Size(available, Math.Ceiling((double)count / columns) * pitch);
    }

    protected override Size ArrangeOverride(Size size)
    {
        if (columns == 0) return size;
        var width = WidthPerItem;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            int index = first + i;
            InternalChildren[i].Arrange(new Rect(index % columns * width, index / columns * pitch, width, pitch));
        }
        return size;
    }
}
