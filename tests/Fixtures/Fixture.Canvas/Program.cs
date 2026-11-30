using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;
using Fixture.Shared;

namespace Fixture.Canvas;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        FixtureOptions options = FixtureOptions.Parse(args, "Fixture.Canvas");
        Win32SharedInterop.ApplyProcessDpiMode(options.DpiMode);

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        EventLogWriter eventLogger = new(options.EventsFile);
        using WinFormsLifecycleHost host = new(
            options,
            eventLogger,
            h => new CanvasFixtureForm(h),
            form => ((CanvasFixtureForm)form).BuildCanvasReadyPayload(options));
        return host.Run();
    }
}

internal sealed class CanvasFixtureForm : Form
{
    private const string PrimaryLine = "确定  提交  后台测试  PhantomWin  26100";
    private const string SecondaryLine = "取消  设置  中文识别验证";

    private readonly WinFormsLifecycleHost _host;
    private readonly Font _textFont;
    private readonly Font _countFont;
    private int _clickCount;
    private ReadySize _lastClientSize = new(0, 0);
    private List<(string Name, Rectangle Rect)> _lastMarkers = [];
    private List<(string Text, Rectangle Rect)> _lastTexts = [];

    public CanvasFixtureForm(WinFormsLifecycleHost host)
    {
        _host = host;
        _host.ConfigureInitialGeometry(this);

        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer,
            true);
        DoubleBuffered = true;
        BackColor = Color.White;

        _textFont = new Font("Microsoft YaHei UI", 22f, FontStyle.Regular, GraphicsUnit.Pixel);
        _countFont = new Font("Microsoft YaHei UI", 20f, FontStyle.Regular, GraphicsUnit.Pixel);
    }

    protected override bool ShowWithoutActivation => true;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _host.HandleShown(this);
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        _clickCount++;
        Invalidate();
        Update();
        _host.TriggerPrimaryInvoke();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);

        Graphics g = e.Graphics;
        g.PageUnit = GraphicsUnit.Pixel;
        g.SmoothingMode = SmoothingMode.None;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        g.Clear(Color.White);

        CaptureMeasuredLayout(g, ClientSize);

        DrawMarker(g, _lastMarkers[0].Rect, Color.FromArgb(220, 38, 38));
        DrawMarker(g, _lastMarkers[1].Rect, Color.FromArgb(37, 99, 235));

        using SolidBrush textBrush = new(Color.FromArgb(17, 17, 17));
        DrawMeasuredLine(g, _lastTexts[0].Text, _textFont, textBrush, _lastTexts[0].Rect);
        DrawMeasuredLine(g, _lastTexts[1].Text, _textFont, textBrush, _lastTexts[1].Rect);
        DrawMeasuredLine(g, _lastTexts[2].Text, _countFont, textBrush, _lastTexts[2].Rect);
    }

    private void CaptureMeasuredLayout(Graphics g, Size clientSize)
    {
        int cw = Math.Max(200, clientSize.Width);
        int ch = Math.Max(200, clientSize.Height);

        Rectangle topLeftMarker = new(16, 16, 48, 48);
        Rectangle bottomRightMarker = new(Math.Max(100, cw - 64), Math.Max(100, ch - 64), 48, 48);

        List<(string Text, Rectangle Rect)> measuredTexts =
        [
            MeasureLine(g, PrimaryLine, _textFont, 32, 100),
            MeasureLine(g, SecondaryLine, _textFont, 32, 166),
            MeasureLine(g, $"count:{_clickCount}", _countFont, 32, 232)
        ];

        _lastClientSize = new ReadySize(clientSize.Width, clientSize.Height);
        _lastMarkers =
        [
            ("topLeft", topLeftMarker),
            ("bottomRight", bottomRightMarker)
        ];
        _lastTexts = measuredTexts;
    }

    private static void DrawMarker(Graphics g, Rectangle rect, Color borderColor)
    {
        using SolidBrush fill = new(Color.FromArgb(245, 247, 250));
        using Pen outerPen = new(borderColor, 3f);
        using Pen crossPen = new(Color.Black, 2f);

        g.FillRectangle(fill, rect);
        g.DrawRectangle(outerPen, rect);

        int cx = rect.X + (rect.Width / 2);
        int cy = rect.Y + (rect.Height / 2);
        g.DrawLine(crossPen, cx - 10, cy, cx + 10, cy);
        g.DrawLine(crossPen, cx, cy - 10, cx, cy + 10);
    }

    private static (string Text, Rectangle Rect) MeasureLine(Graphics g, string text, Font font, int x, int y)
    {
        SizeF size = g.MeasureString(text, font, new PointF(x, y), StringFormat.GenericTypographic);
        Rectangle rect = new(
            x,
            y,
            Math.Max(1, (int)Math.Ceiling(size.Width)),
            Math.Max(1, (int)Math.Ceiling(size.Height)));
        return (text, rect);
    }

    private static void DrawMeasuredLine(Graphics g, string text, Font font, Brush brush, Rectangle rect)
    {
        g.DrawString(text, font, brush, new PointF(rect.X, rect.Y), StringFormat.GenericTypographic);
    }

    internal ReadyPayload BuildCanvasReadyPayload(FixtureOptions options)
    {
        if (_lastMarkers.Count == 0)
        {
            using Graphics g = CreateGraphics();
            g.PageUnit = GraphicsUnit.Pixel;
            Size effectiveClient = ClientSize.Width > 0 && ClientSize.Height > 0
                ? ClientSize
                : new Size(Math.Max(200, options.Bounds.Width - 16), Math.Max(200, options.Bounds.Height - 39));
            CaptureMeasuredLayout(g, effectiveClient);
        }

        ReadyPayload basePayload = Win32SharedInterop.BuildReadyPayload(Handle, Text, options);
        int ox = basePayload.ClientOrigin.X;
        int oy = basePayload.ClientOrigin.Y;

        List<CanvasTargetMarker> markers = new(_lastMarkers.Count);
        foreach ((string name, Rectangle rect) in _lastMarkers)
        {
            ReadyRect clientRect = new(rect.X, rect.Y, rect.Width, rect.Height);
            ReadyRect screenRect = new(ox + rect.X, oy + rect.Y, rect.Width, rect.Height);
            markers.Add(new CanvasTargetMarker(name, clientRect, screenRect));
        }

        List<CanvasExpectedText> texts = new(_lastTexts.Count);
        foreach ((string text, Rectangle rect) in _lastTexts)
        {
            ReadyRect clientRect = new(rect.X, rect.Y, rect.Width, rect.Height);
            ReadyRect screenRect = new(ox + rect.X, oy + rect.Y, rect.Width, rect.Height);
            texts.Add(new CanvasExpectedText(text, clientRect, screenRect));
        }

        return basePayload with
        {
            ClientSize = _lastClientSize,
            Markers = markers,
            ExpectedTexts = texts
        };
    }

    protected override void WndProc(ref Message m)
    {
        _host.HandleWndProc(this, ref m);
        base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _textFont.Dispose();
            _countFont.Dispose();
        }

        base.Dispose(disposing);
    }
}
