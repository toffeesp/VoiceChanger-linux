using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using VoiceChanger.Audio;

namespace VoiceChanger.Linux;

/// <summary>
/// Pitch-contour plot with masculine / androgynous / feminine reference bands.
/// Shows the original voice (grey) and the processed voice (pink) on a
/// logarithmic frequency axis, so a semitone is the same height everywhere.
/// </summary>
public sealed class PitchGraph : Control
{
    const double MinHz = 60.0;
    const double MaxHz = 420.0;
    const double LeftPad = 40.0;
    const double RightPad = 86.0;

    static readonly IBrush Background = new SolidColorBrush(Color.FromRgb(0x13, 0x13, 0x1C));
    static readonly IBrush MascBand = new SolidColorBrush(Color.FromArgb(0x26, 0x4F, 0x8F, 0xFF));
    static readonly IBrush AndroBand = new SolidColorBrush(Color.FromArgb(0x26, 0xA8, 0x7C, 0xFF));
    static readonly IBrush FemBand = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0x6E, 0xB4));
    static readonly IBrush MascText = new SolidColorBrush(Color.FromRgb(0x7F, 0xA8, 0xFF));
    static readonly IBrush AndroText = new SolidColorBrush(Color.FromRgb(0xB9, 0x9C, 0xFF));
    static readonly IBrush FemText = new SolidColorBrush(Color.FromRgb(0xFF, 0x8F, 0xC6));
    static readonly IBrush AxisText = new SolidColorBrush(Color.FromRgb(0x7A, 0x7A, 0x92));

    static readonly IPen GridPen = new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), 1);
    static readonly IPen InputPen = new Pen(new SolidColorBrush(Color.FromRgb(0x9B, 0x9B, 0xB1)), 1.6,
        lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    static readonly IPen OutputPen = new Pen(new SolidColorBrush(Color.FromRgb(0xFF, 0x7E, 0xC0)), 2.2,
        lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    static readonly IPen PlayheadPen = new Pen(new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF)), 1.2);

    // This control is not a TemplatedControl, so it has no FontFamily property of
    // its own; use the same family the window asks for.
    static readonly FontFamily PlotFont = new("Inter");

    float[]? _input;
    float[]? _output;
    double _playhead = -1;
    string _placeholder = "Record, open a file or turn on Monitor to see your pitch here.";

    /// <summary>Replaces the plotted contours (one F0 value per frame, 0 = unvoiced).</summary>
    public void SetData(float[]? input, float[]? output, double playhead = -1)
    {
        _input = input;
        _output = output;
        _playhead = playhead;
        InvalidateVisual();
    }

    public string Placeholder
    {
        get => _placeholder;
        set { _placeholder = value; InvalidateVisual(); }
    }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w < LeftPad + RightPad + 20 || h < 30) return;

        context.DrawRectangle(Background, null, new RoundedRect(new Rect(0, 0, w, h), 10));

        double plotW = w - LeftPad - RightPad;
        double top = 8, bottom = h - 8;
        double Y(double hz) =>
            bottom - (Math.Log(Math.Clamp(hz, MinHz, MaxHz) / MinHz) / Math.Log(MaxHz / MinHz)) * (bottom - top);

        double yAndro = Y(PitchStats.AndrogynousFromHz);
        double yFem = Y(PitchStats.FeminineFromHz);
        context.DrawRectangle(FemBand, null, new Rect(LeftPad, top, plotW, yFem - top));
        context.DrawRectangle(AndroBand, null, new Rect(LeftPad, yFem, plotW, yAndro - yFem));
        context.DrawRectangle(MascBand, null, new Rect(LeftPad, yAndro, plotW, bottom - yAndro));

        var text = new Typeface(PlotFont, FontStyle.Normal, FontWeight.Normal);
        var bold = new Typeface(PlotFont, FontStyle.Normal, FontWeight.SemiBold);
        FormattedText Text(string s, IBrush b, double size = 10.5, bool strong = false) =>
            new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                strong ? bold : text, size, b);

        foreach (double g in new[] { 80.0, 100.0, 150.0, 200.0, 250.0, 300.0, 400.0 })
        {
            double y = Y(g);
            context.DrawLine(GridPen, new Point(LeftPad, y), new Point(LeftPad + plotW, y));
            var t = Text(g.ToString("0"), AxisText, 10);
            context.DrawText(t, new Point(LeftPad - 6 - t.Width, y - t.Height / 2));
        }

        void Label(string s, IBrush b, double y0, double y1)
        {
            var t = Text(s, b, 10.5, strong: true);
            double y = (y0 + y1) / 2 - t.Height / 2;
            context.DrawText(t, new Point(LeftPad + plotW + 10, y));
        }

        Label("feminine", FemText, top, yFem);
        Label("androgynous", AndroText, yFem, yAndro);
        Label("masculine", MascText, yAndro, bottom);

        bool hasIn = HasVoiced(_input), hasOut = HasVoiced(_output);
        if (!hasIn && !hasOut)
        {
            var t = Text(_placeholder, AxisText, 12);
            context.DrawText(t, new Point(LeftPad + (plotW - t.Width) / 2, (top + bottom - t.Height) / 2));
            return;
        }

        int frames = Math.Max(_input?.Length ?? 0, _output?.Length ?? 0);
        using (context.PushClip(new Rect(LeftPad, top, plotW, bottom - top)))
        {
            if (hasIn) DrawContour(context, _input!, frames, InputPen, plotW, Y);
            if (hasOut) DrawContour(context, _output!, frames, OutputPen, plotW, Y);
            if (_playhead >= 0)
            {
                double x = LeftPad + Math.Clamp(_playhead, 0, 1) * plotW;
                context.DrawLine(PlayheadPen, new Point(x, top), new Point(x, bottom));
            }
        }
    }

    static void DrawContour(DrawingContext context, float[] f0, int frames, IPen pen,
                            double plotW, Func<double, double> y)
    {
        if (frames < 2) return;
        double dx = plotW / (frames - 1);
        int offset = frames - f0.Length; // right-align shorter series

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            bool open = false;
            for (int i = 0; i < f0.Length; i++)
            {
                float v = f0[i];
                if (v <= 0f) { open = false; continue; }
                var p = new Point(LeftPad + (i + offset) * dx, y(v));
                if (!open)
                {
                    ctx.BeginFigure(p, false);
                    // A lone voiced frame still deserves a visible dot.
                    ctx.LineTo(new Point(p.X + 0.5, p.Y));
                    open = true;
                }
                else ctx.LineTo(p);
            }
        }

        context.DrawGeometry(null, pen, geometry);
    }

    static bool HasVoiced(float[]? f0)
    {
        if (f0 == null) return false;
        foreach (float v in f0) if (v > 0f) return true;
        return false;
    }
}
