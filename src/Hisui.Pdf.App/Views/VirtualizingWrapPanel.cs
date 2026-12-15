using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Hisui.Pdf.App.Views;

/// <summary>
/// The thumbnail strip's items panel: lays items out like a horizontal <see cref="WrapPanel"/> with a fixed
/// <see cref="ItemWidth"/> (as many columns as fit, each row as tall as its tallest item), but creates containers only for
/// the rows on screen plus half a screen each way. A <see cref="WrapPanel"/> built a container and its template for every
/// page whenever the page list was replaced (open, undo, redo, insert): about 0.4 s on the UI thread for 500 pages.
/// </summary>
/// <remarks>
/// An item without a container is as tall as its <see cref="ItemHeightHint"/> (rounded up to device pixels, as layout
/// rounds it) plus the part every container adds to it (label, padding; a selected one also its border), learned from
/// the containers measured; so rows are exact at any scaling and whatever
/// the mix of page shapes, with no average or most common height that changes as items are measured. Without a hint,
/// the most common measured height stands in. Each measure fixes these values before placing rows, and measure, arrange, extent and the realized range
/// all use them; when the items just measured change them, the rows are placed again in the same measure.
/// Keyboard navigation is <see cref="WrapPanel"/>'s: Left/Right/Next/Previous step one item, Home/End go to the
/// first/last, Up/Down return nothing (the scroll viewer scrolls), other directions stay on the item. Modelled on
/// Avalonia 12's <see cref="VirtualizingStackPanel"/>: recycled containers leave the panel's children and are added back
/// when reused (its RecycleElement / GetRecycledElement do the same), the focused container is kept while scrolled away,
/// ScrollIntoView realizes the item and runs a layout pass.
/// </remarks>
public sealed class VirtualizingWrapPanel : VirtualizingPanel
{
    public static readonly StyledProperty<double> ItemWidthProperty =
        AvaloniaProperty.Register<VirtualizingWrapPanel, double>(nameof(ItemWidth), double.NaN);

    private static readonly AttachedProperty<object?> RecycleKeyProperty =
        AvaloniaProperty.RegisterAttached<VirtualizingWrapPanel, Control, object?>("RecycleKey");

    private static readonly object ItemIsOwnContainer = new();

    private const double DefaultItemHeight = 100;

    static VirtualizingWrapPanel() => AffectsMeasure<VirtualizingWrapPanel>(ItemWidthProperty);

    public VirtualizingWrapPanel() => EffectiveViewportChanged += OnEffectiveViewportChanged;

    /// <summary>Width of every item's slot; NaN: one column as wide as the panel.</summary>
    public double ItemWidth
    {
        get => GetValue(ItemWidthProperty);
        set => SetValue(ItemWidthProperty, value);
    }

    /// <summary>
    /// The part of an item's height that differs from item to item, read from the item itself (NaN: not known): its
    /// container is this (rounded to device pixels as layout rounds it) plus a constant. While the panel is in the
    /// visual tree, items raising <see cref="INotifyPropertyChanged"/> are watched, so a change lays the rows out again.
    /// </summary>
    public Func<object?, double>? ItemHeightHint
    {
        get => _hint;
        set
        {
            _hint = value;
            Rewatch();
            InvalidateMeasure();
        }
    }

    /// <summary>The item property <see cref="ItemHeightHint"/> reads (null: any property may change it); notifications
    /// for other properties are ignored.</summary>
    public string? ItemHeightHintPropertyName { get; set; }

    private readonly record struct Measured(double Height, double Hint, bool Selected)
    {
        public static readonly Measured Unknown = new(double.NaN, double.NaN, false);
    }

    // A watched item: how many times it is in the list, and its hint at the last layout.
    private sealed class Watched
    {
        public int Count;
        public double Hint = double.NaN;
    }

