using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace JeekMusic.UI;

/// <summary>Scalable record sleeve for library headers and the first-run screen.</summary>
public sealed class RecordSleeve : Control
{
    static IBrush Gradient(params string[] colors) => Gradient(colors.Select(Color.Parse).ToArray());

    internal static IBrush Gradient(params Color[] colors)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.65, RelativeUnit.Relative)
        };
        for (int i = 0; i < colors.Length; i++)
            brush.GradientStops.Add(new GradientStop(colors[i], (double)i / (colors.Length - 1)));
        return brush.ToImmutable();
    }

    public static readonly StyledProperty<string?> TrackTitleProperty =
        AvaloniaProperty.Register<RecordSleeve, string?>(nameof(TrackTitle));

    public string? TrackTitle
    {
        get => GetValue(TrackTitleProperty);
        set => SetValue(TrackTitleProperty, value);
    }

    public static readonly StyledProperty<IBrush?> FieldProperty = AvaloniaProperty.Register<RecordSleeve, IBrush?>(nameof(Field));
    public static readonly StyledProperty<IBrush?> LabelProperty = AvaloniaProperty.Register<RecordSleeve, IBrush?>(nameof(Label));
    public IBrush? Field { get => GetValue(FieldProperty); set => SetValue(FieldProperty, value); }
    public IBrush? Label { get => GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    static RecordSleeve() => AffectsRender<RecordSleeve>(TrackTitleProperty, FieldProperty, LabelProperty);

    static readonly IBrush[] Labels = new[] { "#16826D", "#9787DE", "#EC9465", "#549DCC", "#D57491" }
        .Select(color => new ImmutableSolidColorBrush(Color.Parse(color))).ToArray();

    static readonly IBrush _field = Gradient("#0B302F", "#10534B", "#16826D");
    static readonly IBrush _vinyl = Gradient("#060F19", "#34555B", "#07191F", "#08171E", "#315157", "#07171C");
    static readonly IBrush _label = Gradient("#ACFADF", "#5DDAB4");
    static readonly ImmutablePen _groove = new(0x38C4FFF3, .75);
    static readonly ImmutablePen _orbit = new(0x40B3FFE2, 1);
    static readonly ImmutablePen _rim = new(0x8ED4EAE0, 1.5);

    public override void Render(DrawingContext context)
    {
        var size = Bounds.Size;
        if (TrackTitle is { } title)
        {
            // Stable across sessions and recycled rows. Fewer grooves at thumbnail scale.
            int hash = 0;
            foreach (var c in title) hash = unchecked(hash * 31 + c);
            var color = Labels[(hash & int.MaxValue) % Labels.Length];
            var hub = new Point(size.Width / 2, size.Height / 2);
            var r = Math.Min(size.Width, size.Height) * .42;
            context.FillRectangle(color, new Rect(size));
            context.DrawEllipse(_vinyl, null, hub, r, r);
            for (var i = 4; i < 10; i += 2)
                context.DrawEllipse(null, _groove, hub, r * i / 10, r * i / 10);
            context.DrawEllipse(color, null, hub, r * .32, r * .32);
            context.DrawEllipse(Brushes.White, null, hub, 1, 1);
            return;
        }
        context.FillRectangle(Field ?? _field, new Rect(size));
        // A narrow song pane needs the whole width for controls. On the welcome
        // screen the artwork has its own row, so centre the disc instead.
        bool standalone = Classes.Contains("standalone");
        if (!standalone && size.Width < 530) return;
        var radius = size.Height * (standalone ? .44 : .84);
        var center = new Point(standalone ? size.Width / 2 : size.Width - 1.65 * radius, size.Height * .5);
        using var clip = context.PushClip(new Rect(size));
        for (int i = 1; i <= 9; i++)
        {
            var r = radius * (1 + .09 * i + .01 * i * i);
            context.DrawEllipse(null, _orbit, center, r, r);
        }
        context.DrawEllipse(_vinyl, _rim, center, radius, radius);
        for (int i = 9; i <= 23; i++)
        {
            var r = radius * i / 24;
            context.DrawEllipse(null, _groove, center, r, r);
        }
        context.DrawEllipse(Label ?? _label, null, center, radius * .32, radius * .32);
        context.DrawEllipse(null, _orbit, center, radius * .25, radius * .25);
        context.DrawEllipse(_vinyl, _rim, center, radius * .055, radius * .055);
    }
}
