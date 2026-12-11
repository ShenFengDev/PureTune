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
    private Func<bool>? _preloadIsValid;
    private double _targetVolume = 0.75;
    private TimeSpan? _pendingSeekTarget;
    private DateTime _seekHoldUntil = DateTime.MinValue;
    private bool _uiUpdatesSuspended;
    private bool _disposed;
    private long _prefetchTriggeredForTrackId;
    private long _playbackGeneration;
    private long _pendingGeneration;
    private bool _playWhenReady;
    private CancellationToken _logicalRequestToken;
    private (MusicSource Source, long Id)? _logicalRequestTrack;
    private PlayMode _mode = PlayMode.Sequential;
    private double _lastObservedPosSec = -1;
    private long _lastPosAdvanceTickMs;
    private bool _reconnectSignaledForCurrentStall;
    private (MusicSource Source, long Id, TimeSpan Position)? _resumePoint;
    private long _resumeRevision;

    public TrackItem? CurrentTrack => (_currentIndex >= 0 && _currentIndex < _queue.Count) ? _queue[_currentIndex] : null;
    public IReadOnlyList<TrackItem> Queue => _queue;
    public bool IsPlaying { get; private set; }
    public bool PlayWhenReady => _playWhenReady;
    public bool IsFadingOut { get; private set; }
    public PlayMode Mode
    {
        get => _mode;
        set
        {
            if (_mode == value) return;
            _mode = value;
            InvalidatePreload();
            PlaybackOrderChanged?.Invoke();
        }
    }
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

    public TimeSpan Position
    {
        get
        {
            var track = CurrentTrack;
            if (track == null) return TimeSpan.Zero;
            if (GetResumePosition(track) is { } resumePosition) return resumePosition;
            return _engine.HasLoadedTrack(track) ? _engine.Position : TimeSpan.Zero;
        }
    }

    /// <summary>返回当前曲目尚未完成恢复的断点，身份包含音乐源，成功接入后清除。</summary>
    public TimeSpan? GetResumePosition(TrackItem track) =>
        CurrentTrack?.Source == track.Source && CurrentTrack.Id == track.Id &&
        _resumePoint is { } point && point.Source == track.Source && point.Id == track.Id
            ? point.Position : null;

    private void RememberResumePosition(TrackItem track, TimeSpan position)
    {
        _resumePoint = (track.Source, track.Id, position < TimeSpan.Zero ? TimeSpan.Zero : position);
        ++_resumeRevision;
    }

    private void ClearResumePosition()
    {
        _resumePoint = null;
        ++_resumeRevision;
        _pendingSeekTarget = null;
    }

    private void DiscardResumePositionForOtherTrack(TrackItem? track)
    {
        if (_resumePoint is { } point && (track == null || point.Source != track.Source || point.Id != track.Id))
            ClearResumePosition();
    }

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
    public event Action? PlaybackOrderChanged;
    public event Action<TrackItem, TimeSpan>? StreamReconnectRequested;

    public AudioPlayerService()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _engine.Volume = _targetVolume;

        _engine.TrackFinished += (track, secs) =>
        {
            _dispatcher.BeginInvoke(() => TrackFinished?.Invoke(track, secs));
        };

        _engine.GaplessAdvancedForPlayback += (nextTrack, generation, transition) =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (generation != _playbackGeneration || !_engine.IsCurrentTransition(transition)) return;
                ClearResumePosition();
                _prefetchTriggeredForTrackId = 0;
                foreach (var t in _queue) t.IsPlaying = false;
                var idx = _queue.FindIndex(t => t.Id == nextTrack.Id && t.Source == nextTrack.Source);
                if (idx >= 0)
                {
                    _currentIndex = idx;
                    _queue[idx].IsPlaying = true;
                }
                else
                {
                    nextTrack.IsPlaying = true;
                }

                _playWhenReady = IsPlaying = _engine.IsPlaying;
                if (IsPlaying && !_uiUpdatesSuspended)
                    _timer?.Start();

                PositionUpdated?.Invoke(TimeSpan.Zero, Duration);
                TrackChanged?.Invoke(nextTrack);
                PlayStateChanged?.Invoke(IsPlaying);
                GaplessTrackAdvanced?.Invoke(nextTrack);
            });
        };

        _engine.StreamStalledOrDroppedForPlayback += (track, resumePos, generation, transition) =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (generation != _playbackGeneration || !_engine.IsCurrentTransition(transition) ||
                    CurrentTrack?.Id != track.Id || CurrentTrack.Source != track.Source)
                    return;

                // 原生 EOF 已清除句柄；即使暂停先于 Dispatcher 消费，也要保留断点供下次手动恢复。
                // 若用户已在断流后拖动进度，保留更新后的目标而非迟到的 EOF 位置。
                resumePos = GetResumePosition(track) ?? resumePos;
                RememberResumePosition(track, resumePos);
                _pendingSeekTarget = resumePos;
                _seekHoldUntil = DateTime.UtcNow.AddSeconds(15);
                _reconnectSignaledForCurrentStall = true;
                _lastObservedPosSec = resumePos.TotalSeconds;
                _lastPosAdvanceTickMs = Environment.TickCount64;
                if (_playWhenReady && IsPlaying)
                    StreamReconnectRequested?.Invoke(track, resumePos);
            });
        };

        _engine.TrackEndedForPlayback += (_, generation, transition) =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (generation != _playbackGeneration || !_engine.IsCurrentTransition(transition)) return;
                ClearResumePosition();
                _playWhenReady = IsPlaying = false;
                _timer?.Stop();
                PlayStateChanged?.Invoke(false);

                var next = GetNextTrack(manual: false);
                if (next != null)
                    RequestPlayTrack?.Invoke(next);
            });
        };

        _engine.PlaybackFailedForPlayback += (track, url, err, generation) =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (generation != _playbackGeneration) return;
                IsPlaying = _engine.HasLoadedTrack(track) && _engine.IsPlaying;
                if (IsPlaying) _timer?.Start(); else _timer?.Stop();
                PlayStateChanged?.Invoke(IsPlaying);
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

            var pos = Position;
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
            if (!_engine.CurrentIsLocalFile && _engine.HasLoadedTrack(CurrentTrack) && _pendingGeneration == 0 && !IsFadingOut && _pendingSeekTarget == null && dur.TotalSeconds > 10.0 && pos.TotalSeconds < dur.TotalSeconds - 3.0)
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
                    RememberResumePosition(CurrentTrack, pos);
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
                    if (next != null && !_engine.HasPreloaded(next))
                        RequestNextPrefetch?.Invoke(next);
                }
            }
        };
    }

    public int RemainingCount => _currentIndex < 0 ? 0 : Math.Max(0, _queue.Count - 1 - _currentIndex);

    public void SetQueueAndSelect(IEnumerable<TrackItem> tracks, TrackItem selected)
    {
        var replacement = tracks.ToList();
        bool changed = !_queue.SequenceEqual(replacement) || CurrentTrack?.Id != selected.Id || CurrentTrack?.Source != selected.Source;
        foreach (var t in _queue) t.IsPlaying = false;
        _queue = replacement;
        _currentIndex = _queue.FindIndex(t => t.Id == selected.Id && t.Source == selected.Source);
        if (_currentIndex < 0 && _queue.Count > 0)
            _currentIndex = 0;
        DiscardResumePositionForOtherTrack(CurrentTrack);
        InvalidatePreload();
        if (changed) PlaybackOrderChanged?.Invoke();
    }

    public void AppendToQueue(IEnumerable<TrackItem> tracks)
    {
        var existingIds = _queue.Select(t => (t.Source, t.Id)).ToHashSet();
        bool changed = false;
        foreach (var t in tracks)
        {
            if (existingIds.Add((t.Source, t.Id)))
            {
                _queue.Add(t);
                changed = true;
            }
        }
        if (changed)
        {
            InvalidatePreload();
            PlaybackOrderChanged?.Invoke();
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
            InvalidatePreload();
            PlaybackOrderChanged?.Invoke();
            return false; // 之前队列为空，调用方可直接起播
        }

        if (_queue[_currentIndex].Id == track.Id && _queue[_currentIndex].Source == track.Source)
            return true;

        int existingIdx = _queue.FindIndex(t => t.Id == track.Id && t.Source == track.Source);
        if (existingIdx >= 0)
        {
            _queue.RemoveAt(existingIdx);
            if (existingIdx < _currentIndex)
                _currentIndex--;
        }

        int insertAt = Math.Min(_currentIndex + 1, _queue.Count);
        _queue.Insert(insertAt, track);
        InvalidatePreload();
        PlaybackOrderChanged?.Invoke();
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
        ClearResumePosition();
        ++_playbackGeneration;
        _pendingGeneration = 0;
        _playWhenReady = false;
        _logicalRequestTrack = null;
        _playCts?.Cancel();
        InvalidatePreload();
        _engine.SilenceAndDetachCurrent();
        IsPlaying = false;
        _timer.Stop();
        PlayStateChanged?.Invoke(false);
        PositionUpdated?.Invoke(TimeSpan.Zero, TimeSpan.Zero);
    }

    public bool HasPreloadedTrack(long trackId) => _engine.HasPreloaded(trackId);
    public bool HasPreloadedTrack(TrackItem track) => _engine.HasPreloaded(track);

    public void PreloadNextUrl(long trackId, string url, bool isLocalFile = false)
    {
        var track = _queue.FirstOrDefault(t => t.Id == trackId);
        if (track != null) PreloadNextUrl(track, url, isLocalFile);
    }

    public void PreloadNextUrl(TrackItem track, string url, bool isLocalFile = false, Func<bool>? isValid = null)
    {
        if (string.IsNullOrEmpty(url) || isValid?.Invoke() == false)
            return;

        _preloadCts?.Cancel();
        _preloadCts?.Dispose();
        _preloadCts = new CancellationTokenSource();
        var ct = _preloadCts.Token;
        _preloadIsValid = isValid;
        _ = PreloadAsync();

        async Task PreloadAsync()
        {
            // 同步进入引擎，先捕获预加载代次，再把原生开流移到后台。
            try { await _engine.PreloadNextAsync(track, url, isLocalFile, ct, isValid); }
            catch (OperationCanceledException) { }
        }
    }

    public void PlayUrl(TrackItem track, string url, bool isLocalFile = false, int fadeInMs = 0,
        Func<bool>? isValid = null, TimeSpan? startPosition = null) =>
        _ = PlayUrlAsync(track, url, isLocalFile, fadeInMs, isValid, startPosition: startPosition);

    // 兼容上游将恢复位置作为第五个参数传入的调用。
    public void PlayUrl(TrackItem track, string url, bool isLocalFile, int fadeInMs, TimeSpan? position) =>
        _ = PlayUrlAsync(track, url, isLocalFile, fadeInMs, startPosition: position);

    public async Task<bool> PlayUrlAsync(TrackItem track, string url, bool isLocalFile = false, int fadeInMs = 0,
        Func<bool>? isValid = null, CancellationToken cancellationToken = default, TimeSpan? startPosition = null)
    {
        _dispatcher.VerifyAccess();
        cancellationToken.ThrowIfCancellationRequested();
        CancelFadeOut();
        DiscardResumePositionForOtherTrack(track);
        startPosition ??= GetResumePosition(track);
        if (startPosition is { } resumePosition) RememberResumePosition(track, resumePosition);
        _pendingSeekTarget = startPosition;
        _seekHoldUntil = startPosition.HasValue ? DateTime.UtcNow.AddMilliseconds(12500) : DateTime.MinValue;
        _prefetchTriggeredForTrackId = 0;
        _lastObservedPosSec = startPosition?.TotalSeconds ?? 0;
        _lastPosAdvanceTickMs = Environment.TickCount64;
        _reconnectSignaledForCurrentStall = false;

        foreach (var t in _queue) t.IsPlaying = false;
        var idx = _queue.FindIndex(t => t.Id == track.Id && t.Source == track.Source);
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

        var (generation, ct) = BeginPlayRequest(track, true, cancellationToken);
        _engine.Volume = fadeInMs > 0 ? 0.0 : _targetVolume;
        IsPlaying = false;
        _timer.Stop();
        PositionUpdated?.Invoke(startPosition ?? TimeSpan.Zero, TimeSpan.FromMilliseconds(track.DurationMs));
        TrackChanged?.Invoke(track);
        PlayStateChanged?.Invoke(false);
        return await AttachAsync(track, url, isLocalFile, startPosition, fadeInMs, isValid, generation, ct);
    }

    private (long Generation, CancellationToken Token) BeginPlayRequest(TrackItem track, bool startPlaying, CancellationToken cancellationToken)
    {
        // PrepareAsync 的修订重试使用同一外部 token；保留该逻辑请求中最新的暂停/恢复意图。
        var identity = (track.Source, track.Id);
        bool retry = cancellationToken.CanBeCanceled && cancellationToken == _logicalRequestToken && _logicalRequestTrack == identity;
        if (!retry) _playWhenReady = startPlaying;
        _logicalRequestToken = cancellationToken;
        _logicalRequestTrack = identity;
        _playCts?.Cancel();
        _playCts?.Dispose();
        _playCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _pendingGeneration = ++_playbackGeneration;
        return (_pendingGeneration, _playCts.Token);
    }

    private async Task<bool> AttachAsync(TrackItem track, string url, bool isLocalFile, TimeSpan? position, int fadeInMs,
        Func<bool>? isValid, long generation, CancellationToken ct)
    {
        long resumeRevision = _resumeRevision;
        bool Valid() => generation == Interlocked.Read(ref _playbackGeneration) && isValid?.Invoke() != false;
        bool ok;
        try
        {
            // 直接在 Dispatcher 上启动，令引擎登记初始意图；等待原生开流后仍回到 UI 消费结果。
            ok = await _engine.PlayAsync(track, url, isLocalFile, position, _playWhenReady, ct, Valid, generation);
        }
        catch (OperationCanceledException) { ok = false; }
        if (generation != _playbackGeneration) return false;

        _pendingGeneration = 0;
        // 取消的半开连接可能仍保留旧句柄；只有本次开流持有的断点才可被消费。
        if (resumeRevision == _resumeRevision && (ok || _engine.HasLoadedTrack(track))) ClearResumePosition();
        IsPlaying = _engine.HasLoadedTrack(track) && _engine.IsPlaying;
        if (IsPlaying) _timer.Start(); else _timer.Stop();
        PlayStateChanged?.Invoke(IsPlaying);
        if (ok && fadeInMs > 0 && _playWhenReady) FadeInFromSilence(fadeInMs);
        return ok;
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

        if (_pendingGeneration != 0)
        {
            CancelFadeOut();
            _playWhenReady = !_playWhenReady;
            if (_playWhenReady)
            {
                _engine.Volume = _targetVolume;
                _engine.Resume();
            }
            else _engine.Pause();
            IsPlaying = _playWhenReady && _engine.HasLoadedTrack(CurrentTrack);
            if (IsPlaying) _timer.Start(); else _timer.Stop();
            PlayStateChanged?.Invoke(IsPlaying);
            return;
        }

        if (IsFadingOut)
        {
            CancelFadeOut();
            _playWhenReady = true;
            if (!_engine.HasLoadedTrack(CurrentTrack) || GetResumePosition(CurrentTrack).HasValue)
            {
                _engine.SetPlaybackIntent(true);
                RequestPlayTrack?.Invoke(CurrentTrack);
                return;
            }
            IsPlaying = true;
            _engine.Resume();
            _timer.Start();
            PlayStateChanged?.Invoke(true);
            _ = FadeInAsync(220);
            return;
        }

        if (IsPlaying)
        {
            _playWhenReady = false;
            _engine.SetPlaybackIntent(false);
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
            if (!_engine.HasLoadedTrack(CurrentTrack) || GetResumePosition(CurrentTrack).HasValue)
            {
                CancelFadeOut();
                _playWhenReady = true;
                _engine.SetPlaybackIntent(true);
                RequestPlayTrack?.Invoke(CurrentTrack);
                return;
            }

            CancelFadeOut();
            _engine.Volume = 0.0;
            _engine.Resume();
            _playWhenReady = true;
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

        if (_pendingGeneration != 0 || !_engine.HasLoadedTrack(CurrentTrack) || GetResumePosition(CurrentTrack).HasValue)
            RememberResumePosition(CurrentTrack, position);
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
            DiscardResumePositionForOtherTrack(CurrentTrack);
            return _queue[_currentIndex];
        }

        _currentIndex = (_currentIndex + 1) % _queue.Count;
        DiscardResumePositionForOtherTrack(CurrentTrack);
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
            DiscardResumePositionForOtherTrack(CurrentTrack);
            return _queue[_currentIndex];
        }

        _currentIndex = (_currentIndex - 1 + _queue.Count) % _queue.Count;
        DiscardResumePositionForOtherTrack(CurrentTrack);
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
        return Mode;
    }

    /// <summary>取消旧预加载；手动切歌可保留目标曲目的热切句柄。</summary>
    public void InvalidatePreload(TrackItem? preserveTrack = null)
    {
        _preloadCts?.Cancel();
        _engine.ClearPreload(preserveTrack);
        _prefetchTriggeredForTrackId = 0;
    }

    public void InvalidateStalePreload()
    {
        bool invalidPending = _preloadIsValid?.Invoke() == false;
        if (invalidPending) _preloadCts?.Cancel();
        if (_engine.ClearInvalidPreload() || invalidPending) _prefetchTriggeredForTrackId = 0;
    }

    public void SwitchQualityKeepingPosition(TrackItem track, string url, TimeSpan position, bool wasPlaying, bool isLocalFile = false, Func<bool>? isValid = null) =>
        _ = SwitchQualityKeepingPositionAsync(track, url, position, wasPlaying, isLocalFile, isValid);

    public async Task<bool> SwitchQualityKeepingPositionAsync(TrackItem track, string url, TimeSpan position, bool wasPlaying,
        bool isLocalFile = false, Func<bool>? isValid = null, CancellationToken cancellationToken = default)
    {
        _dispatcher.VerifyAccess();
        cancellationToken.ThrowIfCancellationRequested();
        CancelFadeOut();
        DiscardResumePositionForOtherTrack(track);
        RememberResumePosition(track, position);
        var (generation, ct) = BeginPlayRequest(track, wasPlaying, cancellationToken);
        _engine.ClearInvalidPreload();
        _prefetchTriggeredForTrackId = 0;
        _engine.Volume = _targetVolume;
        return await AttachAsync(track, url, isLocalFile, position, 0, isValid, generation, ct);
    }

    public bool TryGetSpectrum(float[] fft128) => IsPlaying && _engine.TryGetSpectrum(fft128);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearResumePosition();
        _playWhenReady = false;
        ++_playbackGeneration;
        _pendingGeneration = 0;
        IsPlaying = false;
        CancelFadeOut();
        _playCts?.Cancel();
        _playCts?.Dispose();
        _preloadCts?.Cancel();
        _preloadCts?.Dispose();
        _timer.Stop();
        _engine.Dispose();
    }
}