    private Func<object?, double>? _hint;
    private Dictionary<int, Control> _realized = [];
    private readonly List<Measured> _measured = []; // per item index: last measured height and the hint it had then
    private readonly List<double> _hints = []; // per item index: the hint at the last layout
    private readonly List<bool> _selected = []; // per item index: selected at the last layout (a selected item is taller)
    private readonly Dictionary<INotifyPropertyChanged, Watched> _watched = new(ReferenceEqualityComparer.Instance);
    private bool _isAttached, _anyHintMissing;
    private readonly Dictionary<object, Stack<Control>> _recyclePool = [];
    private Control? _focusedElement, _scrollToElement, _realizingElement;
    private int _focusedIndex = -1, _scrollToIndex = -1, _realizingIndex = -1;
    private Rect _viewport;
    private double _realizedTop, _realizedBottom, _slotWidth = double.NaN;
    private double _chrome = double.NaN, _selectedChrome = double.NaN, _estimate = DefaultItemHeight; // fixed per layout
    private double _layoutScale = double.NaN; // device pixels per unit at the last layout; NaN: no layout rounding
    private int _columns = 1;
    private bool _isInLayout;
    private IScrollAnchorProvider? _scrollAnchorProvider;

    // ── Layout ───────────────────────────────────────────────────────────────

    protected override Size MeasureOverride(Size availableSize)
    {
        var items = Items;
        var count = items.Count;
        SyncLengths(count);
        if (count == 0)
        {
            RecycleRealizedWhere(_ => true);
            _realizedTop = _realizedBottom = 0;
            return default;
        }

        _isInLayout = true;
        try
        {
            ReleaseFocusedElementIfIdle(); // focus went elsewhere since it was kept
            var scale = UseLayoutRounding ? LayoutHelper.GetLayoutScale(this) : double.NaN;
            if (!Same(scale, _layoutScale))
            {
                // Heights measured at another scaling were rounded to other device pixels.
                _layoutScale = scale;
                for (var i = 0; i < _measured.Count; i++) _measured[i] = Measured.Unknown;
            }
            RefreshHints(items);
            _slotWidth = !double.IsNaN(ItemWidth) && ItemWidth > 0 ? ItemWidth : availableSize.Width;
            _columns = ColumnCount(availableSize.Width, _slotWidth, count);
            var childSize = new Size(_slotWidth, availableSize.Height);

            // Rows are placed with one set of learned values. Items measured for the first time can change them, and
            // with them where every row above the viewport lies: then the rows are placed again, at most twice more.
            // The most common height only places items without a hint (or before any unselected container was measured, so
            // with no chrome yet), so only then does a change in it count.
            (_chrome, _selectedChrome, _estimate) = Learn();
            for (var pass = 0; ; pass++)
            {
                PlaceRows(items, count, childSize);
                var (chrome, selectedChrome, estimate) = Learn();
                if (pass == 2 || Same(chrome, _chrome) && Same(selectedChrome, _selectedChrome) &&
                    (!_anyHintMissing && !double.IsNaN(chrome) || Same(estimate, _estimate))) break;
                (_chrome, _selectedChrome, _estimate) = (chrome, selectedChrome, estimate);
            }
            _focusedElement?.Measure(childSize);
            _scrollToElement?.Measure(childSize);

            var width = double.IsInfinity(_slotWidth)
                ? _realized.Values.Max(c => c.DesiredSize.Width)
                : Math.Min(count, _columns) * _slotWidth;
            return new Size(width, TotalHeight(count));
        }
        finally
        {
            _isInLayout = false;
        }
    }

