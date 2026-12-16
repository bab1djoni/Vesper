using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using ShapePath = System.Windows.Shapes.Path;
using System.Windows.Threading;

namespace Vesper;

/// <summary>Загрузка и кэширование постеров и кадров. Поддерживаются только HTTP/HTTPS.</summary>
internal static class PosterImageLoader
{
    private const long MaxImageBytes = 14L * 1024 * 1024;
    private const int SmallCacheLimit = 220;
    private const int LargeCacheLimit = 10;

    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly SemaphoreSlim Gate = new(4, 4);
    private static readonly object MemoryGate = new();
    private static readonly Dictionary<string, BitmapImage> SmallCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, BitmapImage> LargeCache = new(StringComparer.Ordinal);
    private static int _writesSinceTrim;

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            UseCookies = false,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 8,
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(25),
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Vesper", "1.8.4"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));
        client.DefaultRequestHeaders.Accept.ParseAdd("*/*;q=0.5");
        return client;
    }

    public static async Task<BitmapImage?> LoadAsync(string url, int decodeWidth, CancellationToken ct)
    {
        if (!TryGetHttpUri(url, out var uri))
            return null;

        ct.ThrowIfCancellationRequested();
        decodeWidth = Math.Clamp(decodeWidth, 64, 2400);
        var key = url + "\n" + decodeWidth;
        var large = decodeWidth > 600;

        if (TryGetMemory(key, large, out var memoryBitmap))
            return memoryBitmap;

        var cachePath = CachePath(url);

        if (TryReadCachedBytes(cachePath, out var diskBytes))
        {
            var cached = await TryDecodeAsync(diskBytes, decodeWidth, ct).ConfigureAwait(false);
            if (cached is not null)
            {
                PutMemory(key, large, cached);
                return cached;
            }
            TryDeleteFile(cachePath);
        }

        ct.ThrowIfCancellationRequested();
        byte[] downloaded;
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (TryGetMemory(key, large, out var secondChance))
                return secondChance;

            downloaded = await DownloadAsync(uri, ct).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }

        var bitmap = await TryDecodeAsync(downloaded, decodeWidth, ct).ConfigureAwait(false);
        if (bitmap is null)
            return null;

        PutMemory(key, large, bitmap);

        try
        {
            Directory.CreateDirectory(StateStore.CacheDirectory);
            await File.WriteAllBytesAsync(cachePath, downloaded, CancellationToken.None).ConfigureAwait(false);
            if (Interlocked.Increment(ref _writesSinceTrim) % 40 == 0)
                _ = Task.Run(TrimDiskCache);
        }
        catch
        {
            // Кэш на диске не обязателен: картинка уже показана.
        }

        return bitmap;
    }

    public static bool TryGetHttpUri(string? value, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var trimmed = value.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
            return false;
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            return false;
        if (string.IsNullOrWhiteSpace(parsed.Host))
            return false;
        uri = parsed;
        return true;
    }

    private static async Task<byte[]> DownloadAsync(Uri uri, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength is long length && length > MaxImageBytes)
            throw new InvalidDataException("Изображение слишком большое.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read <= 0)
                break;
            total += read;
            if (total > MaxImageBytes)
                throw new InvalidDataException("Изображение слишком большое.");
            buffer.Write(chunk, 0, read);
        }

        if (buffer.Length == 0)
            throw new InvalidDataException("Пустой ответ сервера.");
        return buffer.ToArray();
    }

    private static async Task<BitmapImage?> TryDecodeAsync(byte[] bytes, int decodeWidth, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var bitmap = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                using var stream = new MemoryStream(bytes, writable: false);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                image.StreamSource = stream;
                image.DecodePixelWidth = decodeWidth;
                image.EndInit();
                image.Freeze();
                return image;
            }, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return bitmap;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryReadCachedBytes(string path, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return false;
            if (info.Length <= 0 || info.Length > MaxImageBytes)
            {
                TryDeleteFile(path);
                return false;
            }
            bytes = File.ReadAllBytes(path);
            return bytes.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static string CachePath(string url)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(url));
        return System.IO.Path.Combine(StateStore.CacheDirectory, Convert.ToHexString(hash).ToLowerInvariant() + ".img");
    }

    private static bool TryGetMemory(string key, bool large, out BitmapImage bitmap)
    {
        lock (MemoryGate)
        {
            return (large ? LargeCache : SmallCache).TryGetValue(key, out bitmap!);
        }
    }

    private static void PutMemory(string key, bool large, BitmapImage bitmap)
    {
        lock (MemoryGate)
        {
            var cache = large ? LargeCache : SmallCache;
            var limit = large ? LargeCacheLimit : SmallCacheLimit;
            if (cache.Count >= limit)
                cache.Clear();
            cache[key] = bitmap;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ничего страшного: файл будет перезаписан при следующей загрузке.
        }
    }

    private static void TrimDiskCache()
    {
        try
        {
            var directory = new DirectoryInfo(StateStore.CacheDirectory);
            if (!directory.Exists)
                return;
            var files = directory.GetFiles("*.img");
            if (files.Length <= 700)
                return;
            foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc).Take(files.Length - 450))
            {
                try
                {
                    file.Delete();
                }
                catch
                {
                    // Пропускаем занятый файл.
                }
            }
        }
        catch
        {
            // Очистка кэша не должна влиять на интерфейс.
        }
    }
}

