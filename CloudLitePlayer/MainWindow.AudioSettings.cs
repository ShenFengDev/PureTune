using System.Windows;
using System.Windows.Controls;
using System.IO;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private CancellationTokenSource? _qualityChangeCts;
    private CancellationTokenSource? _startingTrackCts;
    private int _qualityRevision;

    private void SettingsQuality_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string tag ||
            !Enum.TryParse<MusicSource>(tag, out var source)) return;
        _qualityPopupSource = source;
        QualityPopup.PlacementTarget = button;
        QualityPopup.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        UpdateQualityPopupForSource(source);
        QualityPopup.IsOpen = true;
    }

    private void RefreshQualitySettings()
    {
        SettingsNeteaseQualityBtn.Content = GetPreferredQuality(MusicSource.Netease).ToDisplayName() + " ›";
        SettingsQQQualityBtn.Content = GetPreferredQuality(MusicSource.QQ).ToDisplayName(MusicSource.QQ) + " ›";
        var track = _player.CurrentTrack;
        if (track == null)
        {
            SettingsQualityStatusText.Text = "两个音源分别保存偏好，重新打开后继续使用。";
            return;
        }
        string source = track.Source == MusicSource.QQ ? "QQ 音乐" : "网易云音乐";
        string actual = _actualQualityTrackId == track.Id && _actualTrackQuality is { } quality
            ? quality.ToDisplayName(track.Source) : "待音源确认";
        SettingsQualityStatusText.Text = $"{source} · 目标：{GetPreferredQuality(track.Source).ToDisplayName(track.Source)} · 实际：{actual}";
    }

    private void QualityOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } ||
            !Enum.TryParse<AudioQuality>(tag, out var quality) || !Enum.IsDefined(quality)) return;
        var source = _qualityPopupSource;
        if (source == MusicSource.QQ && quality == AudioQuality.Higher) quality = AudioQuality.ExHigh;
        bool changed = GetPreferredQuality(source) != quality;
        QualityPopup.IsOpen = false;
        if (source == MusicSource.QQ) _settings.QQQuality = quality;
        else _settings.Quality = quality;
        if (_activeSource == source) _player.Quality = quality;
        AppSettingsService.Save(_settings);
        UpdateQualityBadgeTexts();
        UpdateQualityPopupForSource(source);
        if (!changed) return;

        bool affectsCurrentTrack = _player.CurrentTrack?.Source == source;
        if (affectsCurrentTrack)
        {
            ++_qualityRevision;
            _qualityChangeCts?.Cancel();
        }
        ++_prefetchRevision;
        _prefetchedUrl = null;
        _audioPrefetchCts?.Cancel();
        _audioPrefetchId = 0;
        _bufferedAudio.Clear();
        _player.InvalidatePreload();
        // 首次起播仍由 PlayTrackAsync 独占提交；它会发现新偏好并重新取链。
        if (_startingTrackCts != null && ReferenceEquals(_startingTrackCts, _playTrackCts)) return;
        if (_player.CurrentTrack is TrackItem track && track.Source == source)
            _ = ApplyQualityToCurrentTrackAsync(quality, source);
        else
            ShowToast($"已保存{(source == MusicSource.QQ ? "QQ 音乐" : "网易云音乐")}目标音质：{quality.ToDisplayName(source)}");
    }

    private async Task ApplyQualityToCurrentTrackAsync(AudioQuality quality, MusicSource source)
    {
        if (_player.CurrentTrack is not TrackItem track || track.Source != source) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_playTrackCts?.Token ?? CancellationToken.None);
        _qualityChangeCts = cts;
        var ct = cts.Token;
        int revision = _qualityRevision;
        bool IsCurrent() => !ct.IsCancellationRequested && revision == _qualityRevision &&
            ReferenceEquals(_player.CurrentTrack, track) && GetPreferredQuality(source) == quality;
        string target = quality.ToDisplayName(source);
        try
        {
            var (url, actual, error) = await ResolvePlayUrlAsync(track, quality, ct);
            if (!IsCurrent()) return;
            if (string.IsNullOrEmpty(url))
            {
                ShowToast(error ?? $"《{track.Name}》暂无可播音质，已保存目标「{target}」，继续当前播放");
                return;
            }

            string playbackUrl = url;
            bool local = _player.NetworkStreamingUnsupported;
            if (local)
            {
                var file = url.Contains("qq.com", StringComparison.OrdinalIgnoreCase)
                    ? await _qq.DownloadAudioToTempFileAsync(url, track.Id, ct)
                    : await _api.DownloadAudioToTempFileAsync(url, track.Id, ct);
                if (!IsCurrent()) return;
                if (string.IsNullOrEmpty(file) || !File.Exists(file))
                {
                    ShowToast($"音质缓冲失败，已保存目标「{target}」，继续当前播放");
                    return;
                }
                playbackUrl = file;
                _bufferedAudio[track.Id] = file;
            }
            // 在真正换源时读取进度，保留取链期间的正常播放与暂停操作。
            var position = _player.Position;
            bool playing = _player.IsPlaying;
            _player.SwitchQualityKeepingPosition(track, playbackUrl, position, playing, local);
            _actualQualityTrackId = track.Id;
            _actualTrackQuality = actual;
            UpdateQualityBadgeTexts();
            string result = actual is { } granted ? granted.ToDisplayName(source) : "音源未报告";
            ShowToast(actual is { } q && q < quality
                ? $"目标「{target}」已保存，本曲使用「{result}」（账号权益或曲目缺档）"
                : $"音质已应用 · 目标：{target} · 实际：{result}");
            _ = PrefetchNextTrackUrlAsync();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (IsCurrent()) ShowToast($"切换音质失败：{ex.Message}；目标「{target}」已保存，继续当前播放");
        }
        finally
        {
            if (ReferenceEquals(_qualityChangeCts, cts)) _qualityChangeCts = null;
        }
    }
}