    // Realizes the rows from half a viewport above it to half a viewport below (before the first viewport report, the
    // top of the list) and recycles the rest.
    private void PlaceRows(IReadOnlyList<object?> items, int count, Size childSize)
    {
        var rows = (count + _columns - 1) / _columns;
        var buffer = _viewport.Height / 2;
        var bandTop = Math.Max(0, _viewport.Top - buffer);
        var bandBottom = _viewport.Bottom + buffer;

        var row = 0;
        var top = 0.0;
        while (row < rows - 1 && top + RowHeight(row) <= bandTop)
        {
            top += RowHeight(row);
            row++;
        }
        var firstIndex = row * _columns;
        RecycleRealizedWhere(i => i < firstIndex); // before realizing, so their containers can be reused

        var realized = new Dictionary<int, Control>();
        var y = top;
        do
        {
            var start = row * _columns;
            var end = Math.Min(start + _columns, count);
            var height = 0.0;
            for (var i = start; i < end; i++)
            {
                var container = Realize(items, i);
                // Its item's hint or selection changed since it was measured: that invalidated only the parts of its
                // template that show them (the thumbnail box, the selection border), not the container, whose measure
                // would give its old height; a height recorded so stays wrong once the container is recycled.
                var last = _measured[i];
                if (!Same(last.Hint, _hints[i]) || last.Selected != _selected[i]) LayoutHelper.InvalidateSelfAndChildrenMeasure(container);
                _realizingIndex = i;
                _realizingElement = container;
                container.Measure(childSize);
                _realizingIndex = -1;
                _realizingElement = null;
                _measured[i] = new Measured(container.DesiredSize.Height, _hints[i], _selected[i]);
                realized[i] = container;
                height = Math.Max(height, container.DesiredSize.Height);
            }
            y += height;
            row++;
        }
        while (row < rows && y < bandBottom);

        foreach (var (index, container) in _realized) RecycleElement(container, index); // realized before, now off screen
        _realized = realized;
        _realizedTop = top;
        _realizedBottom = y;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var count = Items.Count;
        if (count == 0) return finalSize;
        _isInLayout = true;
        try
        {
            var slot = double.IsInfinity(_slotWidth) || double.IsNaN(_slotWidth) ? finalSize.Width : _slotWidth;
            var last = Math.Max(_realized.Count == 0 ? 0 : _realized.Keys.Max(), Math.Max(_focusedIndex, _scrollToIndex));
            var tops = RowTops(Math.Min(last, count - 1) / _columns, count);
            foreach (var (index, container) in _realized)
            {
                var rect = SlotRect(index, slot, tops, count);
                container.Arrange(rect);
                if (container.IsVisible && _viewport.Intersects(rect))
                {
                    try { _scrollAnchorProvider?.RegisterAnchorCandidate(container); }
                    catch (InvalidOperationException) { } // not under the scroll anchor provider (as VirtualizingStackPanel)
                }
            }
            if (_focusedElement is { } focused && _focusedIndex >= 0) focused.Arrange(SlotRect(_focusedIndex, slot, tops, count));
            if (_scrollToElement is { } scrollTo && _scrollToIndex >= 0) scrollTo.Arrange(SlotRect(_scrollToIndex, slot, tops, count));
            return finalSize;
        }
        finally
        {
            _isInLayout = false;
        }
    }

    // As many slots as fit the width (WrapPanel's test, layout rounding included), at least one.
    private static int ColumnCount(double width, double slot, int count)
    {
        if (double.IsNaN(slot) || double.IsInfinity(slot) || slot <= 0) return 1;
        if (double.IsInfinity(width)) return Math.Max(1, count);
        var columns = 1;
        while (columns < count && (columns + 1) * slot - width <= LayoutHelper.LayoutEpsilon) columns++;
        return columns;
    }

    private void SyncLengths(int count)
    {
        if (_measured.Count > count) _measured.RemoveRange(count, _measured.Count - count);
        while (_measured.Count < count) _measured.Add(Measured.Unknown);
        if (_hints.Count > count) _hints.RemoveRange(count, _hints.Count - count);
        while (_hints.Count < count) _hints.Add(double.NaN);
        if (_selected.Count > count) _selected.RemoveRange(count, _selected.Count - count);
        while (_selected.Count < count) _selected.Add(false);
    }

    // What the layout reads from the items and the selection, read once per layout. Each watched item keeps the hint
    // read here, so a change notification compares against it without looking the item up in the list.
    private void RefreshHints(IReadOnlyList<object?> items)
    {
        var selection = (ItemsControl as ListBox)?.Selection;
        var watched = _watched.Count > 0;
        _anyHintMissing = _hint is null;
        for (var i = 0; i < _hints.Count; i++)
        {
            var item = items[i];
            var hint = _hint?.Invoke(item) ?? double.NaN;
            _hints[i] = hint;
            _selected[i] = selection?.IsSelected(i) ?? false;
            if (double.IsNaN(hint)) _anyHintMissing = true;
            if (watched && item is INotifyPropertyChanged notifying && _watched.TryGetValue(notifying, out var watch)) watch.Hint = hint;
        }
    }

    private static bool Same(double a, double b) => double.IsNaN(a) ? double.IsNaN(b) : Math.Abs(a - b) < 0.01;

    // A hint as layout rounding makes it: the container's box is rounded up to whole device pixels, so at a fractional
    // scaling a container adds a different fraction to each hint, but always the same amount to the rounded hint.
    private double Rounded(double hint) =>
        double.IsNaN(_layoutScale) || double.IsNaN(hint) ? hint : LayoutHelper.RoundLayoutValueUp(hint, _layoutScale);

