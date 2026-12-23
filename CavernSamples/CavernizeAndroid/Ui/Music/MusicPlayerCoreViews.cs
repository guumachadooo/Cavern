using Android.Content;
using Android.Graphics;
using Android.Views;

using CavernizeAndroid.Theme;

namespace CavernizeAndroid.Ui.Music;

/// <summary>
/// Clips an Android view to a dynamic rounded rectangle outline matching <paramref name="getCornerPx"/>.
/// </summary>
internal sealed class RoundedSquareOutlineProvider(Func<float> getCornerPx) : ViewOutlineProvider {
    public override void GetOutline(View view, Outline outline) {
        if (view == null || outline == null) {
            return;
        }
        int w = view.Width;
        int h = view.Height;
        if (w <= 0 || h <= 0) {
            return;
        }
        float rad = Math.Clamp(getCornerPx(), 0f, Math.Min(w, h) * 0.5f);
        outline.SetRoundRect(0, 0, w, h, rad);
    }
}

/// <summary>
/// Hardware-accelerated rounded square album artwork view with center-crop BitmapShader rendering,
/// fallback gradient, playing-state scale/elevation bloom, and crisp 1px rim highlight.
/// </summary>
public class RoundedArtworkView : View {
    readonly Paint bgPaint = new(PaintFlags.AntiAlias);
    readonly Paint bmpPaint = new(PaintFlags.AntiAlias | PaintFlags.FilterBitmap);
    readonly Paint rimPaint = new(PaintFlags.AntiAlias);
    readonly Matrix drawMatrix = new();

    Bitmap bitmap;
    Bitmap cachedShaderBitmap;
    BitmapShader cachedBitmapShader;
    Color accentTint = OneUiTheme.Primary;
    bool isPlayingState;
    float elevationDp = 5f;

    public int PreferredSizeDp { get; set; } = 286;
    public float CornerDp { get; set; } = 16f;

    /// <summary>
    /// When true and measured with <see cref="MeasureSpecMode.Exactly"/> width (e.g. 2-column album grid tiles),
    /// expands edge-to-edge to a pixel-perfect 1:1 square matching the container width instead of shrinking flush-left.
    /// </summary>
    public bool FillWidthSquare { get; set; }

    public float ElevationDp {
        get => elevationDp;
        set {
            elevationDp = Math.Max(0f, value);
            Elevation = elevationDp > 0f ? OneUiTheme.Dp(Context, elevationDp) : 0f;
        }
    }

    public RoundedArtworkView(Context ctx) : base(ctx) {
        bgPaint.SetStyle(Paint.Style.Fill);
        rimPaint.SetStyle(Paint.Style.Stroke);
        rimPaint.StrokeWidth = Math.Max(1.5f, OneUiTheme.Dp(ctx, 1.0f));
        rimPaint.Color = Color.Argb(48, 255, 255, 255);
        OutlineProvider = new RoundedSquareOutlineProvider(() => OneUiTheme.Dp(Context, CornerDp));
        ClipToOutline = true;
        Elevation = OneUiTheme.Dp(ctx, elevationDp);
    }

    public void SetArtwork(Bitmap bmp, Color accent) {
        if (!ReferenceEquals(bitmap, bmp)) {
            cachedBitmapShader?.Dispose();
            cachedBitmapShader = null;
            cachedShaderBitmap = null;
        }
        bitmap = bmp;
        accentTint = accent;
        Invalidate();
    }

