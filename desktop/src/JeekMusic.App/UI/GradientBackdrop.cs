using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace JeekMusic.UI;

internal sealed record GradientField(Color Start, Color Middle, Color End, float Stop,
    float EndX, float EndY, Color Glow = default);

// Quantize only once. A separate 8-bit glow layer would have just 43 alpha
// levels across most of the library, even with a smooth underlying gradient.
internal sealed class GradientBackdrop : Decorator
{
    public static readonly StyledProperty<GradientField?> FieldProperty =
        AvaloniaProperty.Register<GradientBackdrop, GradientField?>(nameof(Field));
    public GradientField? Field { get => GetValue(FieldProperty); set => SetValue(FieldProperty, value); }
    internal Visual? GlowTarget { get; set; }

    static GradientBackdrop() => AffectsRender<GradientBackdrop>(FieldProperty);

    public GradientBackdrop() => RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.MediumQuality);

    internal const int MaxBitmapWidth = 512;

    WriteableBitmap? _bitmap;
    (GradientField Field, PixelSize Pixels, Size Size, Rect Glow) _key;

    internal bool HasBitmap => _bitmap is not null;

    internal static PixelSize TargetPixelSize(Size logicalSize)
    {
        if (logicalSize.Width <= 0 || logicalSize.Height <= 0) return default;
        var width = logicalSize.Width * 0.25;
        var height = logicalSize.Height * 0.25;
        if (width > MaxBitmapWidth)
        {
            var ratio = MaxBitmapWidth / width;
            width = MaxBitmapWidth;
            height *= ratio;
        }
        return new PixelSize(Math.Max(1, (int)Math.Round(width)), Math.Max(1, (int)Math.Round(height)));
    }

    internal void ReleaseBitmap()
    {
        _bitmap?.Dispose();
        _bitmap = null;
        _key = default;
    }

    Rect GlowBounds => GlowTarget is { } target && target.TranslatePoint(default, this) is { } origin
        ? new Rect(origin, target.Bounds.Size) : default;

    // Overflow text needs an opaque, representative colour without the dither.
    internal Color Sample(Point point)
    {
        if (Field is not { } field) return Colors.Transparent;
        var rgb = new Sampler(field, Bounds.Size, GlowBounds).At((float)point.X, (float)point.Y);
        return Color.FromRgb((byte)(rgb.X + .5f), (byte)(rgb.Y + .5f), (byte)(rgb.Z + .5f));
    }

    public override void Render(DrawingContext context)
    {
        if (Field is not { } field) return;
        var size = Bounds.Size;
        var pixels = TargetPixelSize(size);
        if (pixels.Width <= 0 || pixels.Height <= 0) return;
        var glow = GlowBounds;
        if (_bitmap == null || _key != (field, pixels, size, glow))
        {
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(pixels, new Avalonia.Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using var buffer = _bitmap.Lock();
            new Sampler(field, size, glow).Fill(buffer, size);
            _key = (field, pixels, size, glow);
        }
        context.DrawImage(_bitmap, new Rect(size));
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ReleaseBitmap();
        base.OnDetachedFromVisualTree(e);
    }

    readonly struct Sampler
    {
        readonly Vector3 _start, _middle, _end, _accent;
        readonly float _stop, _dx, _dy, _cx, _cy, _rx, _ry, _alpha;

        public Sampler(GradientField field, Size size, Rect glow)
        {
            static Vector3 Rgb(Color c) => new(c.R, c.G, c.B);
            _start = Rgb(field.Start);
            _middle = Rgb(field.Middle);
            _end = Rgb(field.End);
            _stop = field.Stop;
            var axis = new Vector2((float)size.Width * field.EndX, (float)size.Height * field.EndY);
            axis /= axis.LengthSquared();
            (_dx, _dy) = (axis.X, axis.Y);
            _accent = Rgb(field.Glow);
            if (glow.Width > 0 && glow.Height > 0)
            {
                _cx = (float)(glow.Left + .9 * glow.Width);
                _cy = (float)glow.Bottom;
                _rx = 1 / (float)(.76 * glow.Width);
                _ry = 1 / (float)(.78 * glow.Height);
                _alpha = field.Glow.A / 255f;
            }
        }

        public Vector3 At(float x, float y)
        {
            var t = MathF.Min(1, x * _dx + y * _dy);
            var rgb = t < _stop ? Vector3.Lerp(_start, _middle, t / _stop)
                : Vector3.Lerp(_middle, _end, (t - _stop) / (1 - _stop));
            if (_alpha == 0 || y > _cy) return rgb;
            var u = (x - _cx) * _rx;
            var v = (y - _cy) * _ry;
            var distance = MathF.Sqrt(u * u + v * v);
            return distance >= 1 ? rgb : Vector3.Lerp(rgb, _accent, _alpha * (1 - distance));
        }

        public unsafe void Fill(ILockedFramebuffer buffer, Size size)
        {
            var width = buffer.Size.Width;
            var height = buffer.Size.Height;
            var sx = (float)(size.Width / width);
            var sy = (float)(size.Height / height);
            var address = buffer.Address;
            var stride = buffer.RowBytes;
            var sampler = this;
            // Bound resize work on large displays. Each worker owns whole rows
            // and completes before we release the framebuffer lock.
            var chunks = Math.Clamp(width * height / 250_000, 1, 6);
            if (chunks == 1) FillRows(0);
            else Parallel.For(0, chunks, FillRows);

            void FillRows(int chunk)
            {
                for (var y = chunk * height / chunks; y < (chunk + 1) * height / chunks; y++)
                {
                    var row = (uint*)((byte*)address + y * stride);
                    for (var x = 0; x < width; x++)
                    {
                        var rgb = sampler.At((x + .5f) * sx, (y + .5f) * sy);
                        // Fixed interleaved gradient noise. Share one threshold across
                        // channels so neutral colours stay neutral, within one RGB step.
                        static float Fract(float v) => v - MathF.Floor(v);
                        var noise = Fract(52.9829189f * Fract(.06711056f * x + .00583715f * y));
                        rgb = Vector3.Min(rgb + new Vector3(noise), new Vector3(255));
                        row[x] = 0xff000000u | (uint)rgb.X << 16 | (uint)rgb.Y << 8 | (uint)rgb.Z;
                    }
                }
            }
        }
    }
}