/// <summary>
/// Постер или широкий кадр с мягким заполнителем на время загрузки и при ошибке.
/// </summary>
public sealed class VesperPoster : Grid
{
    public static readonly DependencyProperty SourceUrlProperty = DependencyProperty.Register(
        nameof(SourceUrl), typeof(string), typeof(VesperPoster),
        new PropertyMetadata(string.Empty, OnSourceUrlChanged));

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title), typeof(string), typeof(VesperPoster),
        new PropertyMetadata(string.Empty, OnTitleChanged));

    public static readonly DependencyProperty DecodeWidthProperty = DependencyProperty.Register(
        nameof(DecodeWidth), typeof(int), typeof(VesperPoster),
        new PropertyMetadata(360, OnDecodeWidthChanged));

    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
        nameof(CornerRadius), typeof(double), typeof(VesperPoster),
        new PropertyMetadata(0d, OnCornerRadiusChanged));

    public static readonly DependencyProperty StretchProperty = DependencyProperty.Register(
        nameof(Stretch), typeof(Stretch), typeof(VesperPoster),
        new PropertyMetadata(Stretch.UniformToFill, OnStretchChanged));

    private readonly Image _image;
    private readonly StackPanel _placeholderStack;
    private readonly ShapePath _placeholderStar;
    private readonly TextBlock _placeholderTitle;

    private CancellationTokenSource? _cts;
    private int _generation;

    public VesperPoster()
    {
        ClipToBounds = false;
        Background = CreateFallbackBrush();
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        _placeholderStar = new ShapePath
        {
            Data = Geometry.Parse("M12 2 C12.7 7.6 15 9.9 20.5 10.6 C15 11.3 12.7 13.6 12 19.2 C11.3 13.6 9 11.3 3.5 10.6 C9 9.9 11.3 7.6 12 2 Z"),
            Fill = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xDA, 0x9D)),
            Width = 26,
            Height = 26,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 10),
        };

        _placeholderTitle = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xC1, 0xC4, 0xCB)),
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 78,
            LineHeight = 18,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        };
        _placeholderTitle.SetResourceReference(TextBlock.FontFamilyProperty, "OnestFont");

        _placeholderStack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14),
            IsHitTestVisible = false,
        };
        _placeholderStack.Children.Add(_placeholderStar);
        _placeholderStack.Children.Add(_placeholderTitle);

        _image = new Image
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
            Opacity = 0,
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(1, 1),
        };

        Children.Add(_placeholderStack);
        Children.Add(_image);

        UpdatePlaceholderScale();
        SizeChanged += (_, _) => ApplyClip();
        Loaded += (_, _) => BeginLoad();
        Unloaded += (_, _) => CancelLoad();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && IsLoaded && _image.Source is null)
                BeginLoad();
        };
    }

    public string SourceUrl
    {
        get => (string)GetValue(SourceUrlProperty);
        set => SetValue(SourceUrlProperty, value);
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public int DecodeWidth
    {
        get => (int)GetValue(DecodeWidthProperty);
        set => SetValue(DecodeWidthProperty, value);
    }

    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public Stretch Stretch
    {
        get => (Stretch)GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }

    private static void OnSourceUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VesperPoster poster)
            poster.ResetAndLoad();
    }

    private static void OnTitleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VesperPoster poster)
            poster._placeholderTitle.Text = e.NewValue as string ?? string.Empty;
    }

    private static void OnDecodeWidthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not VesperPoster poster)
            return;
        poster.UpdatePlaceholderScale();
        if (poster.IsLoaded)
            poster.ResetAndLoad();
    }

    private static void OnCornerRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VesperPoster poster)
            poster.ApplyClip();
    }

    private static void OnStretchChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VesperPoster poster && e.NewValue is Stretch stretch)
            poster._image.Stretch = stretch;
    }

    private void UpdatePlaceholderScale()
    {
        var large = DecodeWidth > 600;
        _placeholderStar.Width = large ? 40 : 26;
        _placeholderStar.Height = large ? 40 : 26;
        _placeholderStar.Margin = new Thickness(0, 0, 0, large ? 14 : 10);
        _placeholderTitle.FontSize = large ? 17 : 13.5;
        _placeholderTitle.LineHeight = large ? 23 : 18;
        _placeholderTitle.MaxHeight = large ? 112 : 78;
    }

    private static Brush CreateFallbackBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
        };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x2C, 0x2F, 0x35), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x20, 0x22, 0x26), 0.55));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x18, 0x19, 0x1C), 1));
        brush.Freeze();
        return brush;
    }

    private void ApplyClip()
    {
        var radius = CornerRadius;
        if (radius <= 0 || ActualWidth <= 0 || ActualHeight <= 0)
        {
            Clip = null;
            return;
        }
        Clip = new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight), radius, radius);
    }

    private void ResetAndLoad()
    {
        CancelLoad();
        Motion.ResetPoster(_image);
        _image.Source = null;
        _image.Visibility = Visibility.Collapsed;
        _placeholderStack.Visibility = Visibility.Visible;
        _placeholderTitle.Text = Title ?? string.Empty;

        if (IsLoaded)
            BeginLoad();
    }

    private void CancelLoad()
    {
        _generation++;
        if (_cts is null)
            return;
        try
        {
            _cts.Cancel();
            _cts.Dispose();
        }
        catch
        {
            // Отмена уже завершённой загрузки.
        }
        _cts = null;
    }

    private void BeginLoad()
    {
        var url = (SourceUrl ?? string.Empty).Trim();
        if (!PosterImageLoader.TryGetHttpUri(url, out _))
            return;

        _cts?.Cancel();
        _cts?.Dispose();
        var cts = new CancellationTokenSource();
        _cts = cts;
        var generation = ++_generation;
        _ = LoadAsync(url, DecodeWidth, generation, cts.Token);
    }

    private async Task LoadAsync(string url, int width, int generation, CancellationToken ct)
    {
        try
        {
            var bitmap = await PosterImageLoader.LoadAsync(url, width, ct);
            if (ct.IsCancellationRequested || generation != _generation || bitmap is null)
                return;

            _image.Source = bitmap;
            _image.Visibility = Visibility.Visible;
            Motion.RevealPoster(_image);
        }
        catch (OperationCanceledException)
        {
            // Картинка больше не нужна.
        }
        catch
        {
            // Остаётся заполнитель с названием.
        }
    }
}