    // From the measured items: what a container adds to its item's rounded hint (selected or not), and (for items
    // without a hint) the most common height. Ties go to the larger value; with nothing measured, the values in use stay.
    // Values within 0.01 count as one; the first one measured stands for them (exact, so no rounding error adds up).
    private (double Chrome, double SelectedChrome, double Estimate) Learn()
    {
        var chrome = new Dictionary<double, (int Count, double Value)>();
        var selectedChrome = new Dictionary<double, (int Count, double Value)>();
        var heights = new Dictionary<double, (int Count, double Value)>();
        foreach (var m in _measured)
        {
            if (double.IsNaN(m.Height)) continue;
            Add(heights, m.Height);
            if (!double.IsNaN(m.Hint)) Add(m.Selected ? selectedChrome : chrome, m.Height - Rounded(m.Hint));
        }
        return (MostCommon(chrome) ?? _chrome, MostCommon(selectedChrome) ?? _selectedChrome, MostCommon(heights) ?? _estimate);

        static void Add(Dictionary<double, (int Count, double Value)> counts, double value)
        {
            var key = Math.Round(value, 2);
            counts[key] = counts.TryGetValue(key, out var seen) ? (seen.Count + 1, seen.Value) : (1, value);
        }

        static double? MostCommon(Dictionary<double, (int Count, double Value)> counts)
        {
            if (counts.Count == 0) return null;
            var (best, bestCount) = (0.0, 0);
            foreach (var (_, (n, value)) in counts)
                if (n > bestCount || n == bestCount && value > best) (best, bestCount) = (value, n);
            return best;
        }
    }

    // Its measured height while its hint and selection are unchanged, else rounded hint plus chrome, else the most
    // common height.
    private double ItemHeight(int index)
    {
        if (index >= _measured.Count) return _estimate;
        var measured = _measured[index];
        var hint = _hints[index];
        var selected = _selected[index];
        if (!double.IsNaN(measured.Height) && Same(measured.Hint, hint) && measured.Selected == selected) return measured.Height;
        var chrome = selected && !double.IsNaN(_selectedChrome) ? _selectedChrome : _chrome;
        if (!double.IsNaN(hint) && !double.IsNaN(chrome)) return Rounded(hint) + chrome;
        return _estimate;
    }

    private double RowHeight(int row)
    {
        var start = row * _columns;
        var end = Math.Min(start + _columns, _measured.Count);
        var height = 0.0;
        for (var i = start; i < end; i++) height = Math.Max(height, ItemHeight(i));
        return height;
    }

    private double TotalHeight(int count)
    {
        var rows = (count + _columns - 1) / _columns;
        var total = 0.0;
        for (var r = 0; r < rows; r++) total += RowHeight(r);
        return total;
    }

    // Tops of rows 0..lastRow+1.
    private double[] RowTops(int lastRow, int count)
    {
        var rows = (count + _columns - 1) / _columns;
        var tops = new double[Math.Max(0, lastRow) + 2];
        for (var r = 0; r + 1 < tops.Length; r++) tops[r + 1] = tops[r] + (r < rows ? RowHeight(r) : 0);
        return tops;
    }

    private Rect SlotRect(int index, double slot, double[] tops, int count)
    {
        var row = index / _columns;
        var top = row + 1 < tops.Length ? tops[row] : RowTops(row, count)[row];
        return new Rect(index % _columns * slot, top, slot, RowHeight(row));
    }

    // ── Item hints ───────────────────────────────────────────────────────────

    // Items are watched only while there is a hint and the panel is in the visual tree (a closed or hidden document's
    // items hold no handler of it); each item once, however many times it is in the list.
    private bool Watching => _hint is not null && _isAttached;

    private void Rewatch()
    {
        UnwatchAll();
        if (!Watching) return;
        foreach (var item in Items) Watch(item);
    }

    private void Watch(object? item)
    {
        if (item is not INotifyPropertyChanged notifying) return;
        if (_watched.TryGetValue(notifying, out var watch))
        {
            watch.Count++;
            return;
        }
        _watched.Add(notifying, new Watched { Count = 1 });
        notifying.PropertyChanged += OnItemPropertyChanged;
    }

