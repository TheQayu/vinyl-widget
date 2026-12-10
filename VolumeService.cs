using System.Diagnostics;
using NAudio.CoreAudioApi;

namespace VinylWidget;

/// <summary>
/// Çalan uygulamanın Windows ses mikserindeki ses seviyesini yönetir.
/// Uygulama eşleştirilemezse sistem ana sesini kullanır.
/// </summary>
public sealed class VolumeService : IDisposable
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly List<AudioSessionControl> _sessions = new();
    private MMDevice? _device;

    /// <summary>True: yalnızca çalan uygulamanın sesi; false: sistem sesi.</summary>
    public bool IsAppVolume => _sessions.Count > 0;

    public void Resolve(string? sourceAppId)
    {
        ReleaseSessions();
        try
        {
            _device?.Dispose();
            _device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }
        catch
        {
            _device = null;
            return;
        }

        if (string.IsNullOrWhiteSpace(sourceAppId)) return;

        string id = sourceAppId.ToLowerInvariant();
        string idNoExe = id.EndsWith(".exe") ? id[..^4] : id;
        string package = id.Split('!')[0];

        try
        {
            var manager = _device.AudioSessionManager;
            manager.RefreshSessions();
            var all = manager.Sessions;

            for (int i = 0; i < all.Count; i++)
            {
                var session = all[i];
                bool match = false;
                try
                {
                    if (!session.IsSystemSoundsSession)
                    {
                        string proc = ProcessName(session.GetProcessID);
                        string sessionId = (session.GetSessionIdentifier ?? "").ToLowerInvariant();

                        match = (proc.Length >= 3 && (id.Contains(proc) || proc == idNoExe))
                                || (package.Length >= 6 && sessionId.Contains(package));
                    }
                }
                catch { }

                if (match) _sessions.Add(session);
                else session.Dispose();
            }
        }
        catch
        {
            ReleaseSessions();
        }
    }

    /// <summary>0–1 arası ses seviyesi; okunamazsa null.</summary>
    public float? GetVolume()
    {
        foreach (var s in _sessions)
        {
            try { return s.SimpleAudioVolume.Volume; } catch { }
        }
        try { return _device?.AudioEndpointVolume.MasterVolumeLevelScalar; } catch { return null; }
    }

    public void SetVolume(float value)
    {
        value = Math.Clamp(value, 0f, 1f);

        if (_sessions.Count > 0)
        {
            // Tarayıcılar gibi birden çok ses oturumu açan uygulamalarda hepsini birlikte ayarla.
            foreach (var s in _sessions)
            {
                try
                {
                    s.SimpleAudioVolume.Volume = value;
                    if (value > 0 && s.SimpleAudioVolume.Mute) s.SimpleAudioVolume.Mute = false;
                }
                catch { }
            }
            return;
        }

        try
        {
            if (_device is null) return;
            _device.AudioEndpointVolume.MasterVolumeLevelScalar = value;
            if (value > 0 && _device.AudioEndpointVolume.Mute) _device.AudioEndpointVolume.Mute = false;
        }
        catch { }
    }

    private static string ProcessName(uint pid)
    {
        if (pid == 0) return "";
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName.ToLowerInvariant();
        }
        catch
        {
            return "";
        }
    }

    private void ReleaseSessions()
    {
        foreach (var s in _sessions)
        {
            try { s.Dispose(); } catch { }
        }
        _sessions.Clear();
    }

    public void Dispose()
    {
        ReleaseSessions();
        _device?.Dispose();
        _enumerator.Dispose();
    }
}
