using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Hisui.Pdf.App.ViewModels;

namespace Hisui.Pdf.App.Views;

/// <summary>Search matches on one page of the continuous or two-page view (the single-page view has its own highlight
/// layer). <see cref="Marks"/> are normalized over the control, before the on-screen turn, like the render beneath.</summary>
public sealed class SearchMarkLayer : Control
{
    public static readonly StyledProperty<IReadOnlyList<SearchMark>?> MarksProperty =
        AvaloniaProperty.Register<SearchMarkLayer, IReadOnlyList<SearchMark>?>(nameof(Marks));

    private static readonly IBrush MatchFill = new ImmutableSolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xD5, 0x4A));
    private static readonly IBrush CurrentFill = new ImmutableSolidColorBrush(Color.FromArgb(0x82, 0xFF, 0x9F, 0x1A));
    private static readonly IPen CurrentEdge = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(0xFF, 0xE8, 0x6A, 0x00)), 1.5);

    static SearchMarkLayer()
    {
        AffectsRender<SearchMarkLayer>(MarksProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<SearchMarkLayer>(false);
    }

    public IReadOnlyList<SearchMark>? Marks
    {
        get => GetValue(MarksProperty);
        set => SetValue(MarksProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        if (Marks is not { Count: > 0 } marks) return;
        var (w, h) = (Bounds.Width, Bounds.Height);
        foreach (var mark in marks)
        {
            var r = new Rect(mark.Box.Left * w, mark.Box.Top * h, Math.Max(0, mark.Box.Width * w), Math.Max(0, mark.Box.Height * h));
            context.DrawRectangle(mark.IsCurrent ? CurrentFill : MatchFill, mark.IsCurrent ? CurrentEdge : null, r, 1.5, 1.5);
        }
    }
}
