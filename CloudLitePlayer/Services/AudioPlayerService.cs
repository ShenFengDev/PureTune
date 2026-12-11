using System.Windows.Threading;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>
/// 基于 BASS + BASSmix + BASSFLAC（BassGaplessEngine）的极低内存真·无缝连播播放服务：
/// - 单一常开 48kHz 混音流，切歌不断流、不重开声卡，采样级 0.000ms 无缝拼接。
/// - 剩余 ~14 秒延迟请求下一首直链并预热解码流（约 200KB 缓冲，零磁盘写入）。
/// - 保留全部原有队列、淡出暂停、音质切换、后台低占用模式与诊断日志。
/// </summary>
public class AudioPlayerService : IDisposable
{
    private readonly BassGaplessEngine _engine = new();
    private readonly DispatcherTimer _timer;
    private readonly Dispatcher _dispatcher;
    private readonly Random _rng = new();

    private List<TrackItem> _queue = [];
    private int _currentIndex = -1;
    private CancellationTokenSource? _fadeCts;
    private CancellationTokenSource? _playCts;
    private CancellationTokenSource? _preloadCts;
    private double _targetVolume = 0.75;
    private TimeSpan? _pendingSeekTarget;
    private DateTime _seekHoldUntil = DateTime.MinValue;
    private bool _uiUpdatesSuspended;
    private long _prefetchTriggeredForTrackId;
    private double _lastObservedPosSec = -1;
    private long _lastPosAdvanceTickMs;
    private bool _reconnectSignaledForCurrentStall;

    public TrackItem? CurrentTrack => (_currentIndex >= 0 && _currentIndex < _queue.Count) ? _queue[_currentIndex] : null;
    public IReadOnlyList<TrackItem> Queue => _queue;
    public bool IsPlaying { get; private set; }
    public bool IsFadingOut { get; private set; }
    public PlayMode Mode { get; set; } = PlayMode.Sequential;
    public AudioQuality Quality { get; set; } = AudioQuality.ExHigh;
    public int PauseFadeMs { get; set; } = 650;
    public bool NetworkStreamingUnsupported => false;

    public double Volume
    {
        get => _targetVolume;
        set
        {
            _targetVolume = Math.Clamp(value, 0.0, 1.0);
            if (!IsFadingOut)
                _engine.Volume = _targetVolume;
        }
    }

    public bool IsMuted
    {
        get => _engine.IsMuted;
        set => _engine.IsMuted = value;
    }

    public TimeSpan Position => _engine.Position;
    public TimeSpan Duration
    {
        get
        {
            var d = _engine.Duration;
            return d > TimeSpan.Zero ? d : TimeSpan.FromMilliseconds(CurrentTrack?.DurationMs ?? 0);
        }
    }

    public event Action<TrackItem>? TrackChanged;
    public event Action<TrackItem, int>? TrackFinished;
    public event Action<bool>? PlayStateChanged;
    public event Action<TimeSpan, TimeSpan>? PositionUpdated;
    public event Action<string>? PlaybackError;
    public event Action<TrackItem>? RequestPlayTrack;
    public event Action<TrackItem>? GaplessTrackAdvanced;
    public event Action<TrackItem>? RequestNextPrefetch;
    public event Action<TrackItem, string>? StreamPlaybackFailed;
    public event Action<TrackItem, TimeSpan>? StreamReconnectRequested;

    public AudioPlayerService()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _engine.Volume = _targetVolume;

        _engine.TrackFinished += (track, secs) =>
        {
            _dispatcher.BeginInvoke(() => TrackFinished?.Invoke(track, secs));
        };

        _engine.GaplessAdvanced += nextTrack =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                _prefetchTriggeredForTrackId = 0;
                foreach (var t in _queue) t.IsPlaying = false;
                var idx = _queue.FindIndex(t => t.Id == nextTrack.Id);
                if (idx >= 0)
                {
                    _currentIndex = idx;
                    _queue[idx].IsPlaying = true;
                }
                else
                {
                    nextTrack.IsPlaying = true;
                }

                IsPlaying = true;
                if (!_uiUpdatesSuspended)
                    _timer?.Start();

