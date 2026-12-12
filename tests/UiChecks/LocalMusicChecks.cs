using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static partial class Program
{
    private const BindingFlags StaticMembers = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static void CheckLocalResolution(WindowFixture fixture)
    {
        using var files = new LocalFiles();
        var path = files.WriteWave("中文 现场 #1.wav", seconds: 2);
        var track = LocalTrack(path);
        var key = Result(fixture.Window, "CapturePlaybackKey", track)!;
        var before = File.ReadAllBytes(path);
        foreach (var forceRefresh in new[] { false, true })
        {
            var resolution = AwaitObject(Result(fixture.Window, "ResolvePlayUrlAsync", track, key,
                CancellationToken.None, forceRefresh)!);
            Check((string?)Property(resolution!, "Url") == path,
                "local resolution preserves Chinese, spaces and # as a filesystem path");
            Check(Property(resolution!, "Error") == null && Equals(Property(resolution!, "Key"), key),
                "local resolution keeps its captured identity without a cloud error");
            Check(Property(resolution!, "ActualQuality") == null,
                "local resolution does not claim a cloud-granted quality");
        }
        Check(File.ReadAllBytes(path).SequenceEqual(before), "resolving local playback leaves original audio unchanged");

        File.Delete(path);
        var missing = AwaitObject(Result(fixture.Window, "ResolvePlayUrlAsync", track, key,
            CancellationToken.None, false)!);
        Check(Property(missing!, "Url") == null && ((string?)Property(missing!, "Error"))?.Contains("本地") == true,
            "missing local audio returns a local-file error instead of requesting a cloud URL");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        ExpectCancellation(() => AwaitObject(Result(fixture.Window, "ResolvePlayUrlAsync", track, key,
            cancelled.Token, true)!), "cancelled local resolution observes the request token");
        Console.WriteLine("PASS local ResolvePlayUrlAsync: literal Unicode path, force refresh, missing file, cancellation; API and QQ remain null");
    }

    private static void CheckNcmResolution(WindowFixture fixture)
    {
        using var files = new LocalFiles();
        using var service = (IDisposable)Activator.CreateInstance(Field(fixture.Window, "_ncmAudio").FieldType,
            new object[] { Path.Combine(files.DirectoryPath, "decoded-cache") })!;
        Set(fixture.Window, "_ncmAudio", service);
        foreach (var format in new[] { "mpeg", "flac" })
        {
            var audio = NcmFixtures.Audio(format);
            var source = NcmFixtures.Create(Path.Combine(files.DirectoryPath, "中文 容器 #1." + format + ".ncm"), audio);
            var original = File.ReadAllBytes(source.Path);
            var track = LocalTrack(source.Path);
            var key = Result(fixture.Window, "CapturePlaybackKey", track)!;
            var resolved = AwaitObject(Result(fixture.Window, "ResolvePlayUrlAsync", track, key,
                CancellationToken.None, false)!)!;
            var playable = (string?)Property(resolved, "Url");
            Check(playable is not null && playable != source.Path && File.Exists(playable) &&
                  Path.GetExtension(playable) == (format == "flac" ? ".flac" : ".mp3"),
                "real NCM resolution returns an owned MP3/FLAC file instead of the encrypted source");
            Check(Property(resolved, "Error") == null && Property(resolved, "ActualQuality") == null &&
                  Equals(Property(resolved, "Key"), key),
                "NCM resolution preserves local identity and leaves cloud quality unset");
            Check(File.ReadAllBytes(playable!).SequenceEqual(audio) && File.ReadAllBytes(source.Path).SequenceEqual(original),
                "real NCM resolution yields exact audio bytes while preserving the original container");
            var refreshed = AwaitObject(Result(fixture.Window, "ResolvePlayUrlAsync", track, key,
                CancellationToken.None, true)!)!;
            Check((string?)Property(refreshed, "Url") == playable,
                "forced local refresh reuses the valid owned decode without an online lookup");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            ExpectCancellation(() => AwaitObject(Result(fixture.Window, "ResolvePlayUrlAsync", track, key,
                cancelled.Token, true)!), "NCM window resolution propagates cancellation");
        }
        var withoutTags = NcmFixtures.Create(Path.Combine(files.DirectoryPath, "无标签曲目.ncm"), NcmFixtures.Audio("mpeg"), metadata: null);
        var library = new LocalMusicLibraryService(Path.Combine(files.DirectoryPath, "ncm-library.json"));
        var imported = (LocalMusicImportResult)AwaitObject(library.ImportAsync(new[] { withoutTags.Path }, false))!;
        Check(imported.AddedCount == 1 && imported.Tracks[0].IsLocal && imported.Tracks[0].Name == "无标签曲目" &&
              imported.Tracks[0].DurationMs == 0,
            "production library imports valid NCM without optional metadata or duration using the filename fallback");
        var damaged = Path.Combine(files.DirectoryPath, "损坏容器.ncm");
        File.WriteAllBytes(damaged, new byte[32]);
        var invalidTrack = LocalTrack(damaged);
        var invalid = AwaitObject(Result(fixture.Window, "ResolvePlayUrlAsync", invalidTrack,
            Result(fixture.Window, "CapturePlaybackKey", invalidTrack)!, CancellationToken.None, false)!)!;
        Check(Property(invalid, "Url") == null && ((string?)Property(invalid, "Error"))?.Contains("本地音频读取失败") == true,
            "damaged NCM returns a local container error through the production window method");
        Console.WriteLine("PASS real NCM ResolvePlayUrlAsync: MP3/FLAC, exact decoded bytes, original preservation, cache reuse, cancellation and malformed container; no HTTP clients");
    }

    private static void CheckLocalPlaybackKey(WindowFixture fixture)
    {
        var track = LocalTrack(Path.Combine(AppContext.BaseDirectory, "未创建 # 文件.wav"));
        var settings = (AppSettings)Get(fixture.Window, "_settings")!;
        var revisions = Get(fixture.Window, "_playbackRevisions")!;
        settings.Quality = AudioQuality.Master;
        settings.QQQuality = AudioQuality.HiRes;
        var initial = Result(fixture.Window, "CapturePlaybackKey", track)!;
        Check(Equals(Property(initial, "Source"), MusicSource.Local) && Equals(Property(initial, "Id"), track.Id),
            "local playback key carries the real local source and stable ID");
        Check((long)Property(initial, "NeteaseSessionRevision")! < 0 && (int)Property(initial, "NeteaseFallbackRevision")! < 0,
            "local playback key has no NetEase session or fallback dependency");
        Check((bool)Result(fixture.Window, "IsPlaybackCurrent", initial)!,
            "local validity checks operate while both HTTP clients are absent");

        settings.Quality = AudioQuality.Standard;
        settings.QQQuality = AudioQuality.Master;
        Call(revisions, "Advance", MusicSource.Netease);
        Call(revisions, "Advance", MusicSource.QQ);
        var afterOnlineChange = Result(fixture.Window, "CapturePlaybackKey", track)!;
        Check(Equals(initial, afterOnlineChange) && (bool)Result(fixture.Window, "IsPlaybackCurrent", initial)!,
            "changing both online quality preferences and revisions leaves the local playback key current");
        Call(revisions, "Advance", MusicSource.Local);
        Check(!(bool)Result(fixture.Window, "IsPlaybackCurrent", initial)!,
            "a local revision invalidates the old local playback key");
        Check(!Equals(initial, Result(fixture.Window, "CapturePlaybackKey", track)),
            "the next local preparation captures its new revision");
        Console.WriteLine("PASS local CapturePlaybackKey/IsPlaybackCurrent: independent online quality/session/revisions, local invalidation");
    }

    private static void CheckLocalSnapshots(WindowFixture fixture)
    {
        using var files = new LocalFiles();
        var path = Path.Combine(files.DirectoryPath, "中文 空格 #1.wav");
        var local = LocalTrack(path);
        local.Name = "本地曲目";
        local.Artists = "歌手甲 / 歌手乙";
        local.Album = "离线专辑";
        local.DurationMs = 125000;
        var saved = SavedTrackSnapshot.FromTrack(local);
        var payload = new AppSettings { LastTrack = saved, LastPositionSeconds = 47.25, LastPlayMode = (int)PlayMode.SingleLoop };
        var restoredSettings = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(payload))!;
        var restored = restoredSettings.LastTrack!.ToTrackItem();
        Check(restored.Source == MusicSource.Local && restored.IsLocal && restored.Id == local.Id && restored.LocalFilePath == path,
            "settings snapshot JSON roundtrip preserves local source, stable ID and literal audio path");
        Check(restored.Name == local.Name && restored.Artists == local.Artists && restored.Album == local.Album && restored.DurationMs == local.DurationMs &&
              restoredSettings.LastPositionSeconds == 47.25,
            "local settings snapshot restores metadata and resume position");
        Check(restored.ArtistList.Count == 2 && restored.ArtistList.All(artist => artist.IsLocal),
            "restored local artist rows retain their local navigation guard");

        var queue = new SavedQueueSnapshot
        {
            SourceName = "本地音乐",
            Tracks = [saved, SavedTrackSnapshot.FromTrack(Track(MusicSource.QQ, local.Id, "same ID online"))]
        };
        var restoredQueue = JsonSerializer.Deserialize<SavedQueueSnapshot>(JsonSerializer.Serialize(queue))!;
        var tracks = restoredQueue.Tracks.Select(item => item.ToTrackItem()).ToList();
        Check(restoredQueue.SourceName == "本地音乐" && tracks[0].LocalFilePath == path && tracks[1].LocalFilePath == string.Empty &&
              tracks[0].Id == tracks[1].Id && tracks[0].Source != tracks[1].Source,
            "queue JSON roundtrip distinguishes equal local/online IDs and retains only the local path");
        var legacy = JsonSerializer.Deserialize<SavedTrackSnapshot>("{\"Id\":123,\"Name\":\"legacy\"}")!.ToTrackItem();
        Check((int)MusicSource.Netease == 0 && (int)MusicSource.QQ == 1 && legacy.Source == MusicSource.Netease &&
              !legacy.IsLocal && legacy.LocalFilePath == string.Empty,
            "older JSON remains compatible with original source enum values and an absent local path");
        Check(!Directory.EnumerateFileSystemEntries(files.DirectoryPath).Any(),
            "snapshot serialization never writes settings, queue files or application data");
        Console.WriteLine("PASS SavedTrackSnapshot/AppSettings/SavedQueueSnapshot: local Unicode path, metadata, resume, mixed identities, legacy JSON; memory only");
    }

    private static void CheckLocalLyrics(WindowFixture fixture)
    {
        using var files = new LocalFiles();
        var path = files.WriteWave("中文 歌词 #1.wav", seconds: 2);
        var lyricPath = Path.ChangeExtension(path, ".lrc");
        File.WriteAllText(lyricPath, "[00:02.250]第二句\n[00:01.50][00:03.5]中文第一句\n", new UTF8Encoding(false));
        var parsed = (List<LyricLine>)AwaitObject(StaticResult("LoadLocalLyricsAsync", path, CancellationToken.None)!)!;
        Check(parsed.Count == 3 && parsed[0].Text == "中文第一句" && parsed[0].Time == TimeSpan.FromMilliseconds(1500) &&
              parsed[1].Text == "第二句" && parsed[1].Time == TimeSpan.FromMilliseconds(2250) && parsed[2].Time == TimeSpan.FromMilliseconds(3500),
            "real local lyric loader finds same-name LRC and feeds multiple/sorted timestamps to the production parser");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        ExpectCancellation(() => AwaitObject(StaticResult("LoadLocalLyricsAsync", path, cancelled.Token)!),
            "local LRC read propagates cancellation");

        var local = LocalTrack(path);
        Set(fixture.Window, "_lastUiTrack", (local.Source, local.Id));
        ((AppSettings)Get(fixture.Window, "_settings")!).ShowLyricsTranslation = false;
        AwaitTask((Task)Result(fixture.Window, "LoadLyricsAsync", local, CancellationToken.None)!);
        var committed = (List<LyricLine>)Get(fixture.Window, "_lyrics")!;
        Check(committed.Count == 3 && committed.All(line => !line.ShowTranslation),
            "real MainWindow lyric loading commits local lines and applies translation preference with no API clients");
        Set(fixture.Window, "_lastUiTrack", (MusicSource.QQ, local.Id));
        AwaitTask((Task)Result(fixture.Window, "LoadLyricsAsync", local, CancellationToken.None)!);
        Check(ReferenceEquals(committed, Get(fixture.Window, "_lyrics")),
            "a stale local lyric request cannot overwrite a different source at the same ID");
        Set(fixture.Window, "_lastUiTrack", (local.Source, local.Id));
        ExpectCancellation(() => AwaitTask((Task)Result(fixture.Window, "LoadLyricsAsync", local, cancelled.Token)!),
            "MainWindow local lyrics propagate cancellation without replacing current lines");
        Check(ReferenceEquals(committed, Get(fixture.Window, "_lyrics")), "cancelled local lyrics keep the committed list");

        File.Delete(lyricPath);
        var missing = (List<LyricLine>)AwaitObject(StaticResult("LoadLocalLyricsAsync", path, CancellationToken.None)!)!;
        Check(missing.Count == 0, "missing same-name LRC returns an empty list");
        AwaitTask((Task)Result(fixture.Window, "LoadLyricsAsync", local, CancellationToken.None)!);
        Check(((List<LyricLine>)Get(fixture.Window, "_lyrics")!).Count == 0 &&
              fixture.Control<Button>("LyricsTranslationBtn").Visibility == Visibility.Collapsed,
            "loading a local track without lyrics clears previous lines and its translation affordance");
        File.WriteAllText(lyricPath, new string('x', 2 * 1024 * 1024 + 1));
        Check(((List<LyricLine>)AwaitObject(StaticResult("LoadLocalLyricsAsync", path, CancellationToken.None)!)!).Count == 0,
            "oversized local lyric files are bounded and ignored");
        Console.WriteLine("PASS real local lyrics: Unicode sidecar, production LRC parser, commit identity, cancellation, missing and oversized file");
    }

    private static void CheckLocalMusicPage(WindowFixture fixture)
    {
        using var files = new LocalFiles();
        var storage = Path.Combine(files.DirectoryPath, "isolated-library.json");
        Set(fixture.Window, "_localMusicLibrary", new LocalMusicLibraryService(storage));
        Set(fixture.Window, "_activeSource", MusicSource.QQ);
        AwaitTask((Task)Result(fixture.Window, "OpenLocalMusicAsync")!);
        Check((string)Get(fixture.Window, "_activeViewKey")! == "local_music" &&
              fixture.Control<TextBlock>("ViewTitleText").Text == "本地音乐" &&
              fixture.Control<TextBlock>("ViewCategoryBadgeText").Text == "本地音乐 · 离线曲库",
            "real local navigation renders the local title/category independently of the selected online source");
        Check(fixture.Control<WrapPanel>("LocalMusicToolbar").Visibility == Visibility.Visible &&
              fixture.Control<StackPanel>("LocalMusicEmptyState").Visibility == Visibility.Visible,
            "empty local library exposes folder/file import and the actual empty state");
        var expanded = fixture.Control<Button>("NavLocalMusicBtn");
        var compact = fixture.Control<Button>("CompactLocalMusicBtn");
        Check(expanded.Visibility == Visibility.Visible && compact.Visibility == Visibility.Visible &&
              expanded.Background is not null && compact.Background is not null,
            "both production sidebar local entries stay present and receive active resource backgrounds under QQ");
        Check(fixture.Control<Button>("NavCloudDiskBtn").Visibility == Visibility.Collapsed,
            "QQ-only navigation state hides cloud disk without hiding the local entry");
        Check(!File.Exists(storage), "opening an empty isolated local library does not create an index");

        var path = files.WriteWave("本地 页面 #1.wav", seconds: 2);
        AwaitTask((Task)Result(fixture.Window, "ImportLocalMusicAsync", new[] { path }, false)!);
        var displayed = fixture.Control<ListBox>("TracksListBox").ItemsSource!.Cast<TrackItem>().ToList();
        Check(displayed.Count == 1 && displayed[0].Source == MusicSource.Local && displayed[0].LocalFilePath == path,
            "real import handler publishes the service result to the real XAML track list");
        Check(fixture.Control<TextBlock>("LocalMusicImportStatus").Text.Contains("已添加 1 首") && File.Exists(storage) && File.Exists(path),
            "real import handler reports success and persists only its isolated index while retaining audio");
        Check(fixture.Control<Button>("AddLocalFolderBtn").IsEnabled && fixture.Control<Button>("AddLocalFilesBtn").IsEnabled &&
              fixture.Control<StackPanel>("LocalMusicEmptyState").Visibility == Visibility.Collapsed,
            "import completion restores controls and removes the empty state");
        Check(new LocalMusicLibraryService(storage).LoadAsync().GetAwaiter().GetResult().Single().LocalFilePath == path,
            "a fresh production service reloads the real page import from its isolated JSON index");

        fixture.Select(displayed[0], displayed);
        Call(fixture.Window, "OnTrackChanged", displayed[0]);
        Check((string?)fixture.Control<Button>("BigQualityBadge").Content == "本地原音质" &&
              fixture.Control<TextBlock>("SettingsQualityStatusText").Text.Contains("本地音乐"),
            "real local track change renders local quality without cloud-account dependencies");
        Call(fixture.Window, "QualityBtn_Click", fixture.Control<Button>("BigQualityBadge"), new RoutedEventArgs());
        Check(!fixture.Control<System.Windows.Controls.Primitives.Popup>("QualityPopup").IsOpen,
            "the local current-track quality button leaves the cloud quality popup closed");

        Set(fixture.Window, "_activeViewKey", "discover");
        Call(fixture.Window, "UpdateNavIndicators");
        Check(fixture.Control<WrapPanel>("LocalMusicToolbar").Visibility == Visibility.Collapsed &&
              fixture.Control<StackPanel>("LocalMusicEmptyState").Visibility == Visibility.Collapsed,
            "leaving the local page clears both local-only controls");
        Console.WriteLine("PASS real local page: navigation/resource interaction, empty state, import/persistence, local track quality and page exit; isolated files only");
    }

    private static void CheckLocalDurationBounds(WindowFixture fixture)
    {
        using var files = new LocalFiles();
        var storage = Path.Combine(files.DirectoryPath, "duration-library.json");
        var present = files.WriteWave("异常时长.wav", 1);
        var missing = Path.Combine(files.DirectoryPath, "暂时失联.wav");
        File.WriteAllText(storage, JsonSerializer.Serialize(new
        {
            version = 1,
            tracks = new[]
            {
                new { path = present, name = "异常时长", durationMs = long.MaxValue },
                new { path = missing, name = "暂时失联", durationMs = long.MaxValue }
            }
        }));
        var indexBytes = File.ReadAllBytes(storage);
        Set(fixture.Window, "_localMusicLibrary", new LocalMusicLibraryService(storage));
        AwaitTask((Task)Result(fixture.Window, "OpenLocalMusicAsync")!);
        var rows = fixture.Control<ListBox>("TracksListBox").ItemsSource!.Cast<TrackItem>().ToList();
        Check(rows.Count == 2 && rows.All(track => track.DurationMs == TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond),
            "numeric corruption is bounded while present and temporarily missing indexed rows stay visible");
        Check(fixture.Control<TextBlock>("ViewSubtitleText").Text.Contains("总时长") &&
              !fixture.Control<TextBlock>("ViewSubtitleText").Text.Contains("失败"),
            "opening a library with two extreme durations renders its list and saturating total without overflowing");
        Check(File.ReadAllBytes(storage).SequenceEqual(indexBytes), "duration rendering leaves the original index unchanged");
        fixture.Control<TextBlock>("ViewSubtitleText").Text = string.Empty;
        Call(fixture.Window, "AppendTotalDurationToSubtitle", new List<TrackItem>
        {
            new() { DurationMs = long.MaxValue }, new() { DurationMs = long.MaxValue }, new() { DurationMs = -1 }
        });
        Check(fixture.Control<TextBlock>("ViewSubtitleText").Text.Contains("总时长"),
            "total duration bounds raw long values before addition, including multiple maxima and negative values");
        Console.WriteLine("PASS local numeric corruption: bounded indexed durations, retained missing row and saturating production subtitle totals");
    }

    private static void RenderLocalMusicPage(string outputPath)
    {
        using var fixture = new WindowFixture();
        using var files = new LocalFiles();
        var library = new LocalMusicLibraryService(Path.Combine(files.DirectoryPath, "render-library.json"));
        Set(fixture.Window, "_localMusicLibrary", library);
        var paths = new[]
        {
            files.WriteWave("秋日来信 #1.wav", 183),
            files.WriteWave("城市灯火 现场版.wav", 217),
            files.WriteWave("漫长的旅途.wav", 165)
        };
        library.ImportAsync(paths, false).GetAwaiter().GetResult();
        AwaitTask((Task)Result(fixture.Window, "OpenLocalMusicAsync")!);
        Set(fixture.Window, "_lastCoverPalette", new AmbientPalette());
        ((AppSettings)Get(fixture.Window, "_settings")!).GlassIntensity = "Off";
        Call(fixture.Window, "ApplyThemePreset", "RosePaper", false);
        Call(fixture.Window, "SetSidebarCollapsed", false, false);
        var root = fixture.Control<Grid>("RootGrid");
        // Render only the actual production visual tree, with controlled imported records; never Show the window.
        fixture.Window.Content = null;
        root.Measure(new Size(1160, 740));
        root.Arrange(new Rect(0, 0, 1160, 740));
        root.UpdateLayout();
        Call(fixture.Window, "ShowTrackView", "本地音乐", "共 3 首 · 文件保留在原位置", null!);
        Call(fixture.Window, "RefreshLocalMusicView");
        fixture.Control<FrameworkElement>("MainContentContainer").BeginAnimation(UIElement.OpacityProperty, null);
        fixture.Control<FrameworkElement>("MainContentContainer").Opacity = 1;
        fixture.Control<TranslateTransform>("ContentSwitchTranslate").BeginAnimation(TranslateTransform.YProperty, null);
        fixture.Control<TranslateTransform>("ContentSwitchTranslate").Y = 0;
        root.UpdateLayout();
        var bitmap = new RenderTargetBitmap(1160, 740, 96, 96, PixelFormats.Pbgra32);
        bool settled = false;
        var settleTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        settleTimer.Tick += (_, _) => { settled = true; settleTimer.Stop(); };
        settleTimer.Start();
        PumpUntil(() => settled);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var fullPath = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        using (var stream = File.Create(fullPath)) encoder.Save(stream);
        fixture.CheckIsolation();
        Console.WriteLine($"RENDER {fullPath}: genuine production XAML, controlled local import records, no HWND/Loaded/Closing or user state");
    }

    private static TrackItem LocalTrack(string path) => new()
    {
        Source = MusicSource.Local,
        Id = LocalMusicLibraryService.GetStableId(path),
        LocalFilePath = path,
        Name = Path.GetFileNameWithoutExtension(path),
        Artists = "测试艺术家",
        Album = "测试专辑"
    };

    private static object? Property(object target, string name) => target.GetType().GetProperty(name)!.GetValue(target);

    private static object? Result(object target, string name, params object[] arguments) =>
        InvokeResult(target.GetType().GetMethod(name, InstanceMembers)!, target, arguments);

    private static object? StaticResult(string name, params object[] arguments) =>
        InvokeResult(typeof(MainWindow).GetMethod(name, StaticMembers)!, null, arguments);

    private static object? InvokeResult(MethodInfo method, object? target, object[] arguments)
    {
        try { return method.Invoke(target, arguments); }
        catch (TargetInvocationException error) when (error.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    private static void AwaitTask(Task task)
    {
        PumpUntil(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static object? AwaitObject(object taskObject)
    {
        var task = (Task)taskObject;
        AwaitTask(task);
        return task.GetType().GetProperty("Result")!.GetValue(task);
    }

    private static void ExpectCancellation(Action action, string message)
    {
        try { action(); }
        catch (OperationCanceledException) { Check(true, message); return; }
        throw new InvalidOperationException(message);
    }

    private sealed class LocalFiles : IDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(AppContext.BaseDirectory, "controlled-fixtures", Guid.NewGuid().ToString("N"));
        public LocalFiles() => Directory.CreateDirectory(DirectoryPath);

        public string WriteWave(string name, int seconds)
        {
            var path = Path.Combine(DirectoryPath, name);
            const int sampleRate = 8000;
            int dataLength = sampleRate * seconds;
            using var output = new BinaryWriter(File.Create(path), Encoding.ASCII);
            output.Write(Encoding.ASCII.GetBytes("RIFF"));
            output.Write(36 + dataLength);
            output.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            output.Write(16);
            output.Write((short)1);
            output.Write((short)1);
            output.Write(sampleRate);
            output.Write(sampleRate);
            output.Write((short)1);
            output.Write((short)8);
            output.Write(Encoding.ASCII.GetBytes("data"));
            output.Write(dataLength);
            output.Write(Enumerable.Repeat((byte)128, dataLength).ToArray());
            return path;
        }

        public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }
}
