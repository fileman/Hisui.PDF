using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Hisui.Pdf.App.ViewModels;
using Hisui.Pdf.Core.Model;

namespace Hisui.Pdf.App.Views;

/// <summary>Lays the pages of one two-page spread side by side, <see cref="Gap"/> apart and centred on the row's height
/// (<see cref="SpreadLayout.Arrange"/>). Each child is a page already turned and zoomed by its own template.</summary>
public sealed class SpreadPanel : Panel
{
    public static readonly StyledProperty<double> GapProperty = AvaloniaProperty.Register<SpreadPanel, double>(nameof(Gap), 12);

    static SpreadPanel() => AffectsMeasure<SpreadPanel>(GapProperty);

    public double Gap
    {
        get => GetValue(GapProperty);
        set => SetValue(GapProperty, value);
    }

    private (double Width, double Height, IReadOnlyList<SpreadSlot> Slots) Layout() =>
        SpreadLayout.Arrange(Children.Select(c => (c.DesiredSize.Width, c.DesiredSize.Height)).ToList(), Gap);

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(Size.Infinity); // a page has its own (zoomed) size
        var (width, height, _) = Layout();
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (width, _, slots) = Layout();
        var x0 = Math.Max(0, (finalSize.Width - width) / 2); // a wider slot (stretched) keeps the pages centred
        for (var i = 0; i < Children.Count; i++)
            Children[i].Arrange(new Rect(x0 + slots[i].X, slots[i].Y, slots[i].Width, slots[i].Height));
        return finalSize;
    }
}

/// <summary>Item template of the continuous stack: a page, or a two-page row, each followed by the stack's gap. Recycling,
/// like the page template it wraps: a container scrolled back into view reuses the page it built before (with its overlay
/// layers) instead of building a new one, which scrolling depends on.</summary>
public sealed class StackItemTemplate : IRecyclingDataTemplate
{
    // Which inner template built a control: a control is only reused for an item of the same kind.
    private readonly ConditionalWeakTable<Control, IDataTemplate> _builtBy = new();

    public IDataTemplate? Page { get; set; }
    public IDataTemplate? Row { get; set; }
    public double Gap { get; set; } = 12;

    public Control? Build(object? param) => Build(param, null);

    public Control? Build(object? data, Control? existing)
    {
        var template = data is SpreadRow ? Row : Page;
        if (template is null) return null;
        var reuse = existing is not null && _builtBy.TryGetValue(existing, out var builtBy) && ReferenceEquals(builtBy, template) ? existing : null;
        var control = template is IRecyclingDataTemplate recycling ? recycling.Build(data, reuse) : template.Build(data);
        if (control is null || ReferenceEquals(control, reuse)) return control;
        control.Margin = new Thickness(0, 0, 0, Gap);
        _builtBy.AddOrUpdate(control, template);
        return control;
    }

    public bool Match(object? data) => data is PageItemViewModel or SpreadRow;
}
