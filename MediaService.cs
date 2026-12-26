using System.IO;
using Windows.Media.Control;

namespace Notch;

public sealed record MediaInfo(string Title, string Artist, bool IsPlaying, byte[]? Art)
{
    public static readonly MediaInfo Empty = new("Nothing playing", "", false, null);
}

/// <summary>
/// Wraps Windows' global media controls (SMTC), so it sees Spotify, browsers, Apple Music,
/// anything that shows up in the Windows volume flyout. Events fire on background threads.
/// </summary>
public sealed class MediaService
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private volatile GlobalSystemMediaTransportControlsSession? _session;
    private readonly object _attachLock = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private int _refreshQueued;

    public event Action<MediaInfo>? Changed;

    public async Task StartAsync()
    {
        _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        _manager.CurrentSessionChanged += (m, _) => Attach(m.GetCurrentSession());
        Attach(_manager.GetCurrentSession());
    }

    private void Attach(GlobalSystemMediaTransportControlsSession? session)
    {
        // CurrentSessionChanged can fire on two threads at once; swap handlers one at a time.
        lock (_attachLock)
        {
            var old = _session;
            if (old != null)
            {
                try
                {
                    old.MediaPropertiesChanged -= OnSessionChanged;
                    old.PlaybackInfoChanged -= OnSessionChanged;
                }
                catch (Exception) { /* Its app is already gone. */ }
            }
            _session = session;
            if (session != null)
            {
                try
                {
                    session.MediaPropertiesChanged += OnSessionChanged;
                    session.PlaybackInfoChanged += OnSessionChanged;
                }
                catch (Exception) { /* Closed before we attached. CurrentSessionChanged follows. */ }
            }
        }
        _ = RefreshAsync();
    }

    private void OnSessionChanged(GlobalSystemMediaTransportControlsSession s, object _) => _ = RefreshAsync();

    /// <summary>
    /// One read at a time. A track change fires several events at once, and overlapping reads of a session
    /// that is closing crashed the process (access violation inside GetPlaybackInfo, which
    /// no catch can stop). Extra events collapse into the one refresh already waiting.
    /// </summary>
    private async Task RefreshAsync()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 1) return;
        await _refreshGate.WaitAsync();
        try
        {
            await Task.Delay(120); // Let the burst settle.
            Interlocked.Exchange(ref _refreshQueued, 0);
            await ReadSessionAsync();
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task ReadSessionAsync()
    {
        var session = _session;
        if (session == null)
        {
            Changed?.Invoke(MediaInfo.Empty);
            return;
        }

        try
        {
            var props = await session.TryGetMediaPropertiesAsync();
            if (!ReferenceEquals(session, _session)) return; // Replaced while we waited; a newer refresh is queued.
            bool playing = session.GetPlaybackInfo()?.PlaybackStatus
                == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            byte[]? art = null;
            if (props.Thumbnail != null)
            {
                using var winStream = await props.Thumbnail.OpenReadAsync();
                using var stream = winStream.AsStreamForRead();
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer);
                art = buffer.ToArray();
            }

            string title = string.IsNullOrWhiteSpace(props.Title) ? "Unknown title" : props.Title;
            Changed?.Invoke(new MediaInfo(title, props.Artist ?? "", playing, art));
        }
        catch (Exception)
        {
            // The app closed its session mid-read. CurrentSessionChanged will follow with the new state.
        }
    }

    public async Task TogglePlayPauseAsync()
    {
        if (_session != null) await _session.TryTogglePlayPauseAsync();
    }

    public async Task NextAsync()
    {
        if (_session != null) await _session.TrySkipNextAsync();
    }

    public async Task PreviousAsync()
    {
        if (_session != null) await _session.TrySkipPreviousAsync();
    }
}
