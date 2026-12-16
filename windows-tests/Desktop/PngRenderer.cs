using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Vesper.DesktopSmoke;

internal sealed record PngStats(
    string Path,
    int Width,
    int Height,
    long Bytes,
    int Colors,
    double LumaStd,
    double TransparentPct,
    int LumaMin,
    int LumaMax,
    bool Blank,
    double EdgeTransparentPct);

/// <summary>Geometry of the actually visible client area of a WPF window (1 DIP == 1 bitmap pixel at 96 DPI).</summary>
internal sealed record ClientArea(
    double DipWidth,
    double DipHeight,
    int PixelWidth,
    int PixelHeight,
    string Source,
    double DpiScaleX,
    double DpiScaleY,
    double RootWidth,
    double RootHeight,
    double HwndDipWidth,
    double HwndDipHeight)
{
    public string Describe() =>
        $"source={Source} client_dip={DipWidth:0.##}x{DipHeight:0.##} bitmap={PixelWidth}x{PixelHeight} " +
        $"content_root={RootWidth:0.##}x{RootHeight:0.##} hwnd_client_dip={HwndDipWidth:0.##}x{HwndDipHeight:0.##} " +
        $"dpi_scale={DpiScaleX:0.##}x{DpiScaleY:0.##}";
}

/// <summary>
/// Renders the visible client area of a live WPF Window through RenderTargetBitmap and writes a PNG
/// at 1:1 DIP pixels: VisualBrush.Viewbox is pinned to the actual client rect (no stretching/cropping).
/// </summary>
internal static class PngRenderer
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

    public static ClientArea GetClientArea(Window window)
    {
        FrameworkElement? root = null;
        try { root = window.Content as FrameworkElement; } catch { }
        double rootWidth = root?.ActualWidth ?? 0;
        double rootHeight = root?.ActualHeight ?? 0;

        DpiScale dpi = new(1, 1);
        try { dpi = VisualTreeHelper.GetDpi(window); } catch { }
        double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        double hwndDipWidth = 0;
        double hwndDipHeight = 0;
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero && GetClientRect(hwnd, out var rect))
            {
                double pxWidth = rect.Right - rect.Left;
                double pxHeight = rect.Bottom - rect.Top;
                if (pxWidth > 0.5 && pxHeight > 0.5)
                {
                    hwndDipWidth = pxWidth / scaleX;
                    hwndDipHeight = pxHeight / scaleY;
                }
            }
        }
        catch
        {
            // fall back to WPF layout sizes below
        }

        // The visible client area in WPF visual coordinates (DIPs). content-root is always DIPs and
        // follows WPF layout; the HWND client rect catches OS clamping and is converted with the
        // window's DPI scale. Using the smaller positive value stays correct even if the DPI scale
        // reported for an off-screen window is stale.
        double dipWidth;
        double dipHeight;
        string source;
        bool hasRoot = rootWidth > 0.5 && rootHeight > 0.5;
        bool hasHwnd = hwndDipWidth > 0.5 && hwndDipHeight > 0.5;
        if (hasRoot && hasHwnd)
        {
            dipWidth = Math.Min(rootWidth, hwndDipWidth);
            dipHeight = Math.Min(rootHeight, hwndDipHeight);
            source = dipWidth < rootWidth - 0.01 || dipHeight < rootHeight - 0.01
                ? "min(content-root,hwnd-client)"
                : "content-root=hwnd-client";
        }
        else if (hasRoot)
        {
            dipWidth = rootWidth;
            dipHeight = rootHeight;
            source = "content-root";
        }
        else if (hasHwnd)
        {
            dipWidth = hwndDipWidth;
            dipHeight = hwndDipHeight;
            source = "GetClientRect";
        }
        else
        {
            dipWidth = Math.Max(1, window.ActualWidth);
            dipHeight = Math.Max(1, window.ActualHeight);
            source = "window-actual";
        }

        int pixelWidth = Math.Max(1, (int)Math.Ceiling(dipWidth - 1e-4));
        int pixelHeight = Math.Max(1, (int)Math.Ceiling(dipHeight - 1e-4));

        return new ClientArea(
            dipWidth,
            dipHeight,
            pixelWidth,
            pixelHeight,
            source,
            scaleX,
            scaleY,
            rootWidth,
            rootHeight,
            hwndDipWidth,
            hwndDipHeight);
    }

    public static PngStats RenderWindow(Window window, string path, out ClientArea area)
    {
        window.UpdateLayout();
        // Drain any pending layout/render work before measuring the client area.
        var idle = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => idle.Continue = false));
        Dispatcher.PushFrame(idle);

        area = GetClientArea(window);
        double viewWidth = area.DipWidth;
        double viewHeight = area.DipHeight;
        int pixelWidth = area.PixelWidth;
        int pixelHeight = area.PixelHeight;

        // Viewbox is an explicit absolute rectangle of the visible client area in the Window's visual
        // coordinates (origin is the top-left of the client area, non-client chrome is not part of the visual).
        // Viewbox == viewport in DIPs, so content is mapped 1:1; Ceil() only covers a sub-pixel remainder.
        var brush = new VisualBrush(window)
        {
            ViewboxUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, viewWidth, viewHeight),
            Stretch = Stretch.Fill,
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top,
        };

        var drawing = new DrawingVisual();
        using (var dc = drawing.RenderOpen())
        {
            dc.DrawRectangle(brush, null, new Rect(0, 0, pixelWidth, pixelHeight));
        }

        var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        bitmap.Freeze();

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            encoder.Save(stream);
        }

        return Analyze(bitmap, path);
    }

    private static PngStats Analyze(BitmapSource bitmap, string path)
    {
        int width = bitmap.PixelWidth;
        int height = bitmap.PixelHeight;
        int stride = width * 4;
        var pixels = new byte[stride * height];
        bitmap.CopyPixels(pixels, stride, 0);

        var colors = new HashSet<int>();
        long transparent = 0;
        long edgeTotal = 0;
        long edgeTransparent = 0;
        double sum = 0;
        double sumSq = 0;
        double min = 255;
        double max = 0;
        long counted = 0;

        for (int y = 0; y < height; y++)
        {
            int row = y * stride;
            bool edgeRow = y == 0 || y == height - 1;
            for (int x = 0; x < width; x++)
            {
                int i = row + x * 4;
                byte b = pixels[i];
                byte g = pixels[i + 1];
                byte r = pixels[i + 2];
                byte a = pixels[i + 3];

                bool edge = edgeRow || x == 0 || x == width - 1;
                if (edge)
                {
                    edgeTotal++;
                    if (a < 250)
                        edgeTransparent++;
                }

                if (a < 250)
                    transparent++;

                colors.Add(((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4));

                double luma = 0.299 * r + 0.587 * g + 0.114 * b;
                if (a < 250)
                    luma *= a / 255.0;
                if (luma < min)
                    min = luma;
                if (luma > max)
                    max = luma;
                sum += luma;
                sumSq += luma * luma;
                counted++;
            }
        }

        long total = (long)width * height;
        double mean = counted > 0 ? sum / counted : 0;
        double variance = counted > 0 ? Math.Max(0, sumSq / counted - mean * mean) : 0;
        double std = Math.Sqrt(variance);
        double transparentPct = total > 0 ? transparent * 100.0 / total : 0;
        double edgeTransparentPct = edgeTotal > 0 ? edgeTransparent * 100.0 / edgeTotal : 0;
        bool blank = colors.Count < 16 || std < 3.0 || transparentPct > 50.0;
        long bytes = new FileInfo(path).Length;

        return new PngStats(
            path,
            width,
            height,
            bytes,
            colors.Count,
            Math.Round(std, 2),
            Math.Round(transparentPct, 2),
            (int)min,
            (int)max,
            blank,
            Math.Round(edgeTransparentPct, 2));
    }
}
