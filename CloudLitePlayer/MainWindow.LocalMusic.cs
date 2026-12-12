using System.IO;
using System.Windows;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using Microsoft.Win32;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly LocalMusicLibraryService _localMusicLibrary = new();
    private readonly NcmAudioService _ncmAudio = new();
    private List<TrackItem> _localMusicTracks = [];
    private bool _importingLocalMusic;
    private CancellationTokenSource? _localImportCts;

    private async void NavLocalMusic_Click(object sender, RoutedEventArgs e)
    {
        await OpenLocalMusicAsync();
    }

    private async Task OpenLocalMusicAsync()
    {
        SetSidebarDrawerOpen(false);
        PushNavAction(OpenLocalMusicAsync);
        _activeViewKey = "local_music";
        _currentSourcePlaylistId = 0;
        UpdateNavIndicators();
        ShowTrackView("本地音乐", "正在读取本地曲库...");
        ReplaceCurrentTracks(_localMusicTracks);
        try
        {
            _localMusicTracks = (await _localMusicLibrary.LoadAsync()).ToList();
            if (_activeViewKey != "local_music") return;
            RefreshLocalMusicView();
        }
        catch (Exception ex)
        {
            if (_activeViewKey == "local_music")
            {
                ViewSubtitleText.Text = "读取曲库失败，可重新打开重试";
                ShowToast($"读取本地音乐失败：{ex.Message}");
            }
        }
    }

    private void RefreshLocalMusicView()
    {
        ViewSubtitleText.Text = $"共 {_localMusicTracks.Count} 首 · 文件保留在原位置";
        ReplaceCurrentTracks(_localMusicTracks);
        UpdateLocalMusicVisibility();
    }

    private void UpdateLocalMusicVisibility()
    {
        bool local = _activeViewKey == "local_music";
        if (LocalMusicToolbar != null)
            LocalMusicToolbar.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        if (LocalMusicEmptyState != null)
            LocalMusicEmptyState.Visibility = local && _allTracksInView.Count == 0 && !_importingLocalMusic
                ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void AddLocalFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_importingLocalMusic) return;
        var dialog = new OpenFolderDialog
        {
            Title = "添加音乐文件夹（包含子文件夹）",
            Multiselect = true
        };
        if (dialog.ShowDialog(this) == true)
            await ImportLocalMusicAsync(dialog.FolderNames, includeSubdirectories: true);
    }

    private async void AddLocalFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_importingLocalMusic) return;
        var dialog = new OpenFileDialog
        {
            Title = "添加本地音乐文件",
            Filter = LocalMusicLibraryService.FileDialogFilter,
            Multiselect = true,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
            await ImportLocalMusicAsync(dialog.FileNames, includeSubdirectories: false);
    }

    private async Task ImportLocalMusicAsync(IEnumerable<string> paths, bool includeSubdirectories)
    {
        if (_importingLocalMusic) return;
        _importingLocalMusic = true;
        AddLocalFolderBtn.IsEnabled = false;
        AddLocalFilesBtn.IsEnabled = false;
        LocalMusicImportStatus.Text = "正在扫描并读取歌曲信息...";
        LocalMusicImportStatus.Visibility = Visibility.Visible;
        UpdateLocalMusicVisibility();
        using var cts = new CancellationTokenSource();
        _localImportCts = cts;
        try
        {
            var result = await _localMusicLibrary.ImportAsync(paths, includeSubdirectories, cts.Token);
            _localMusicTracks = result.Tracks.ToList();
            if (_activeViewKey == "local_music") RefreshLocalMusicView();
            var parts = new List<string> { $"已添加 {result.AddedCount} 首" };
            if (result.DuplicateCount > 0) parts.Add($"重复 {result.DuplicateCount} 首");
            if (result.SkippedCount > 0) parts.Add($"跳过 {result.SkippedCount} 项");
            string summary = string.Join(" · ", parts);
            LocalMusicImportStatus.Text = summary;
            ShowToast(summary);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LocalMusicImportStatus.Text = "导入未完成，请重试";
            ShowToast($"添加本地音乐失败：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_localImportCts, cts)) _localImportCts = null;
            _importingLocalMusic = false;
            AddLocalFolderBtn.IsEnabled = true;
            AddLocalFilesBtn.IsEnabled = true;
            UpdateLocalMusicVisibility();
        }
    }

    private System.Windows.Media.Imaging.BitmapSource? _localMusicArtwork;

    private System.Windows.Media.Imaging.BitmapSource GetLocalMusicArtwork()
    {
        if (_localMusicArtwork != null) return _localMusicArtwork;
        var visual = new System.Windows.Media.DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var background = new System.Windows.Media.LinearGradientBrush(
                System.Windows.Media.Color.FromRgb(53, 64, 112),
                System.Windows.Media.Color.FromRgb(106, 88, 157), 45);
            dc.DrawRectangle(background, null, new Rect(0, 0, 400, 400));
            var note = System.Windows.Media.Geometry.Parse("M220,104 L220,260 C220,300 140,308 140,266 C140,234 188,224 204,238 L204,124 L294,100 L294,236 C294,276 216,282 216,244 C216,212 262,204 278,216 L278,136 Z");
            dc.DrawGeometry(System.Windows.Media.Brushes.White, null, note);
        }
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(400, 400, 96, 96,
            System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return _localMusicArtwork = bitmap;
    }

    private static async Task<List<LyricLine>> LoadLocalLyricsAsync(string audioPath, CancellationToken ct)
    {
        try
        {
            var lyricPath = Path.ChangeExtension(audioPath, ".lrc");
            if (!File.Exists(lyricPath) || new FileInfo(lyricPath).Length > 2 * 1024 * 1024) return [];
            return LrcParser.Parse(await File.ReadAllTextAsync(lyricPath, ct));
        }
        catch (OperationCanceledException) { throw; }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
        catch (ArgumentException) { return []; }
    }
}