                PositionUpdated?.Invoke(TimeSpan.Zero, Duration);
                TrackChanged?.Invoke(nextTrack);
                PlayStateChanged?.Invoke(true);
                GaplessTrackAdvanced?.Invoke(nextTrack);
            });
        };

        _engine.StreamStalledOrDropped += (track, resumePos) =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (!IsPlaying || CurrentTrack == null || CurrentTrack.Id != track.Id)
                    return;

                // 保持播放态并锁住进度条显示，交由上层按原秒数自动重连续播（绝不直接停掉）
                _pendingSeekTarget = resumePos;
                _seekHoldUntil = DateTime.UtcNow.AddSeconds(15);
                _reconnectSignaledForCurrentStall = true;
                _lastPosAdvanceTickMs = Environment.TickCount64;
                StreamReconnectRequested?.Invoke(track, resumePos);
            });
        };

        _engine.TrackEndedWithoutNext += _ =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                IsPlaying = false;
                _timer?.Stop();
                PlayStateChanged?.Invoke(false);

                var next = GetNextTrack(manual: false);
                if (next != null)
                    RequestPlayTrack?.Invoke(next);
            });
        };

        _engine.PlaybackFailed += (track, url, err) =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                IsPlaying = false;
                _timer?.Stop();
                PlayStateChanged?.Invoke(false);
                if (!string.IsNullOrEmpty(url) &&
                    (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                {
                    StreamPlaybackFailed?.Invoke(track, url);
                }
                else
                {
                    PlaybackError?.Invoke(err);
                }
            });
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) =>
        {
            if (!IsPlaying || CurrentTrack == null)
                return;

            var pos = _engine.Position;
            var dur = Duration;

            if (_pendingSeekTarget is { } target)
            {
                if (Math.Abs((pos - target).TotalSeconds) < 1.2 || DateTime.UtcNow > _seekHoldUntil)
                    _pendingSeekTarget = null;
                else
                    pos = target;
            }

            if (!_uiUpdatesSuspended)
                PositionUpdated?.Invoke(pos, dur);

            // 弱网半开连接看门狗：在线播放期间若进度连续 8 秒完全停滞且未到曲尾，自动触发断点续连
            if (!_engine.CurrentIsLocalFile && !IsFadingOut && _pendingSeekTarget == null && dur.TotalSeconds > 10.0 && pos.TotalSeconds < dur.TotalSeconds - 3.0)
            {
                long nowTick = Environment.TickCount64;
                if (Math.Abs(pos.TotalSeconds - _lastObservedPosSec) > 0.02)
                {
                    _lastObservedPosSec = pos.TotalSeconds;
                    _lastPosAdvanceTickMs = nowTick;
                    _reconnectSignaledForCurrentStall = false;
                }
                else if (!_reconnectSignaledForCurrentStall && _lastPosAdvanceTickMs > 0 && nowTick - _lastPosAdvanceTickMs >= 8000)
                {
                    _reconnectSignaledForCurrentStall = true;
                    _lastPosAdvanceTickMs = nowTick;
                    DiagnosticLogger.Warn("AudioPlayer", $"Playback stalled for 8s at {pos.TotalSeconds:F1}s, requesting reconnect: {CurrentTrack.Name}");
                    StreamReconnectRequested?.Invoke(CurrentTrack, pos);
                }
            }
            else
            {
                _lastObservedPosSec = pos.TotalSeconds;
                _lastPosAdvanceTickMs = Environment.TickCount64;
            }

            // 剩余 <= 14s 按需延迟拿链 + 预热下一首解码句柄（防防盗链过期，内存增量 < 1MB）
            if (dur.TotalSeconds > 18 && CurrentTrack != null && _prefetchTriggeredForTrackId != CurrentTrack.Id)
            {
                double remaining = (dur - pos).TotalSeconds;
                if (remaining <= 14.0 && remaining > 0.5)
                {
                    _prefetchTriggeredForTrackId = CurrentTrack.Id;
                    var next = PeekNextTrack(1);
                    if (next != null && !_engine.HasPreloaded(next.Id))
                        RequestNextPrefetch?.Invoke(next);
                }
            }
        };
    }

    public int RemainingCount => _currentIndex < 0 ? 0 : Math.Max(0, _queue.Count - 1 - _currentIndex);

    public void SetQueueAndSelect(IEnumerable<TrackItem> tracks, TrackItem selected)
    {
        foreach (var t in _queue) t.IsPlaying = false;
        _queue = tracks.ToList();
        _currentIndex = _queue.FindIndex(t => t.Id == selected.Id);
        if (_currentIndex < 0 && _queue.Count > 0)
            _currentIndex = 0;
        _engine.ClearPreload();
        _prefetchTriggeredForTrackId = 0;
    }

    public void AppendToQueue(IEnumerable<TrackItem> tracks)
    {
        var existingIds = _queue.Select(t => t.Id).ToHashSet();
        foreach (var t in tracks)
        {
            if (existingIds.Add(t.Id))
                _queue.Add(t);
        }
    }

    /// <summary>将指定曲目插入到当前播放曲目的紧后一位（下一首播放），并清除旧的无缝预加载流。</summary>
    public bool InsertNext(TrackItem track)
    {
        if (track == null) return false;
        if (_queue.Count == 0 || _currentIndex < 0 || _currentIndex >= _queue.Count)
        {
            _queue.Add(track);
            _currentIndex = 0;
            return false; // 之前队列为空，调用方可直接起播
        }

        if (_queue[_currentIndex].Id == track.Id)
            return true;

        int existingIdx = _queue.FindIndex(t => t.Id == track.Id);
        if (existingIdx >= 0)
        {
            _queue.RemoveAt(existingIdx);
            if (existingIdx < _currentIndex)
                _currentIndex--;
        }

        int insertAt = Math.Min(_currentIndex + 1, _queue.Count);
        _queue.Insert(insertAt, track);
        _engine.ClearPreload();
        _prefetchTriggeredForTrackId = 0;
        return true;
    }

    public void SetBackgroundMode(bool isMinimized, bool keepLyricTicks = false)
    {
        _uiUpdatesSuspended = isMinimized && !keepLyricTicks;
        // 最小化且无需桌面歌词时降为 1 秒低频 tick；开启桌面歌词时保持 150ms 轻量节拍兼顾省电与歌词精准同步
        _timer.Interval = isMinimized
            ? (keepLyricTicks ? TimeSpan.FromMilliseconds(150) : TimeSpan.FromSeconds(1))
            : TimeSpan.FromMilliseconds(50);
        if ((!isMinimized || keepLyricTicks) && IsPlaying)
            PositionUpdated?.Invoke(Position, Duration);
    }

    public void StopImmediatelyForSwitch()
    {
        CancelFadeOut();
        _pendingSeekTarget = null;
        _playCts?.Cancel();
        _engine.SilenceAndDetachCurrent();
        IsPlaying = false;
        _timer.Stop();
        PlayStateChanged?.Invoke(false);
        PositionUpdated?.Invoke(TimeSpan.Zero, TimeSpan.Zero);
    }

    public bool HasPreloadedTrack(long trackId) => _engine.HasPreloaded(trackId);

    public void PreloadNextUrl(long trackId, string url, bool isLocalFile = false)
    {
        var track = _queue.FirstOrDefault(t => t.Id == trackId);
        if (track == null || string.IsNullOrEmpty(url))
            return;

        _preloadCts?.Cancel();
        _preloadCts?.Dispose();
        _preloadCts = new CancellationTokenSource();
        var ct = _preloadCts.Token;

        _ = Task.Run(async () =>
        {
            try { await _engine.PreloadNextAsync(track, url, isLocalFile, ct).ConfigureAwait(false); }
            catch { }
        }, ct);
    }

    public void PlayUrl(TrackItem track, string url, bool isLocalFile = false, int fadeInMs = 0, TimeSpan? startPosition = null)
    {
        CancelFadeOut();
        _pendingSeekTarget = startPosition;
        _seekHoldUntil = startPosition.HasValue ? DateTime.UtcNow.AddMilliseconds(12500) : DateTime.MinValue;
        _prefetchTriggeredForTrackId = 0;
        _lastObservedPosSec = startPosition?.TotalSeconds ?? 0;
        _lastPosAdvanceTickMs = Environment.TickCount64;
        _reconnectSignaledForCurrentStall = false;

        foreach (var t in _queue) t.IsPlaying = false;
        var idx = _queue.FindIndex(t => t.Id == track.Id);
        if (idx >= 0)
        {
            _currentIndex = idx;
            _queue[idx].IsPlaying = true;
        }
        else
        {
            _queue.Add(track);
            _currentIndex = _queue.Count - 1;
            track.IsPlaying = true;
        }

        _playCts?.Cancel();
        _playCts?.Dispose();
        _playCts = new CancellationTokenSource();
        var ct = _playCts.Token;

        _engine.Volume = fadeInMs > 0 ? 0.0 : _targetVolume;
        IsPlaying = true;
        _timer.Start();

        PositionUpdated?.Invoke(startPosition ?? TimeSpan.Zero, TimeSpan.FromMilliseconds(track.DurationMs));
        TrackChanged?.Invoke(track);
        PlayStateChanged?.Invoke(true);

        _ = Task.Run(async () =>
        {
            try
            {
                bool ok = await _engine.PlayAsync(track, url, isLocalFile, startPosition: startPosition, startPlaying: true, ct).ConfigureAwait(false);
                if (ok && fadeInMs > 0 && !ct.IsCancellationRequested)
                    _ = _dispatcher.BeginInvoke(() => FadeInFromSilence(fadeInMs));
            }
            catch { }
        }, ct);
    }

    public void PauseForSwitch() => StopImmediatelyForSwitch();

    public void ResumeAfterFailedSwitch() { }

    public void FadeInFromSilence(int milliseconds = 140)
    {
        _engine.Volume = 0.0;
        _ = FadeInAsync(milliseconds);
    }

    public TrackItem? PeekNextTrack(int offset = 1)
    {
        if (_queue.Count == 0 || _currentIndex < 0)
            return null;

        if (Mode == PlayMode.SingleLoop)
            return CurrentTrack;

        if (Mode == PlayMode.Shuffle)
            return _queue.Count > 1 ? _queue[(_currentIndex + offset) % _queue.Count] : CurrentTrack;

        return _queue[(_currentIndex + offset) % _queue.Count];
    }

    public void TogglePlayPause()
    {
        if (CurrentTrack == null)
            return;

        if (IsFadingOut)
        {
            CancelFadeOut();
            IsPlaying = true;
            _engine.Resume();
            _timer.Start();
            PlayStateChanged?.Invoke(true);
            _ = FadeInAsync(220);
            return;
        }

        if (IsPlaying)
        {
            IsPlaying = false;
            _timer.Stop();
            PlayStateChanged?.Invoke(false);
            if (PauseFadeMs <= 0)
                _engine.Pause();
            else
                _ = FadeOutAndPauseAsync(PauseFadeMs);
        }
        else
        {
            // 启动恢复上次歌曲后尚未实际打开音频流时，点播放按钮直接触发联网起播
            if (!_engine.HasLoadedTrack(CurrentTrack.Id))
            {
                RequestPlayTrack?.Invoke(CurrentTrack);
                return;
            }

            CancelFadeOut();
            _engine.Volume = 0.0;
            _engine.Resume();
            IsPlaying = true;
            _timer.Start();
            PlayStateChanged?.Invoke(true);
            _ = FadeInAsync(220);
        }
    }

    private async Task FadeOutAndPauseAsync(int durationMs)
    {
        CancelFadeOut();
        _fadeCts = new CancellationTokenSource();
        var ct = _fadeCts.Token;
        IsFadingOut = true;

        double startVol = _engine.Volume;
        const int stepMs = 15;
        int steps = Math.Max(1, durationMs / stepMs);

        try
        {
            for (int i = 1; i <= steps; i++)
            {
                await Task.Delay(stepMs, ct);
                double t = (double)i / steps;
                double factor = Math.Pow(0.5 * (1.0 + Math.Cos(Math.PI * t)), 1.5);
                _engine.Volume = Math.Max(0.0, startVol * factor);
            }

            _engine.Volume = 0.0;
            if (!ct.IsCancellationRequested && !IsPlaying)
                _engine.Pause();
        }
        catch (OperationCanceledException) { }
        finally
        {
            IsFadingOut = false;
        }
    }

    private async Task FadeInAsync(int durationMs)
    {
        CancelFadeOut();
        _fadeCts = new CancellationTokenSource();
        var ct = _fadeCts.Token;

        double startVol = _engine.Volume;
        const int stepMs = 20;
        int steps = Math.Max(1, durationMs / stepMs);

        try
        {
            for (int i = 1; i <= steps; i++)
            {
                await Task.Delay(stepMs, ct);
                double t = (double)i / steps;
                double factor = 0.5 * (1.0 - Math.Cos(Math.PI * t));
                _engine.Volume = Math.Clamp(startVol + (_targetVolume - startVol) * factor, 0.0, _targetVolume);
            }
            _engine.Volume = _targetVolume;
        }
        catch (OperationCanceledException) { }
    }

    private void CancelFadeOut()
    {
        _fadeCts?.Cancel();
        _fadeCts?.Dispose();
        _fadeCts = null;
        IsFadingOut = false;
    }

    public void Seek(TimeSpan position)
    {
        if (CurrentTrack == null)
            return;
        if (position < TimeSpan.Zero) position = TimeSpan.Zero;
        if (Duration > TimeSpan.Zero && position > Duration) position = Duration;

        _pendingSeekTarget = position;
        _seekHoldUntil = DateTime.UtcNow.AddMilliseconds(900);
        _engine.Seek(position);
        PositionUpdated?.Invoke(position, Duration);
    }

    public TrackItem? GetNextTrack(bool manual = false)
    {
        if (_queue.Count == 0)
            return null;

        if (!manual && Mode == PlayMode.SingleLoop && CurrentTrack != null)
            return CurrentTrack;

        if (Mode == PlayMode.Shuffle && _queue.Count > 1)
        {
            int next;
            do { next = _rng.Next(_queue.Count); } while (next == _currentIndex);
            _currentIndex = next;
            return _queue[_currentIndex];
        }

        _currentIndex = (_currentIndex + 1) % _queue.Count;
        return _queue[_currentIndex];
    }

    public TrackItem? GetPreviousTrack()
    {
        if (_queue.Count == 0)
            return null;

        if (Mode == PlayMode.Shuffle && _queue.Count > 1)
        {
            int prev;
            do { prev = _rng.Next(_queue.Count); } while (prev == _currentIndex);
            _currentIndex = prev;
            return _queue[_currentIndex];
        }

        _currentIndex = (_currentIndex - 1 + _queue.Count) % _queue.Count;
        return _queue[_currentIndex];
    }

    public PlayMode CyclePlayMode()
    {
        Mode = Mode switch
        {
            PlayMode.Sequential => PlayMode.SingleLoop,
            PlayMode.SingleLoop => PlayMode.Shuffle,
            PlayMode.Shuffle => PlayMode.Heartbeat,
            _ => PlayMode.Sequential
        };
        _engine.ClearPreload();
        _prefetchTriggeredForTrackId = 0;
        return Mode;
    }

    public void SwitchQualityKeepingPosition(TrackItem track, string url, TimeSpan position, bool wasPlaying, bool isLocalFile = false)
    {
        CancelFadeOut();
        _playCts?.Cancel();
        _playCts?.Dispose();
        _playCts = new CancellationTokenSource();
        var ct = _playCts.Token;

        _engine.ClearPreload();
        _prefetchTriggeredForTrackId = 0;
        _engine.Volume = wasPlaying ? _targetVolume : 0.0;
        IsPlaying = wasPlaying;
        if (wasPlaying) _timer.Start(); else _timer.Stop();
        PlayStateChanged?.Invoke(wasPlaying);

        _ = Task.Run(async () =>
        {
            try { await _engine.PlayAsync(track, url, isLocalFile, position, wasPlaying, ct).ConfigureAwait(false); }
            catch { }
        }, ct);
    }

    public bool TryGetSpectrum(float[] fft128) => IsPlaying && _engine.TryGetSpectrum(fft128);

    public void Dispose()
    {
        CancelFadeOut();
        _playCts?.Cancel();
        _playCts?.Dispose();
        _preloadCts?.Cancel();
        _preloadCts?.Dispose();
        _timer.Stop();
        _engine.Dispose();
    }
}