/// <summary>Аккуратный индикатор загрузки в цветах Vesper.</summary>
public sealed class VesperSpinner : Grid
{
    private static readonly Brush TrackBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)));
    private static readonly Brush ArcBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xBD, 0x76)));

    private readonly RotateTransform _rotate = new();
    private readonly DoubleAnimation _animation = new(0, 360, TimeSpan.FromMilliseconds(950))
    {
        RepeatBehavior = RepeatBehavior.Forever,
    };
    private bool _running;

    public VesperSpinner()
    {
        Width = 28;
        Height = 28;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;

        var rotor = new Grid
        {
            Width = 24,
            Height = 24,
            RenderTransform = _rotate,
            RenderTransformOrigin = new Point(0.5, 0.5),
        };
        rotor.Children.Add(new Ellipse
        {
            Width = 24,
            Height = 24,
            Stroke = TrackBrush,
            StrokeThickness = 2.2,
            Fill = Brushes.Transparent,
        });
        rotor.Children.Add(new ShapePath
        {
            Data = Geometry.Parse("M 12,2.5 A 9.5,9.5 0 1 1 4.2,6.9"),
            Stroke = ArcBrush,
            StrokeThickness = 2.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Fill = Brushes.Transparent,
        });
        Children.Add(new Viewbox { Stretch = Stretch.Uniform, Child = rotor });

        Loaded += (_, _) => UpdateAnimation();
        Unloaded += (_, _) => UpdateAnimation();
        IsVisibleChanged += (_, _) => UpdateAnimation();
    }

    private static Brush Freeze(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    private void UpdateAnimation()
    {
        var shouldRun = IsLoaded && IsVisible;
        if (shouldRun && !_running)
        {
            _rotate.BeginAnimation(RotateTransform.AngleProperty, _animation, HandoffBehavior.SnapshotAndReplace);
            _running = true;
        }
        else if (!shouldRun && _running)
        {
            _rotate.BeginAnimation(RotateTransform.AngleProperty, null);
            _running = false;
        }
    }
}
