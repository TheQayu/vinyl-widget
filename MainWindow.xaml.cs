using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace VinylWidget;

public partial class MainWindow : Window
{
    // Kol açıları (derece). Dinlenme konumu plağın dışında; çalarken şarkı ilerledikçe merkeze kayar.
    private const double ArmRest = -3;
    private const double ArmStart = 16;
    private const double ArmEnd = 30;
    private const double RecordSpeed = 200; // 33⅓ RPM = 200°/sn
    private const double MinFrameInterval = 1.0 / 80; // 144 Hz'de 72 fps, 60 Hz'de 60 fps

    private static readonly Color DefaultAccent = Color.FromRgb(0xE0, 0x7A, 0x4F);

    private readonly MediaService _media = new();
    private readonly SolidColorBrush _accent = new(DefaultAccent);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Settings _settings = Settings.Load();

    private bool _animating;
    private double _lastFrame;
    private double _recordAngle, _recordSpeed;
    private double _armAngle = ArmRest, _armLift = 1;

    // Kol sürükleme
    private static readonly Point ArmPivot = new(346, 42); // Deck üzerindeki pivot noktası
    private const double ArmDragMin = -6, ArmDragMax = ArmEnd + 2;
    private bool _draggingArm;
    private double _armGrabOffset;

    private bool _hasSession, _isPlaying, _canSeek;
    private TimeSpan _position, _duration;
    private DateTimeOffset _positionStamp = DateTimeOffset.Now;
    private int _shownSecond = -1;
    private string _mediaKey = "";
    private int _mediaRequest;

    // Ses
    private const double KnobMinAngle = -135, KnobSweep = 270;
    private const double ControlsHeight = 68;
    private readonly VolumeService _volume = new();
    private readonly DispatcherTimer _volumeTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _bubbleTimer = new() { Interval = TimeSpan.FromMilliseconds(900) };
    private readonly List<Line> _volumeTickLines = new();
    private readonly SolidColorBrush _tickDim = new(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
    private string _sourceId = "";
    private int _volumeTicks;
    private float _currentVolume;
    private bool _knobDragging;
    private double _knobStartY;
    private float _knobStartVolume;
    private bool _anchorBottom;

    public MainWindow()
    {
        InitializeComponent();

        BuildGrooves();
        BuildSheen();

        ProgressFill.Background = _accent;
        Glow.Fill = _accent;
        Led.Fill = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));

        BuildKnurl();
        BuildVolumeTicks();
        KnobDot.Fill = _accent;

        SetUiScale(_settings.Scale);
        Topmost = _settings.Topmost;
        UpdatePinVisual();
        ApplyControlsVisibility(_settings.ShowControls, animate: false);

