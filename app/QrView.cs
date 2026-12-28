using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using QRCoder;

namespace PhoneDots;

/// <summary>A QR code. Always dark on white whatever the theme, so every phone can read it.</summary>
public sealed class QrView : Control
{
    private const int Quiet = 3; // empty modules around it
    private bool[,]? _modules;

    public void Show(string text)
    {
        using var data = QRCodeGenerator.GenerateQrCode(text, QRCodeGenerator.ECCLevel.M);
        int size = data.ModuleMatrix.Count - 8; // the library adds a border of 4 modules
        _modules = new bool[size, size];
        for (int y = 0; y < size; y++) for (int x = 0; x < size; x++) _modules[x, y] = data.ModuleMatrix[y + 4][x + 4];
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        double corner = Math.Min(Skin.Look.Corners * 0.45, 14);
        context.DrawRectangle(Brushes.White, null, new RoundedRect(new Rect(Bounds.Size), corner));
        if (_modules == null) return;
        int n = _modules.GetLength(0);
        double cell = Bounds.Width / (n + 2 * Quiet);
        var shape = new StreamGeometry();
        using (var g = shape.Open())
        {
            g.SetFillRule(FillRule.NonZero); // the rows overlap a little, which must not cancel out
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    if (!_modules[x, y]) continue;
                    int end = x;
                    while (end + 1 < n && _modules[end + 1, y]) end++; // neighbours in one piece, so no seams show
                    double left = (x + Quiet) * cell, top = (y + Quiet) * cell, right = (end + 1 + Quiet) * cell, bottom = top + cell + 0.3;
                    g.BeginFigure(new Point(left, top), true);
                    g.LineTo(new Point(right, top));
                    g.LineTo(new Point(right, bottom));
                    g.LineTo(new Point(left, bottom));
                    g.EndFigure(true);
                    x = end;
                }
        }
        context.DrawGeometry(Brushes.Black, null, shape);
    }
}