    private void Unwatch(object? item)
    {
        if (item is not INotifyPropertyChanged notifying || !_watched.TryGetValue(notifying, out var watch)) return;
        if (--watch.Count > 0) return;
        _watched.Remove(notifying);
        notifying.PropertyChanged -= OnItemPropertyChanged;
    }

    private void UnwatchAll()
    {
        foreach (var notifying in _watched.Keys) notifying.PropertyChanged -= OnItemPropertyChanged;
        _watched.Clear();
    }

    // The items added to or removed from the list since: O(items changed); a reset watches the new list.
    private void WatchChanges(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
    {
        if (!Watching) return;
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Move:
                return;
            case NotifyCollectionChangedAction.Reset:
                UnwatchAll();
                foreach (var item in items) Watch(item);
                return;
        }
        if (e.OldItems is { } removed)
            foreach (var item in removed) Unwatch(item);
        if (e.NewItems is { } added)
            foreach (var item in added) Watch(item);
    }

    // An item's hint changed since the last layout (a thumbnail arrived, a page turned): lay the rows out again. O(1) per
    // notification: a bulk update of every page (a zoom step, thumbnails dropped) costs O(pages) here, and only the first
    // change invalidates; until the layout runs, the rest find the measure already invalid.
    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ItemHeightHintPropertyName is { } name && !string.IsNullOrEmpty(e.PropertyName) && e.PropertyName != name) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnItemPropertyChanged(sender, e));
            return;
        }
        if (!IsMeasureValid || _hint is not { } hint) return; // the pending layout reads every hint again
        if (sender is INotifyPropertyChanged item && _watched.TryGetValue(item, out var watch) && !Same(watch.Hint, hint(item)))
            InvalidateMeasure();
    }

    private void OnEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        var viewport = e.EffectiveViewport.Intersect(new Rect(Bounds.Size));
        var heightChanged = Math.Abs(viewport.Height - _viewport.Height) > 0.5;
        _viewport = viewport;
        // Lay out again when the viewport leaves the rows laid out (or grows): realize the rows it reaches.
        if (heightChanged || viewport.Top < _realizedTop - 0.5 || viewport.Bottom > _realizedBottom + 0.5) InvalidateMeasure();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _scrollAnchorProvider = this.FindAncestorOfType<IScrollAnchorProvider>();
        _isAttached = true;
        Rewatch(); // their hints are read again by the layout that attaching brings (the visual parent change invalidates)
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _scrollAnchorProvider = null;
        _isAttached = false;
        UnwatchAll();
    }

    // ── Containers ───────────────────────────────────────────────────────────

    private Control Realize(IReadOnlyList<object?> items, int index)
    {
        if (_realized.Remove(index, out var realized)) return realized;
        if (_focusedIndex == index && _focusedElement is { } focused)
        {
            (_focusedElement, _focusedIndex) = (null, -1);
            return focused;
        }
        if (_scrollToIndex == index && _scrollToElement is { } scrollTo)
        {
            (_scrollToElement, _scrollToIndex) = (null, -1);
            return scrollTo;
        }
        var item = items[index];
        var generator = ItemContainerGenerator!;
        if (!generator.NeedsContainer(item, index, out var recycleKey))
        {
            var own = (Control)item!;
            if (!own.IsSet(RecycleKeyProperty))
            {
                generator.PrepareItemContainer(own, own, index);
                AddInternalChild(own);
                own.SetValue(RecycleKeyProperty, ItemIsOwnContainer);
                generator.ItemContainerPrepared(own, item, index);
            }
            own.SetCurrentValue(IsVisibleProperty, true);
            return own;
        }
        if (recycleKey is not null && _recyclePool.TryGetValue(recycleKey, out var pool) && pool.Count > 0)
        {
            var recycled = pool.Pop();
            recycled.SetCurrentValue(IsVisibleProperty, true);
            generator.PrepareItemContainer(recycled, item, index);
            AddInternalChild(recycled);
            generator.ItemContainerPrepared(recycled, item, index);
            return recycled;
        }
        var container = generator.CreateContainer(item, index, recycleKey);
        container.SetValue(RecycleKeyProperty, recycleKey);
        generator.PrepareItemContainer(container, item, index);
        AddInternalChild(container);
        generator.ItemContainerPrepared(container, item, index);
        return container;
    }

    private void RecycleRealizedWhere(Func<int, bool> predicate)
    {
        foreach (var index in _realized.Keys.Where(predicate).ToList())
        {
            _realized.Remove(index, out var container);
            RecycleElement(container!, index);
        }
    }

    // The container that has keyboard focus, or gets it back when the list is tabbed into.
    private bool HoldsFocus(Control element) =>
        element.IsKeyboardFocusWithin ||
        ItemsControl is { } owner && ReferenceEquals(KeyboardNavigation.GetTabOnceActiveElement(owner), element);

    // Scrolled out of the realized rows. The container holding the focus stays (as in VirtualizingStackPanel), so focus
    // and keyboard navigation survive a scroll away from it, as when every container existed.
    private void RecycleElement(Control element, int index)
    {
        _scrollAnchorProvider?.UnregisterAnchorCandidate(element);
        var key = element.GetValue(RecycleKeyProperty);
        if (key is null)
        {
            ItemContainerGenerator!.ClearItemContainer(element);
            RemoveInternalChild(element);
            return;
        }
        if (key == ItemIsOwnContainer)
        {
            element.SetCurrentValue(IsVisibleProperty, false);
            return;
        }
        // One container is kept: the one with keyboard focus rather than the list's tab-in item.
        if (HoldsFocus(element) && _focusedElement is not { IsKeyboardFocusWithin: true })
        {
            var replaced = _focusedElement;
            (_focusedElement, _focusedIndex) = (element, index);
            if (replaced is not null && !ReferenceEquals(replaced, element)) RecycleElementOnItemRemoved(replaced);
            return;
        }
        ItemContainerGenerator!.ClearItemContainer(element);
        Pool(key, element);
        element.SetCurrentValue(IsVisibleProperty, false);
        RemoveInternalChild(element);
    }

    // Its item left the list (or it was kept for the focus and no longer is): back to the pool, whatever the focus.
    private void RecycleElementOnItemRemoved(Control element)
    {
        _scrollAnchorProvider?.UnregisterAnchorCandidate(element);
        var key = element.GetValue(RecycleKeyProperty);
        if (key is null || key == ItemIsOwnContainer)
        {
            if (key is null) ItemContainerGenerator!.ClearItemContainer(element);
            RemoveInternalChild(element);
            return;
        }
        ItemContainerGenerator!.ClearItemContainer(element);
        Pool(key, element);
        element.SetCurrentValue(IsVisibleProperty, false);
        RemoveInternalChild(element);
    }

    private void Pool(object key, Control element)
    {
        if (!_recyclePool.TryGetValue(key, out var pool)) _recyclePool[key] = pool = new Stack<Control>();
        pool.Push(element);
    }

    private void RecycleFocusedElement()
    {
        if (_focusedElement is { } focused) RecycleElementOnItemRemoved(focused);
        (_focusedElement, _focusedIndex) = (null, -1);
    }

    private void RecycleScrollToElement()
    {
        if (_scrollToElement is { } scrollTo) RecycleElementOnItemRemoved(scrollTo);
        (_scrollToElement, _scrollToIndex) = (null, -1);
    }

    protected override void OnItemsControlChanged(ItemsControl? oldValue)
    {
        base.OnItemsControlChanged(oldValue);
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnItemsControlPropertyChanged;
            if (oldValue is ListBox oldList) oldList.SelectionChanged -= OnSelectionChanged;
        }
        if (ItemsControl is { } owner)
        {
            owner.PropertyChanged += OnItemsControlPropertyChanged;
            if (owner is ListBox list) list.SelectionChanged += OnSelectionChanged;
        }
        Rewatch(); // the new owner's items
        _realized.Clear();
        _measured.Clear();
        _hints.Clear();
        _selected.Clear();
        _recyclePool.Clear();
        (_focusedElement, _focusedIndex, _scrollToElement, _scrollToIndex) = (null, -1, null, -1);
    }

    // A selected item is taller (its border): items selected or deselected without a container change the rows too.
    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, ItemsControl)) InvalidateMeasure();
    }

    // The list's tab-in item moved on from the container kept off screen: unless it still has the focus, it can go back
    // to the pool (a selection set from code moves the tab-in item but not the focus).
    private void OnItemsControlPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == KeyboardNavigation.TabOnceActiveElementProperty &&
            ReferenceEquals(e.GetOldValue<IInputElement?>(), _focusedElement))
            ReleaseFocusedElementIfIdle();
    }

    private void ReleaseFocusedElementIfIdle()
    {
        if (_focusedElement is not { } focused || HoldsFocus(focused)) return;
        var index = _focusedIndex;
        (_focusedElement, _focusedIndex) = (null, -1);
        RecycleElement(focused, index);
    }

    protected override void OnItemsChanged(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
    {
        InvalidateMeasure();
        WatchChanges(items, e);
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add when e.NewItems is { } added:
                Inserted(e.NewStartingIndex, added.Count, Enumerable.Repeat(Measured.Unknown, added.Count));
                break;
            case NotifyCollectionChangedAction.Remove when e.OldItems is { } removed:
                Removed(e.OldStartingIndex, removed.Count);
                break;
            case NotifyCollectionChangedAction.Replace when e.OldItems is { } replaced && e.OldStartingIndex >= 0:
                Removed(e.OldStartingIndex, replaced.Count);
                Inserted(e.OldStartingIndex, replaced.Count, Enumerable.Repeat(Measured.Unknown, replaced.Count));
                break;
            case NotifyCollectionChangedAction.Move when e.OldItems is { } moved && e.OldStartingIndex >= 0:
                // As the non-virtualizing panels do: the moved items get new containers (VirtualizingStackPanel too).
                var measured = _measured.Skip(e.OldStartingIndex).Take(moved.Count).ToList();
                Removed(e.OldStartingIndex, moved.Count);
                Inserted(e.NewStartingIndex, moved.Count, measured);
                break;
            default: // Reset (a new page list): every container goes. Without hints, the heights stay as guesses by place.
                RecycleRealizedOnItemRemoved(_ => true);
                RecycleFocusedElement();
                RecycleScrollToElement();
                if (_hint is not null) _measured.Clear();
                SyncLengths(items.Count);
                break;
        }
    }

    private void Inserted(int start, int count, IEnumerable<Measured> measured)
    {
        if (start < 0 || count == 0) return;
        _measured.InsertRange(Math.Min(start, _measured.Count), measured);
        _hints.InsertRange(Math.Min(start, _hints.Count), Enumerable.Repeat(double.NaN, count));
        _selected.InsertRange(Math.Min(start, _selected.Count), Enumerable.Repeat(false, count));
        Reindex(i => i >= start ? i + count : i);
        if (_focusedElement is not null && _focusedIndex >= start) MoveIndex(_focusedElement, ref _focusedIndex, _focusedIndex + count);
        if (_scrollToElement is not null && _scrollToIndex >= start) _scrollToIndex += count;
    }

    private void Removed(int start, int count)
    {
        if (start < 0 || count == 0) return;
        if (start < _measured.Count) _measured.RemoveRange(start, Math.Min(count, _measured.Count - start));
        if (start < _hints.Count) _hints.RemoveRange(start, Math.Min(count, _hints.Count - start));
        if (start < _selected.Count) _selected.RemoveRange(start, Math.Min(count, _selected.Count - start));
        RecycleRealizedOnItemRemoved(i => i >= start && i < start + count);
        Reindex(i => i >= start + count ? i - count : i);
        if (_focusedElement is not null)
        {
            if (_focusedIndex >= start && _focusedIndex < start + count) RecycleFocusedElement();
            else if (_focusedIndex >= start + count) MoveIndex(_focusedElement, ref _focusedIndex, _focusedIndex - count);
        }
        if (_scrollToElement is not null)
        {
            if (_scrollToIndex >= start && _scrollToIndex < start + count) RecycleScrollToElement();
            else if (_scrollToIndex >= start + count) _scrollToIndex -= count;
        }
    }

    private void RecycleRealizedOnItemRemoved(Func<int, bool> predicate)
    {
        foreach (var index in _realized.Keys.Where(predicate).ToList())
        {
            _realized.Remove(index, out var container);
            RecycleElementOnItemRemoved(container!);
        }
    }

    private void Reindex(Func<int, int> map)
    {
        if (_realized.Count == 0) return;
        var next = new Dictionary<int, Control>(_realized.Count);
        foreach (var (index, container) in _realized)
        {
            var moved = map(index);
            next[moved] = container;
            if (moved != index) ItemContainerGenerator!.ItemContainerIndexChanged(container, index, moved);
        }
        _realized = next;
    }

    private void MoveIndex(Control element, ref int index, int moved)
    {
        var old = index;
        index = moved;
        ItemContainerGenerator!.ItemContainerIndexChanged(element, old, moved);
    }

    // ── VirtualizingPanel ────────────────────────────────────────────────────

    protected override Control? ContainerFromIndex(int index)
    {
        if (index < 0 || index >= Items.Count) return null;
        if (_scrollToIndex == index) return _scrollToElement;
        if (_focusedIndex == index) return _focusedElement;
        if (_realizingIndex == index) return _realizingElement;
        if (_realized.TryGetValue(index, out var container)) return container;
        return Items[index] is Control own && own.GetValue(RecycleKeyProperty) == ItemIsOwnContainer ? own : null;
    }

    protected override int IndexFromContainer(Control container)
    {
        if (ReferenceEquals(container, _scrollToElement)) return _scrollToIndex;
        if (ReferenceEquals(container, _focusedElement)) return _focusedIndex;
        if (ReferenceEquals(container, _realizingElement)) return _realizingIndex;
        foreach (var (index, realized) in _realized)
            if (ReferenceEquals(realized, container)) return index;
        return -1;
    }

    protected override IEnumerable<Control>? GetRealizedContainers() =>
        _realized.OrderBy(p => p.Key).Select(p => p.Value).ToList();

    /// <summary>Realizes the item's container where the layout puts it and scrolls it into view (as
    /// <see cref="VirtualizingStackPanel"/>: two layout passes, the second with the item's real position).</summary>
    protected override Control? ScrollIntoView(int index)
    {
        var items = Items;
        if (_isInLayout || index < 0 || index >= items.Count || !IsEffectivelyVisible) return null;
        if (_realized.TryGetValue(index, out var realized))
        {
            realized.BringIntoView();
            return realized;
        }
        if (TopLevel.GetTopLevel(this) is null) return null; // not in a window: no layout to run

        SyncLengths(items.Count);
        // With a valid measure, the values of the last layout still hold (a hint, selection or list change invalidates
        // it) and stay as arrange uses them; else the layout run below reads them again anyway: read them now, so the
        // item is placed where that layout will put it.
        if (!IsMeasureValid) RefreshHints(items);
        var element = Realize(items, index);
        var slot = !double.IsNaN(ItemWidth) && ItemWidth > 0 ? ItemWidth : Bounds.Width;
        element.Measure(new Size(slot, double.PositiveInfinity));
        _measured[index] = new Measured(element.DesiredSize.Height, _hints[index], _selected[index]);
        // Placed with the values of the last layout, as the layout pass below places the rows around it.
        element.Arrange(SlotRect(index, slot, RowTops(index / Math.Max(1, _columns), items.Count), items.Count));
        (_scrollToElement, _scrollToIndex) = (element, index);

        element.BringIntoView();
        UpdateLayout(); // realizes the rows at the new offset; the element is taken over when it is among them
        element.BringIntoView();

        if (ReferenceEquals(_scrollToElement, element))
        {
            // Not taken over (the estimate missed): it stays out of the realized rows.
            (_scrollToElement, _scrollToIndex) = (null, -1);
            RecycleElement(element, index);
            return ContainerFromIndex(index);
        }
        return element;
    }

    /// <summary><see cref="WrapPanel"/>'s keyboard navigation over every item, realized or not.</summary>
    protected override IInputElement? GetControl(NavigationDirection direction, IInputElement? from, bool wrap)
    {
        var count = Items.Count;
        if (count == 0) return null;
        var index = from is Control control ? IndexFromContainer(control) : -1;
        switch (direction)
        {
            case NavigationDirection.First: index = 0; break;
            case NavigationDirection.Last: index = count - 1; break;
            case NavigationDirection.Next or NavigationDirection.Right: index++; break;
            case NavigationDirection.Previous or NavigationDirection.Left: index--; break;
            case NavigationDirection.Up or NavigationDirection.Down: return null;
        }
        if (index < 0 || index >= count) return null;
        return ContainerFromIndex(index) ?? ScrollIntoView(index); // an item off screen gets its container first
    }
}
