using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class Program
{
    private static int _assertions;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--id")
        {
            Console.Write(LocalMusicLibraryService.GetStableId(args[1]).ToString(CultureInfo.InvariantCulture));
            return 0;
        }
        (string Name, Func<Task> Run)[] checks =
        [
            ("empty library, path normalization, counts and unchanged audio", () => InDirectory(CheckImport)),
            ("recursive folders and skipped junctions", () => InDirectory(CheckRecursion)),
            ("persistence, detached snapshots and stable identities across processes", () => InDirectory(CheckPersistence)),
            ("container durations, Unicode tags and filename fallback", () => InDirectory(CheckMetadata)),
            ("corrupt indexes, stale files and malformed containers", () => InDirectory(CheckCorruption)),
            ("initial read failure retries without losing indexed tracks", () => InDirectory(CheckInitialReadFailure)),
            ("atomic replacement failure preserves disk and memory", () => InDirectory(CheckSaveFailure)),
            ("initial save failure and retry", () => InDirectory(CheckInitialSaveFailure)),
            ("concurrent imports and cancellation", () => InDirectory(CheckConcurrency)),
            ("NCM local decoding, optional metadata, corruption, cache and cancellation", async () => _assertions += await NcmChecks.RunAsync())
        ];
        var stopwatch = Stopwatch.StartNew();
        try
        {
            foreach (var check in checks)
            {
                await check.Run();
                Console.WriteLine($"PASS {check.Name}");
            }
            Console.WriteLine($"LocalMusicChecks: {checks.Length} groups, {_assertions} assertions passed in {stopwatch.Elapsed.TotalSeconds:F2}s.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static async Task InDirectory(Func<string, Task> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "PureTune-LocalMusicChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { await check(root); }
        finally
        {
            // Remove junctions before their targets; some Windows builds fail recursive deletion
            // after a sibling target has already disappeared.
            var pending = new Stack<string>(); pending.Push(root);
            while (pending.TryPop(out var directory))
                foreach (var child in Directory.GetDirectories(directory))
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) Directory.Delete(child);
                    else pending.Push(child);
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckImport(string root)
    {
        var service = Service(root);
        Equal(0, (await service.LoadAsync()).Count, "missing index starts empty");
        var file = AudioFixtures.Wave(Path.Combine(root, "无标签音频.wav"));
        var original = await File.ReadAllBytesAsync(file);
        var timestamp = File.GetLastWriteTimeUtc(file);
        var unsupported = Path.Combine(root, "readme.txt");
        await File.WriteAllTextAsync(unsupported, "not audio");
        var broken = Path.Combine(root, "broken.mp3");
        await File.WriteAllTextAsync(broken, "this is not a valid MPEG stream");
        string relative = Path.GetRelativePath(Environment.CurrentDirectory, file);
        var result = await service.ImportAsync([relative, file.ToUpperInvariant(), Path.Combine(root, ".", "无标签音频.wav"), "", Path.Combine(root, "missing.wav"), unsupported, broken], false);
        Equal(1, result.AddedCount, "one imported file");
        Equal(2, result.DuplicateCount, "case and dot-segment aliases deduplicated");
        Equal(4, result.SkippedCount, "empty, missing, unsupported and corrupt skipped");
        Equal(1, result.Tracks.Count, "one committed track");
        var track = result.Tracks.Single();
        Equal(Path.GetFullPath(file), track.LocalFilePath, "normalized absolute path persisted");
        Assert(track.IsLocal && track.Source == MusicSource.Local && track.Id > 0, "local source and positive identity");
        Equal("无标签音频", track.Name, "filename fallback");
        Equal(1000L, track.DurationMs, "PCM duration");
        Equal(timestamp, File.GetLastWriteTimeUtc(file), "source timestamp untouched");
        var currentBytes = await File.ReadAllBytesAsync(file);
        Assert(original.SequenceEqual(currentBytes), "source bytes untouched");
        Assert(!LocalMusicLibraryService.SupportedExtensions.Contains(".m4a") && !LocalMusicLibraryService.SupportedExtensions.Contains(".aac"), "optional system codecs excluded");
    }

    private static async Task CheckRecursion(string root)
    {
        var selected = Path.Combine(root, "selected");
        var top = AudioFixtures.Wave(Path.Combine(selected, "top.wav"));
        var nested = AudioFixtures.Wave(Path.Combine(selected, "one", "two", "nested.wav"));
        var outside = Path.Combine(root, "outside");
        var external = AudioFixtures.Wave(Path.Combine(outside, "external.wav"));
        var junction = Path.Combine(selected, "linked");
        await CreateJunction(junction, outside);
        Assert((File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0, "test junction is a reparse point");
        var shallow = Service(root, "shallow.json");
        var flat = await shallow.ImportAsync([selected], false);
        Equal(1, flat.AddedCount, "nonrecursive import only includes top-level files");
        Equal(top, flat.Tracks.Single().LocalFilePath, "top file selected");
        var recursive = Service(root, "recursive.json");
        var result = await recursive.ImportAsync([selected], true);
        Equal(2, result.AddedCount, "selected folder recursively includes nested files");
        Equal(1, result.SkippedCount, "junction subtree skipped once");
        Assert(result.Tracks.Any(t => t.LocalFilePath == nested), "nested file found");
        Assert(result.Tracks.All(t => t.LocalFilePath != external), "junction target not visited");
        var direct = await recursive.ImportAsync([junction, Path.Combine(junction, "external.wav")], true);
        Equal(0, direct.AddedCount, "explicit linked directory and descendant do not escape traversal rule");
        Equal(2, direct.SkippedCount, "explicit linked paths counted");
        var repeated = await recursive.ImportAsync([selected], true);
        Equal(0, repeated.AddedCount, "repeat directory adds nothing");
        Equal(2, repeated.DuplicateCount, "repeat files counted as duplicates");
        var sameBatch = await Service(root, "same-batch.json").ImportAsync([selected, selected, Path.GetDirectoryName(nested)!], true);
        Equal(2, sameBatch.AddedCount, "repeated folders in a batch add each file once");
        Equal(3, sameBatch.DuplicateCount, "cached repeated subtrees still count duplicate files");
        Equal(1, sameBatch.SkippedCount, "junction is examined once rather than rescanning duplicate directory");
    }

    private static async Task CheckPersistence(string root)
    {
        var service = Service(root);
        var file = AudioFixtures.Wave(Path.Combine(root, "title.wav"), tags: true);
        var result = await service.ImportAsync([file], false);
        var track = result.Tracks.Single();
        long id = track.Id;
        track.Name = "caller changed returned track";
        track.LocalFilePath = "caller changed path";
        Equal("测试标题", (await service.LoadAsync()).Single().Name, "returned tracks are detached from committed state");
        var fresh = await Service(root).LoadAsync();
        Equal(1, fresh.Count, "fresh instance loads persisted library");
        Equal(id, fresh.Single().Id, "identity survives reload");
        Equal(MusicSource.Local, fresh.Single().Source, "local source survives reload");
        Equal("测试歌手", fresh.Single().Artists, "tags survive reload");
        Equal("测试专辑", fresh.Single().Album, "album survives reload");
        Equal(id, LocalMusicLibraryService.GetStableId(Path.Combine(root, ".", "title.wav").ToUpperInvariant()), "identity normalizes path and case");
        using var child = new Process
        {
            StartInfo = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true }
        };
        child.StartInfo.ArgumentList.Add("--id"); child.StartInfo.ArgumentList.Add(file);
        Assert(child.Start(), "identity subprocess starts");
        string output = await child.StandardOutput.ReadToEndAsync();
        await child.WaitForExitAsync();
        Equal(0, child.ExitCode, "identity subprocess succeeds");
        Equal(id, long.Parse(output, CultureInfo.InvariantCulture), "SHA256 identity is stable in a different process");
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "library.json")));
        Equal(1, json.RootElement.GetProperty("version").GetInt32(), "versioned JSON document");
        Equal(file, json.RootElement.GetProperty("tracks")[0].GetProperty("path").GetString(), "original path in index");
        Equal(0, Directory.GetFiles(root, ".*.tmp").Length, "no abandoned temporary index");
    }

    private static async Task CheckMetadata(string root)
    {
        var files = new[]
        {
            AudioFixtures.Wave(Path.Combine(root, "tagged.WAV"), true),
            AudioFixtures.Flac(Path.Combine(root, "tagged.flac")),
            AudioFixtures.Aiff(Path.Combine(root, "tagged.aiff")),
            AudioFixtures.Aiff(Path.Combine(root, "tagged.aif")),
            AudioFixtures.Ogg(Path.Combine(root, "tagged.ogg")),
            AudioFixtures.Mpeg(Path.Combine(root, "tagged.mp3")),
            AudioFixtures.Mpeg(Path.Combine(root, "tagged.mp2"), layer: 2, xing: false),
            AudioFixtures.Mpeg(Path.Combine(root, "tagged.mp1"), layer: 1, xing: false)
        };
        var result = await Service(root).ImportAsync(files, false);
        Equal(8, result.AddedCount, "all advertised basic containers recognized");
        Equal(0, result.SkippedCount, "all metadata fixtures valid");
        foreach (var track in result.Tracks)
        {
            Assert(track.DurationMs > 0, "duration extracted: " + track.LocalFilePath);
            Equal("测试标题", track.Name, "Unicode title extracted");
            Equal("测试歌手", track.Artists, "Unicode artist extracted");
            if (!track.LocalFilePath.EndsWith(".aif") && !track.LocalFilePath.EndsWith(".aiff"))
                Equal("测试专辑", track.Album, "album extracted");
        }
        foreach (var track in result.Tracks.Where(t => t.LocalFilePath.EndsWith(".flac") || t.LocalFilePath.EndsWith(".ogg") || t.LocalFilePath.EndsWith(".aif") || t.LocalFilePath.EndsWith(".aiff")))
            Equal(1000L, track.DurationMs, "sample-count based duration");
        Equal(2612L, result.Tracks.Single(t => t.LocalFilePath.EndsWith(".mp3")).DurationMs, "Xing frame-count duration");
    }

    private static async Task CheckCorruption(string root)
    {
        var storage = Path.Combine(root, "library.json");
        var valid = AudioFixtures.Wave(Path.Combine(root, "valid.wav"));
        foreach (string json in new[] { "{broken json", "null", "[]", "{\"version\":99,\"tracks\":[]}", "{\"version\":1,\"tracks\":[null,{\"path\":null}]}" })
        {
            await File.WriteAllTextAsync(storage, json);
            Equal(0, (await Service(root).LoadAsync()).Count, "damaged/unrecognized JSON ignored");
        }
        var service = Service(root);
        var imported = await service.ImportAsync([valid], false);
        Equal(1, imported.AddedCount, "valid import repairs damaged index atomically");
        var invalids = new List<string>();
        foreach (var extension in LocalMusicLibraryService.SupportedExtensions)
        {
            string path = Path.Combine(root, "broken" + extension);
            await File.WriteAllBytesAsync(path, new byte[128]); invalids.Add(path);
        }
        var truncated = Path.Combine(root, "truncated.wav");
        File.Copy(valid, truncated);
        using (var file = new FileStream(truncated, FileMode.Open, FileAccess.Write)) file.SetLength(64);
        invalids.Add(truncated);
        var hugeTag = Path.Combine(root, "huge-tag.mp3");
        await File.WriteAllBytesAsync(hugeTag, [73, 68, 51, 3, 0, 0, 127, 127, 127, 127, 0, 0]);
        invalids.Add(hugeTag);
        var result = await service.ImportAsync(invalids, true);
        Equal(0, result.AddedCount, "malformed containers add nothing");
        Equal(invalids.Count, result.SkippedCount, "malformed/truncated inputs counted");
        Equal(1, result.Tracks.Count, "bad inputs preserve existing library");
        await File.WriteAllBytesAsync(valid, new byte[32]);
        Equal(1, (await Service(root).LoadAsync()).Count, "saved metadata retained if existing file is later replaced");
        File.Delete(valid);
        var offline = Service(root);
        var offlineTracks = await offline.LoadAsync();
        Equal(1, offlineTracks.Count, "temporarily missing indexed file remains visible");
        Equal("valid", offlineTracks.Single().Name, "offline file retains saved metadata");
        Equal(1000L, offlineTracks.Single().DurationMs, "offline file retains saved duration");
        var second = AudioFixtures.Wave(Path.Combine(root, "second.wav"));
        Equal(2, (await offline.ImportAsync([second], false)).Tracks.Count, "new import retains offline indexed file");
        Equal(2, (await Service(root).LoadAsync()).Count, "later save does not erase disconnected file record");
    }

    private static async Task CheckInitialReadFailure(string root)
    {
        var first = AudioFixtures.Wave(Path.Combine(root, "already-indexed.wav"));
        var second = AudioFixtures.Wave(Path.Combine(root, "new-import.wav"));
        await Service(root).ImportAsync([first], false);
        var storage = Path.Combine(root, "library.json");
        var original = await File.ReadAllBytesAsync(storage);
        var reader = Service(root);
        var importer = Service(root);
        using (var locked = new FileStream(storage, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Throws<IOException>(() => reader.LoadAsync(), "exclusive index lock propagates instead of publishing an empty library");
            await Throws<IOException>(() => importer.ImportAsync([second], false), "initial read failure blocks import before it can overwrite the index");
        }
        var afterFailure = await File.ReadAllBytesAsync(storage);
        Assert(original.SequenceEqual(afterFailure), "failed initial reads preserve the original index bytes");
        var retriedRead = await reader.LoadAsync();
        Equal(1, retriedRead.Count, "the same instance retries initial load once the index unlocks");
        Equal(first, retriedRead.Single().LocalFilePath, "retried initial load retains the indexed track");
        var retriedImport = await importer.ImportAsync([second], false);
        Equal(1, retriedImport.AddedCount, "the same importer can retry after a read failure");
        Equal(2, retriedImport.Tracks.Count, "retry reloads the prior library before adding a track");
        var persisted = await Service(root).LoadAsync();
        Assert(persisted.Any(t => t.LocalFilePath == first) && persisted.Any(t => t.LocalFilePath == second),
            "a fresh instance sees both old and new tracks after retry");
        Equal(0, Directory.GetFiles(root, ".*.tmp").Length, "failed reads leave no index temporary files");
    }

    private static async Task CheckSaveFailure(string root)
    {
        var service = Service(root);
        var first = AudioFixtures.Wave(Path.Combine(root, "first.wav"));
        var second = AudioFixtures.Wave(Path.Combine(root, "second.wav"));
        await service.ImportAsync([first], false);
        var storage = Path.Combine(root, "library.json");
        byte[] original = await File.ReadAllBytesAsync(storage);
        using (var locked = new FileStream(storage, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Throws<IOException>(() => service.ImportAsync([second], false), "locked destination prevents atomic replace");
            Equal(1, (await service.LoadAsync()).Count, "failed save leaves cached state unchanged");
            Equal(first, (await service.LoadAsync()).Single().LocalFilePath, "prior track retained");
        }
        var currentBytes = await File.ReadAllBytesAsync(storage);
        Assert(original.SequenceEqual(currentBytes), "failed replacement preserves original JSON bytes");
        Equal(1, (await Service(root).LoadAsync()).Count, "failed addition never persisted");
        Equal(0, Directory.GetFiles(root, ".*.tmp").Length, "failed save cleans temporary file");
        var retry = await service.ImportAsync([second], false);
        Equal(1, retry.AddedCount, "retry can add previously failed file");
        Equal(0, retry.DuplicateCount, "failed import did not poison path index");
        Equal(2, (await Service(root).LoadAsync()).Count, "successful retry persisted both tracks");
    }

    private static async Task CheckInitialSaveFailure(string root)
    {
        var blocker = Path.Combine(root, "parent-is-a-file");
        await File.WriteAllTextAsync(blocker, "block directory creation");
        var service = new LocalMusicLibraryService(Path.Combine(blocker, "library.json"));
        var input = AudioFixtures.Wave(Path.Combine(root, "input.wav"));
        await Throws<IOException>(() => service.ImportAsync([input], false), "initial parent creation failure propagated");
        Equal(0, (await service.LoadAsync()).Count, "initial save failure leaves memory empty");
        File.Delete(blocker);
        Equal(1, (await service.ImportAsync([input], false)).AddedCount, "retry after initial failure adds input");
        Equal(1, (await new LocalMusicLibraryService(Path.Combine(blocker, "library.json")).LoadAsync()).Count, "retried initial save persisted");
    }

    private static async Task CheckConcurrency(string root)
    {
        var input = AudioFixtures.Wave(Path.Combine(root, "concurrent.wav"));
        var service = Service(root);
        var results = await Task.WhenAll(service.ImportAsync([input], false), service.ImportAsync([input.ToUpperInvariant()], false));
        Equal(1, results.Sum(r => r.AddedCount), "serialized concurrent imports add file once");
        Equal(1, results.Sum(r => r.DuplicateCount), "second concurrent import sees committed file");
        Equal(1, (await Service(root).LoadAsync()).Count, "concurrent result persists once");
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Throws<OperationCanceledException>(() => service.ImportAsync([input], false, cancellation.Token), "cancellation propagated");
        Equal(1, (await service.LoadAsync()).Count, "cancellation preserves memory");
    }

    private static LocalMusicLibraryService Service(string root, string name = "library.json") => new(Path.Combine(root, name));
    private static void Assert(bool condition, string message)
    {
        _assertions++;
        if (!condition) throw new InvalidOperationException("Assertion failed: " + message);
    }
    private static void Equal<T>(T expected, T actual, string message) => Assert(EqualityComparer<T>.Default.Equals(expected, actual), $"{message}; expected={expected}, actual={actual}");
    private static async Task Throws<T>(Func<Task> action, string message) where T : Exception
    {
        try { await action(); }
        catch (T) { _assertions++; return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name + ": " + message);
    }
    private static async Task CreateJunction(string link, string target)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true } };
        foreach (var argument in new[] { "/c", "mklink", "/J", link, target }) process.StartInfo.ArgumentList.Add(argument);
        Assert(process.Start(), "junction creation starts");
        string error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert(process.ExitCode == 0, "junction creation succeeds: " + error);
    }
}