        _bubbleTimer.Tick += (_, _) =>
        {
            _bubbleTimer.Stop();
            if (!_knobDragging)
                VolumeBubble.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(350)));
        };

        Loaded += OnLoaded;
        SizeChanged += OnWindowSizeChanged;
        Closing += (_, _) =>
        {
            SaveSettings();
            _volumeTimer.Stop();
            _volume.Dispose();
        };
        PreviewMouseWheel += OnPreviewMouseWheel;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        PlaceWindow();

        _media.MediaChanged += () => Dispatcher.InvokeAsync(RefreshMediaAsync);
        _media.PlaybackChanged += () => Dispatcher.InvokeAsync(RefreshPlayback);

        try
        {
            await _media.InitializeAsync();
        }
        catch (Exception ex)
        {
            TitleText.Text = "Medya servisine bağlanılamadı";
            ArtistText.Text = ex.Message;
        }

        StartAnimating();

        _volume.Resolve(_sourceId);
        RefreshVolume();
        _volumeTimer.Tick += (_, _) =>
        {
            // Uygulamalar ses oturumunu çalmaya başlayınca açar; ara ara yeniden eşleştir.
            if (++_volumeTicks % 5 == 0 && !_knobDragging) _volume.Resolve(_sourceId);
            if (!_knobDragging) RefreshVolume();
        };
        _volumeTimer.Start();
    }

    // ───────────────────────────── Medya ─────────────────────────────

    private async Task RefreshMediaAsync()
    {
        int request = ++_mediaRequest;
        var info = await _media.GetMediaInfoAsync();
        if (request != _mediaRequest) return;
        ApplyMedia(info);

        // Bazı uygulamalar kapağı şarkı değiştikten biraz sonra yayınlar.
        if (info is not null && info.Art is null)
        {
            await Task.Delay(900);
            if (request != _mediaRequest) return;
            var retry = await _media.GetMediaInfoAsync();
            if (request == _mediaRequest && retry?.Art is not null) ApplyMedia(retry);
        }
    }

    private void ApplyMedia(MediaInfo? info)
    {
        _hasSession = info is not null && !string.IsNullOrWhiteSpace(info.Title);

        string key = info is null ? "" : $"{info.Title}|{info.Artist}|{info.Art is not null}";
        bool trackChanged = key != _mediaKey;
        _mediaKey = key;

        if (!_hasSession)
        {
            TitleText.Text = "Şu an bir şey çalmıyor";
            ArtistText.Text = "Spotify, YouTube ya da herhangi bir oynatıcıda müzik başlat";
            SourceText.Text = "Vinyl";
            SetArt(null);
        }
        else
        {
            TitleText.Text = info!.Title;
            ArtistText.Text = string.IsNullOrWhiteSpace(info.Album) || info.Album == info.Title
                ? info.Artist
                : $"{info.Artist} — {info.Album}";
            SourceText.Text = string.IsNullOrEmpty(info.Source) ? "Vinyl" : info.Source;
            SetArt(info.Art);
        }

        PlayButton.IsEnabled = _hasSession;
        if (trackChanged) PlayTrackChangeAnimation();

        // Çalan uygulama değiştiyse ses düğmesini ona bağla.
        string sourceId = info?.SourceId ?? "";
        if (sourceId != _sourceId)
        {
            _sourceId = sourceId;
            _volume.Resolve(_sourceId);
            RefreshVolume();
        }
    }

    private void SetArt(BitmapSource? art)
    {
        if (art is null)
        {
            LabelArt.Visibility = Visibility.Collapsed;
            DefaultLabel.Visibility = Visibility.Visible;
            Backdrop.Fill = null;
            AnimateAccent(DefaultAccent);
            return;
        }

        LabelArt.Fill = new ImageBrush(art) { Stretch = Stretch.UniformToFill };
        LabelArt.Visibility = Visibility.Visible;
        DefaultLabel.Visibility = Visibility.Collapsed;
        Backdrop.Fill = new ImageBrush(art) { Stretch = Stretch.UniformToFill };
        AnimateAccent(ExtractAccent(art));
    }

    private void RefreshPlayback()
    {
        var state = _media.GetPlaybackState();
        if (state is null)
        {
            _isPlaying = false;
            _position = _duration = TimeSpan.Zero;
            _canSeek = false;
            PrevButton.IsEnabled = NextButton.IsEnabled = false;
        }
        else
        {
            _isPlaying = state.IsPlaying;
            _position = state.Position;
            _duration = state.Duration;
            _canSeek = state.CanSeek && state.Duration > TimeSpan.Zero;

            // Bazı uygulamalar geçersiz zaman damgası verir.
            var now = DateTimeOffset.Now;
            _positionStamp = state.LastUpdated.Year < 2000 || state.LastUpdated > now ? now : state.LastUpdated;

            PrevButton.IsEnabled = state.CanPrevious;
            NextButton.IsEnabled = state.CanNext;
        }

        PlayButton.Content = _isPlaying ? "\uE769" : "\uE768";
        ProgressHit.Cursor = _canSeek ? Cursors.Hand : Cursors.Arrow;

        Led.Fill = _isPlaying ? _accent : new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
        LedGlow.Color = _accent.Color;
        LedGlow.Opacity = _isPlaying ? 0.9 : 0;

        DurationText.Text = Format(_duration);
        _shownSecond = -1;
        StartAnimating();
    }

    private TimeSpan CurrentPosition()
    {
        var p = _position;
        if (_isPlaying) p += DateTimeOffset.Now - _positionStamp;
        if (p < TimeSpan.Zero) p = TimeSpan.Zero;
        if (_duration > TimeSpan.Zero && p > _duration) p = _duration;
        return p;
    }

    // ───────────────────────────── Animasyon ─────────────────────────────

    private void StartAnimating()
    {
        if (_animating) return;
        _animating = true;
        _lastFrame = _clock.Elapsed.TotalSeconds;
        CompositionTarget.Rendering += OnFrame;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        double now = _clock.Elapsed.TotalSeconds;

        // Yüksek yenileme hızlı ekranlarda (144 Hz vb.) her kareyi çizmek gereksiz CPU harcar.
        // 72 fps civarı akıcı görünür ve CPU'yu fazla yormaz.
        if (now - _lastFrame < MinFrameInterval) return;

        double dt = Math.Clamp(now - _lastFrame, 0, 0.1);
        _lastFrame = now;

        // Plak: çalmaya başlayınca hızlanır, durunca yavaşça durur.
        double targetSpeed = _isPlaying ? RecordSpeed : 0;
        double rate = _isPlaying ? 2.6 : 1.1;
        _recordSpeed += (targetSpeed - _recordSpeed) * (1 - Math.Exp(-rate * dt));
        if (!_isPlaying && _recordSpeed < 0.5) _recordSpeed = 0;
        _recordAngle = (_recordAngle + _recordSpeed * dt) % 360;
        RecordRotate.Angle = _recordAngle;

        // İlerleme
        var pos = CurrentPosition();
        double progress = _duration.TotalSeconds > 0 ? Math.Clamp(pos.TotalSeconds / _duration.TotalSeconds, 0, 1) : 0;
        // Width yerine ölçek: pencerenin yerleşimini (layout) her karede yeniden hesaplatmaz.
        if (Math.Abs(ProgressScale.ScaleX - progress) > 0.0005) ProgressScale.ScaleX = progress;

        int second = (int)pos.TotalSeconds;
        if (second != _shownSecond)
        {
            _shownSecond = second;
            PositionText.Text = Format(pos);
        }

        // Kol: çalarken plağın üstüne iner ve şarkı ilerledikçe içeri doğru kayar.
        // Sürüklenirken kolu fare yönetir.
        double armTarget = _isPlaying ? ArmStart + (ArmEnd - ArmStart) * progress : ArmRest;
        if (!_draggingArm)
            _armAngle += (armTarget - _armAngle) * (1 - Math.Exp(-3.2 * dt));
        if (Math.Abs(ArmRotate.Angle - _armAngle) > 0.03) ArmRotate.Angle = _armAngle;

        // Kalkık kol daha uzun gölge bırakır.
        double liftTarget = !_draggingArm && _isPlaying && Math.Abs(armTarget - _armAngle) < 1.5 ? 0 : 1;
        _armLift += (liftTarget - _armLift) * (1 - Math.Exp(-6 * dt));
        if (Math.Abs(liftTarget - _armLift) < 0.005) _armLift = liftTarget;
        double depth = 3 + 9 * _armLift;
        if (Math.Abs(ArmShadow.ShadowDepth - depth) > 0.05)
        {
            ArmShadow.ShadowDepth = depth;
            ArmShadow.BlurRadius = 5 + 9 * _armLift;
        }

        // Her şey durduysa render döngüsünü bırak (CPU harcamasın).
        bool idle = !_isPlaying && !_draggingArm && _recordSpeed == 0
                    && Math.Abs(_armAngle - ArmRest) < 0.05 && Math.Abs(_armLift - 1) < 0.01;
        if (idle)
        {
            CompositionTarget.Rendering -= OnFrame;
            _animating = false;
        }
    }

    private void PlayTrackChangeAnimation()
    {
        var fade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(450))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        InfoPanel.BeginAnimation(OpacityProperty, fade);

        var slide = new TranslateTransform();
        InfoPanel.RenderTransform = slide;
        slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(450))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void AnimateAccent(Color target)
    {
        _accent.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(target, TimeSpan.FromMilliseconds(700)));
        LedGlow.Color = target;
    }

    // ───────────────────────────── Plak çizimi ─────────────────────────────

    private void BuildGrooves()
    {
        var center = new Point(145, 145);
        var group = new DrawingGroup();
        var rnd = new Random(7);

        // İnce oluklar
        for (double r = 60; r < 142; r += 1.5)
        {
            byte a = (byte)rnd.Next(8, 22);
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(a, 255, 255, 255)), 0.5);
            group.Children.Add(new GeometryDrawing(null, pen, new EllipseGeometry(center, r, r)));
        }

        // Şarkılar arası boşluklar
        foreach (double r in new[] { 76.0, 93, 109, 124 })
        {
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(220, 0, 0, 0)), 1.8);
            group.Children.Add(new GeometryDrawing(null, pen, new EllipseGeometry(center, r, r)));
        }

        // Görüntü sınırlarını tam plak boyutuna sabitle (ortalanması için)
        group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 290, 290))));
        group.Freeze();
        Grooves.Source = new DrawingImage(group);
    }

    private void BuildSheen()
    {
        var c = new Point(145, 145);
        var geo = new GeometryGroup();
        geo.Children.Add(Wedge(c, 150, -150, 34));
        geo.Children.Add(Wedge(c, 150, 30, 34));

        var brush = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            Center = c,
            GradientOrigin = c,
            RadiusX = 145,
            RadiusY = 145,
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.40));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x24, 255, 255, 255), 0.50));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x16, 255, 255, 255), 0.85));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x06, 255, 255, 255), 1.0));

        Sheen.Data = geo;
        Sheen.Fill = brush;
    }

    private static PathGeometry Wedge(Point c, double r, double startDeg, double sweepDeg)
    {
        static Point At(Point c, double r, double deg)
        {
            double rad = deg * Math.PI / 180;
            return new Point(c.X + r * Math.Cos(rad), c.Y + r * Math.Sin(rad));
        }

        var fig = new PathFigure { StartPoint = c, IsClosed = true };
        fig.Segments.Add(new LineSegment(At(c, r, startDeg), false));
        fig.Segments.Add(new ArcSegment(At(c, r, startDeg + sweepDeg), new Size(r, r), 0, false,
            SweepDirection.Clockwise, false));
        return new PathGeometry(new[] { fig });
    }

    // ───────────────────────────── Renk ─────────────────────────────

    /// <summary>Kapaktan canlı bir vurgu rengi çıkarır (doygun pikseller ağırlıklı).</summary>
    private static Color ExtractAccent(BitmapSource src)
    {
        try
        {
            var scaled = new TransformedBitmap(src, new ScaleTransform(24.0 / src.PixelWidth, 24.0 / src.PixelHeight));
            var bgra = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
            int w = bgra.PixelWidth, h = bgra.PixelHeight;
            var px = new byte[w * h * 4];
            bgra.CopyPixels(px, w * 4, 0);

            double r = 0, g = 0, b = 0, total = 0;
            for (int i = 0; i < px.Length; i += 4)
            {
                double bb = px[i], gg = px[i + 1], rr = px[i + 2];
                double max = Math.Max(rr, Math.Max(gg, bb)), min = Math.Min(rr, Math.Min(gg, bb));
                double sat = max == 0 ? 0 : (max - min) / max;
                double val = max / 255;
                double weight = sat * sat * val + 0.01;
                r += rr * weight; g += gg * weight; b += bb * weight; total += weight;
            }

            var (hue, s, l) = ToHsl(r / total, g / total, b / total);
            s = Math.Max(s, 0.45);
            l = Math.Clamp(l, 0.55, 0.68);
            return FromHsl(hue, s, l);
        }
        catch
        {
            return DefaultAccent;
        }
    }

    private static (double h, double s, double l) ToHsl(double r, double g, double b)
    {
        r /= 255; g /= 255; b /= 255;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double l = (max + min) / 2, h = 0, s = 0;
        if (max - min > 1e-6)
        {
            double d = max - min;
            s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
            if (max == r) h = (g - b) / d + (g < b ? 6 : 0);
            else if (max == g) h = (b - r) / d + 2;
            else h = (r - g) / d + 4;
            h /= 6;
        }
        return (h, s, l);
    }

    private static Color FromHsl(double h, double s, double l)
    {
        static double Hue(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6) return p + (q - p) * 6 * t;
            if (t < 0.5) return q;
            if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
            return p;
        }

        double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        double p = 2 * l - q;
        return Color.FromRgb(
            (byte)Math.Round(Hue(p, q, h + 1.0 / 3) * 255),
            (byte)Math.Round(Hue(p, q, h) * 255),
            (byte)Math.Round(Hue(p, q, h - 1.0 / 3) * 255));
    }

    private static string Format(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    // ───────────────────────────── Etkileşim ─────────────────────────────

    private async void Play_Click(object sender, RoutedEventArgs e) => await _media.TogglePlayPauseAsync();
    private async void Next_Click(object sender, RoutedEventArgs e) => await _media.NextAsync();
    private async void Prev_Click(object sender, RoutedEventArgs e) => await _media.PreviousAsync();

    private async void Progress_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true; // pencere sürüklemesini engelle
        if (!_canSeek || ProgressTrack.ActualWidth <= 0) return;

        double fraction = Math.Clamp(e.GetPosition(ProgressTrack).X / ProgressTrack.ActualWidth, 0, 1);
        var target = TimeSpan.FromSeconds(_duration.TotalSeconds * fraction);

        _position = target; // anında geri bildirim
        _positionStamp = DateTimeOffset.Now;
        StartAnimating();
        await _media.SeekAsync(target);
    }

    // ───────────────────────────── Ses düğmesi ─────────────────────────────

    private void BuildKnurl()
    {
        // Düğmenin tırtıklı kenarı: dönünce hareket hissi verir.
        var c = new Point(20, 20);
        var group = new DrawingGroup();
        var pen = new Pen(new SolidColorBrush(Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF)), 1);
        for (int i = 0; i < 30; i++)
        {
            double a = i * 12 * Math.PI / 180;
            var dir = new Vector(Math.Sin(a), -Math.Cos(a));
            group.Children.Add(new GeometryDrawing(null, pen, new LineGeometry(c + dir * 15.5, c + dir * 19.5)));
        }
        group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 40, 40))));
        group.Freeze();
        KnobKnurl.Source = new DrawingImage(group);
    }

    private void BuildVolumeTicks()
    {
        var c = new Point(22, 22);
        for (int i = 0; i <= 10; i++)
        {
            double a = (KnobMinAngle + KnobSweep * i / 10) * Math.PI / 180;
            var dir = new Vector(Math.Sin(a), -Math.Cos(a));
            bool major = i % 5 == 0;
            var p1 = c + dir * 24;
            var p2 = c + dir * (major ? 29 : 27);
            var line = new Line
            {
                X1 = p1.X, Y1 = p1.Y, X2 = p2.X, Y2 = p2.Y,
                StrokeThickness = major ? 1.6 : 1.1,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Stroke = _tickDim,
            };
            _volumeTickLines.Add(line);
            VolumeTicks.Children.Add(line);
        }
    }

    private void RefreshVolume()
    {
        var v = _volume.GetVolume();
        if (v is null) return;
        _currentVolume = v.Value;
        UpdateKnob();

        VolumeKnob.ToolTip = (_volume.IsAppVolume && _hasSession ? $"{SourceText.Text} sesi" : "Sistem sesi")
                             + $" · %{Math.Round(_currentVolume * 100)}\nSürükle ya da tekerleği çevir";
    }

    private void UpdateKnob()
    {
        double angle = KnobMinAngle + KnobSweep * _currentVolume;
        KnobRotate.Angle = angle;
        KnurlRotate.Angle = angle;

        for (int i = 0; i < _volumeTickLines.Count; i++)
            _volumeTickLines[i].Stroke = i / 10.0 <= _currentVolume + 0.001 && _currentVolume > 0 ? _accent : _tickDim;
    }

    private void SetVolumeFromUi(float value)
    {
        _currentVolume = Math.Clamp(value, 0f, 1f);
        _volume.SetVolume(_currentVolume);
        UpdateKnob();

        VolumeText.Text = $"%{Math.Round(_currentVolume * 100)}";
        VolumeBubble.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
        _bubbleTimer.Stop();
        _bubbleTimer.Start();
    }

    private void Knob_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true; // pencere sürüklemesini engelle
        _knobDragging = true;
        _knobStartY = e.GetPosition(this).Y;
        _knobStartVolume = _currentVolume;
        VolumeKnob.CaptureMouse();
        SetVolumeFromUi(_currentVolume);
    }

    private void Knob_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_knobDragging) return;
        double delta = (_knobStartY - e.GetPosition(this).Y) / 140; // 140 px = tam tur
        SetVolumeFromUi((float)(_knobStartVolume + delta));
    }

    private void Knob_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_knobDragging) return;
        e.Handled = true;
        _knobDragging = false;
        VolumeKnob.ReleaseMouseCapture();
        _bubbleTimer.Stop();
        _bubbleTimer.Start();
    }

    private void Knob_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        SetVolumeFromUi(_currentVolume + (e.Delta > 0 ? 0.04f : -0.04f));
    }

    // ───────────────────────────── Kontrolleri gizle/göster ─────────────────────────────

    private void ToggleControls_Click(object sender, RoutedEventArgs e) =>
        ApplyControlsVisibility(!_settings.ShowControls, animate: true);

    private void ApplyControlsVisibility(bool show, bool animate)
    {
        _settings.ShowControls = show;
        ControlsButton.Content = show ? "" : ""; // yukarı / aşağı ok
        ControlsButton.ToolTip = show ? "Kontrol düğmelerini gizle" : "Kontrol düğmelerini göster";
        MenuControls.IsChecked = show;

        double height = show ? ControlsHeight : 0;
        if (!animate)
        {
            ControlsHost.Height = height;
            ControlsHost.Opacity = show ? 1 : 0;
            return;
        }

        // Widget ekranın alt yarısındaysa alt kenarı sabit kalsın, yukarı doğru büyüyüp küçülsün.
        _anchorBottom = Top + ActualHeight / 2 > SystemParameters.WorkArea.Top + SystemParameters.WorkArea.Height / 2;

        var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
        var heightAnim = new DoubleAnimation(height, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease };
        heightAnim.Completed += (_, _) => _anchorBottom = false;
        ControlsHost.BeginAnimation(HeightProperty, heightAnim);
        ControlsHost.BeginAnimation(OpacityProperty,
            new DoubleAnimation(show ? 1 : 0, TimeSpan.FromMilliseconds(show ? 380 : 200)));
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_anchorBottom && e.HeightChanged && e.PreviousSize.Height > 0)
            Top -= e.NewSize.Height - e.PreviousSize.Height;
    }

    // ───────────────────────────── Kol sürükleme ─────────────────────────────

    /// <summary>Faredeki noktanın pivot etrafındaki açısı (0° = kol dümdüz aşağı, saat yönü pozitif).</summary>
    private double MouseArmAngle(MouseEventArgs e)
    {
        var p = e.GetPosition(Deck);
        double dx = p.X - ArmPivot.X, dy = p.Y - ArmPivot.Y;
        return Math.Atan2(-dx, dy) * 180 / Math.PI;
    }

    private void Arm_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true; // pencere sürüklemesini engelle
        if (!_hasSession) return;

        _draggingArm = true;
        _armGrabOffset = _armAngle - MouseArmAngle(e);
        Arm.CaptureMouse();
        StartAnimating();
    }

    private void Arm_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_draggingArm) return;
        _armAngle = Math.Clamp(MouseArmAngle(e) + _armGrabOffset, ArmDragMin, ArmDragMax);
    }

    private async void Arm_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_draggingArm) return;
        e.Handled = true;
        _draggingArm = false;
        Arm.ReleaseMouseCapture();

        bool onRecord = _armAngle >= ArmStart - 1.5;
        bool wasPlaying = _isPlaying;

        if (onRecord && !wasPlaying)
        {
            // İğne plağa kondu → çal
            _isPlaying = true;
            _positionStamp = DateTimeOffset.Now;
            StartAnimating();
            await _media.TogglePlayPauseAsync();
        }
        else if (onRecord && wasPlaying && _canSeek)
        {
            // Çalarken iğne plağın başka bir yerine kondu → oraya atla
            double fraction = Math.Clamp((_armAngle - ArmStart) / (ArmEnd - ArmStart), 0, 1);
            var target = TimeSpan.FromSeconds(_duration.TotalSeconds * fraction);
            _position = target;
            _positionStamp = DateTimeOffset.Now;
            await _media.SeekAsync(target);
        }
        else if (!onRecord && wasPlaying)
        {
            // İğne kenara alındı → durdur
            _position = CurrentPosition();
            _positionStamp = DateTimeOffset.Now;
            _isPlaying = false;
            StartAnimating();
            await _media.TogglePlayPauseAsync();
        }

        // Uygulama komutu yerine getirmediyse kol gerçek duruma geri dönsün.
        await Task.Delay(600);
        if (!_draggingArm) RefreshPlayback();
    }

    private void Arm_LostMouseCapture(object sender, MouseEventArgs e)
    {
        // Sürükleme beklenmedik şekilde kesilirse (ör. Alt+Tab) kol kendi yerine döner.
        _draggingArm = false;
    }

    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Card_MouseEnter(object sender, MouseEventArgs e) =>
        WindowButtons.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)));

    private void Card_MouseLeave(object sender, MouseEventArgs e) =>
        WindowButtons.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(300)));

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Ctrl + tekerlek: widget boyutu
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        double scale = Math.Clamp(RootScale.ScaleX + (e.Delta > 0 ? 0.05 : -0.05), 0.6, 1.5);
        SetUiScale(scale);
        e.Handled = true;
    }

    private void CardContent_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        CardContent.Clip = new RectangleGeometry(new Rect(e.NewSize), 30, 30);
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        UpdatePinVisual();
    }

    private void MenuTopmost_Click(object sender, RoutedEventArgs e)
    {
        Topmost = MenuTopmost.IsChecked;
        UpdatePinVisual();
    }

    private void MenuResetSize_Click(object sender, RoutedEventArgs e) => SetUiScale(1);

    /// <summary>Widget ölçeğini ayarlar; önbelleğe alınmış katmanları da o çözünürlükte yeniden üretir.</summary>
    private void SetUiScale(double scale)
    {
        RootScale.ScaleX = RootScale.ScaleY = scale;
        foreach (UIElement el in new UIElement[] { Backdrop, Glow, Record, Sheen })
            el.CacheMode = new BitmapCache(Math.Max(1, scale));
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void UpdatePinVisual()
    {
        PinButton.Content = Topmost ? "\uE841" : "\uE718"; // Pinned / Pin
        PinButton.ToolTip = Topmost ? "Üstte sabitlemeyi kaldır" : "Her zaman üstte";
        MenuTopmost.IsChecked = Topmost;
    }

    /// <summary>Uygulama ikinci kez başlatılınca mevcut widget'ı görünür yapar.</summary>
    public void BringToFront()
    {
        Show();
        WindowState = WindowState.Normal;

        // Ekran dışında kaldıysa köşeye geri getir.
        var area = SystemParameters.WorkArea;
        if (Left > area.Right - 60 || Top > area.Bottom - 60 || Left + ActualWidth < area.Left + 60 || Top < area.Top - 20)
        {
            Left = area.Right - ActualWidth - 8;
            Top = area.Bottom - ActualHeight - 8;
        }

        bool wasTopmost = Topmost;
        Topmost = true;
        Activate();
        Topmost = wasTopmost;
    }

    // ───────────────────────────── Ayarlar ─────────────────────────────

    private void PlaceWindow()
    {
        var area = SystemParameters.WorkArea;
        if (_settings.Left is double l && _settings.Top is double t &&
            l > SystemParameters.VirtualScreenLeft - 100 && t > SystemParameters.VirtualScreenTop - 100 &&
            l < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 100 &&
            t < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 100)
        {
            Left = l;
            Top = t;
        }
        else
        {
            Left = area.Right - ActualWidth - 8;
            Top = area.Bottom - ActualHeight - 8;
        }
    }

    private void SaveSettings()
    {
        _settings.Left = Left;
        _settings.Top = Top;
        _settings.Topmost = Topmost;
        _settings.Scale = RootScale.ScaleX;
        _settings.Save();
    }
}

public sealed class Settings
{
    public double? Left { get; set; }
    public double? Top { get; set; }
    public bool Topmost { get; set; } = true;
    public double Scale { get; set; } = 1;
    public bool ShowControls { get; set; } = true;

    private static string FilePath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VinylWidget", "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch { }
    }
}
