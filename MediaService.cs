using System.IO;
using System.Windows.Media.Imaging;
using Windows.Media.Control;

namespace VinylWidget;

public sealed record MediaInfo(string Title, string Artist, string Album, string Source, string SourceId, BitmapSource? Art);

public sealed record PlaybackState(
    bool IsPlaying,
    TimeSpan Position,
    TimeSpan Duration,
    DateTimeOffset LastUpdated,
    bool CanSeek,
    bool CanNext,
    bool CanPrevious);

/// <summary>
/// Windows'un sistem medya kontrollerini (SMTC) okur ve kontrol eder.
/// Spotify, tarayıcılar, Medya Oynatıcı vb. ne çalıyorsa onu yakalar.
/// </summary>
public sealed class MediaService
{
    private readonly object _gate = new();
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;

    /// <summary>Şarkı/kapak değişti ya da oturum değişti.</summary>
    public event Action? MediaChanged;

    /// <summary>Oynat/duraklat durumu veya zaman çizelgesi değişti.</summary>
    public event Action? PlaybackChanged;

    public async Task InitializeAsync()
    {
        _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        _manager.CurrentSessionChanged += (_, _) => AttachToCurrentSession();
        _manager.SessionsChanged += (_, _) => AttachToCurrentSession();
        AttachToCurrentSession();
    }

    private void AttachToCurrentSession()
    {
        lock (_gate)
        {
            if (_session is not null)
            {
                _session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                _session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
                _session.TimelinePropertiesChanged -= OnTimelineChanged;
            }

            _session = _manager?.GetCurrentSession();

            if (_session is not null)
            {
                _session.MediaPropertiesChanged += OnMediaPropertiesChanged;
                _session.PlaybackInfoChanged += OnPlaybackInfoChanged;
                _session.TimelinePropertiesChanged += OnTimelineChanged;
            }
        }

        MediaChanged?.Invoke();
        PlaybackChanged?.Invoke();
    }

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs e) => MediaChanged?.Invoke();
    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs e) => PlaybackChanged?.Invoke();
    private void OnTimelineChanged(GlobalSystemMediaTransportControlsSession s, TimelinePropertiesChangedEventArgs e) => PlaybackChanged?.Invoke();

    private GlobalSystemMediaTransportControlsSession? Session
    {
        get { lock (_gate) return _session; }
    }

    public async Task<MediaInfo?> GetMediaInfoAsync()
    {
        var session = Session;
        if (session is null) return null;

        try
        {
            var props = await session.TryGetMediaPropertiesAsync();
            if (props is null) return null;

            BitmapSource? art = null;
            if (props.Thumbnail is not null)
            {
                try
                {
                    using var winStream = await props.Thumbnail.OpenReadAsync();
                    using var netStream = winStream.AsStreamForRead();
                    var buffer = new MemoryStream();
                    await netStream.CopyToAsync(buffer);
                    buffer.Position = 0;

                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = buffer;
                    bmp.EndInit();
                    bmp.Freeze();
                    art = bmp;
                }
                catch
                {
                    art = null; // Bazı uygulamalar bozuk / boş kapak verir.
                }
            }

            var artist = string.IsNullOrWhiteSpace(props.Artist) ? props.AlbumArtist : props.Artist;
            return new MediaInfo(
                props.Title ?? "",
                artist ?? "",
                props.AlbumTitle ?? "",
                PrettifySource(session.SourceAppUserModelId),
                session.SourceAppUserModelId ?? "",
                art);
        }
        catch
        {
            return null; // Oturum bu arada kapanmış olabilir.
        }
    }

    public PlaybackState? GetPlaybackState()
    {
        var session = Session;
        if (session is null) return null;

        try
        {
            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();
            var controls = playback.Controls;

            return new PlaybackState(
                playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                timeline.Position - timeline.StartTime,
                timeline.EndTime - timeline.StartTime,
                timeline.LastUpdatedTime,
                controls.IsPlaybackPositionEnabled,
                controls.IsNextEnabled,
                controls.IsPreviousEnabled);
        }
        catch
        {
            return null;
        }
    }

    public async Task TogglePlayPauseAsync()
    {
        var s = Session;
        if (s is not null) try { await s.TryTogglePlayPauseAsync(); } catch { }
    }

    public async Task NextAsync()
    {
        var s = Session;
        if (s is not null) try { await s.TrySkipNextAsync(); } catch { }
    }

    public async Task PreviousAsync()
    {
        var s = Session;
        if (s is not null) try { await s.TrySkipPreviousAsync(); } catch { }
    }

    public async Task SeekAsync(TimeSpan position)
    {
        var s = Session;
        if (s is null) return;
        try
        {
            var start = s.GetTimelineProperties().StartTime;
            await s.TryChangePlaybackPositionAsync((start + position).Ticks);
        }
        catch { }
    }

    private static string PrettifySource(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "";

        var name = id;
        var bang = name.LastIndexOf('!');
        if (bang >= 0) name = name[(bang + 1)..];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];

        var lower = name.ToLowerInvariant();
        if (lower.Contains("spotify")) return "Spotify";
        if (lower.Contains("msedge")) return "Microsoft Edge";
        if (lower.Contains("chrome")) return "Chrome";
        if (lower.Contains("firefox")) return "Firefox";
        if (lower.Contains("opera")) return "Opera";
        if (lower.Contains("brave")) return "Brave";
        if (lower.Contains("zunemusic") || lower.Contains("mediaplayer")) return "Medya Oynatıcı";
        if (lower.Contains("vlc")) return "VLC";
        if (lower.Contains("applemusic") || lower.Contains("itunes")) return "Apple Music";
        if (lower.Contains("deezer")) return "Deezer";

        var dot = name.LastIndexOf('.');
        if (dot >= 0 && dot < name.Length - 1) name = name[(dot + 1)..];
        return name.Length > 0 ? char.ToUpper(name[0]) + name[1..] : name;
    }
}