    public void SetPlaying(bool playing) {
        if (isPlayingState == playing) {
            return;
        }
        isPlayingState = playing;
        float targetScale = playing ? 1.0f : 0.89f;
        float targetElev = OneUiTheme.Dp(Context, playing ? 6f : 3f);
        Animate()
            .ScaleX(targetScale)
            .ScaleY(targetScale)
            .SetDuration(380)
            .SetInterpolator(new Android.Views.Animations.PathInterpolator(0.22f, 1f, 0.36f, 1f))
            .Start();
        Elevation = targetElev;
    }

    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec) {
        MeasureSpecMode wMode = MeasureSpec.GetMode(widthMeasureSpec);
        MeasureSpecMode hMode = MeasureSpec.GetMode(heightMeasureSpec);
        int maxW = MeasureSpec.GetSize(widthMeasureSpec);
        int maxH = MeasureSpec.GetSize(heightMeasureSpec);
        int prefPx = OneUiTheme.Dp(Context, PreferredSizeDp);
        int target;
        if (FillWidthSquare && wMode == MeasureSpecMode.Exactly && maxW > 0) {
            target = maxW;
            if (hMode == MeasureSpecMode.Exactly && maxH > 0) {
                target = Math.Min(target, maxH);
            }
        } else {
            target = prefPx;
            if (wMode != MeasureSpecMode.Unspecified && maxW > 0) {
                target = Math.Min(target, maxW);
            }
            if (hMode != MeasureSpecMode.Unspecified && maxH > 0) {
                target = Math.Min(target, maxH);
            }
        }
        target = Math.Max(OneUiTheme.Dp(Context, 40), target);
        SetMeasuredDimension(target, target);
    }

    protected override void OnDraw(Canvas canvas) {
        base.OnDraw(canvas);
        float w = Width;
        float h = Height;
        if (w <= 0 || h <= 0) {
            return;
        }

        float rad = Math.Clamp(OneUiTheme.Dp(Context, CornerDp), 0f, Math.Min(w, h) * 0.5f);
        RectF rect = new(0f, 0f, w, h);

        // Analytical GPU anti-aliased DrawRoundRect + BitmapShader (eliminates Skia ClipPath polygonal corners)
        bgPaint.SetShader(null);
        bgPaint.Color = Color.Argb(255, 16, 18, 26);
        canvas.DrawRoundRect(rect, rad, rad, bgPaint);

        bool drewBitmap = false;
        try {
            if (bitmap != null && bitmap.Handle != IntPtr.Zero && !bitmap.IsRecycled && bitmap.Width > 0 && bitmap.Height > 0) {
                if (cachedBitmapShader == null || !ReferenceEquals(cachedShaderBitmap, bitmap)) {
                    cachedBitmapShader?.Dispose();
                    cachedBitmapShader = new BitmapShader(bitmap, Shader.TileMode.Clamp!, Shader.TileMode.Clamp!);
                    cachedShaderBitmap = bitmap;
                }
                float bw = bitmap.Width;
                float bh = bitmap.Height;
                float scale = Math.Max(w / bw, h / bh);
                float dx = (w - bw * scale) * 0.5f;
                float dy = (h - bh * scale) * 0.5f;
                drawMatrix.Reset();
                drawMatrix.PostScale(scale, scale);
                drawMatrix.PostTranslate(dx, dy);
                cachedBitmapShader.SetLocalMatrix(drawMatrix);
                bmpPaint.SetShader(cachedBitmapShader);
                canvas.DrawRoundRect(rect, rad, rad, bmpPaint);
                bmpPaint.SetShader(null);
                drewBitmap = true;
            }
        } catch {
            bmpPaint.SetShader(null);
            drewBitmap = false;
        }
        if (!drewBitmap) {
            using LinearGradient grad = new(0f, 0f, w, h,
                [Color.Argb(215, accentTint.R, accentTint.G, accentTint.B).ToArgb(), Color.Rgb(16, 18, 25).ToArgb()],
                [0f, 1f], Shader.TileMode.Clamp!);
            bgPaint.SetShader(grad);
            canvas.DrawRoundRect(rect, rad, rad, bgPaint);
            bgPaint.SetShader(null);
        }

        float halfRim = rimPaint.StrokeWidth * 0.5f;
        canvas.DrawRoundRect(
            new RectF(halfRim, halfRim, w - halfRim, h - halfRim),
            Math.Max(0f, rad - halfRim), Math.Max(0f, rad - halfRim), rimPaint);
    }

    protected override void Dispose(bool disposing) {
        if (disposing) {
            cachedBitmapShader?.Dispose();
            cachedBitmapShader = null;
            cachedShaderBitmap = null;
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// Vector X icon rendered inside search clear buttons.
/// </summary>
public class SearchClearIconView : View {
    readonly Paint strokePaint = new(PaintFlags.AntiAlias) {
        StrokeCap = Paint.Cap.Round
    };

    public SearchClearIconView(Context ctx, Color color) : base(ctx) {
        strokePaint.Color = color;
    }

    protected override void OnDraw(Canvas canvas) {
        base.OnDraw(canvas);
        float w = Width;
        float h = Height;
        if (w <= 0f || h <= 0f) return;
        float pad = Math.Min(w, h) * 0.28f;
        strokePaint.StrokeWidth = Math.Max(1.6f, Math.Min(w, h) * 0.14f);
        canvas.DrawLine(pad, pad, w - pad, h - pad, strokePaint);
        canvas.DrawLine(w - pad, pad, pad, h - pad, strokePaint);
    }
}
