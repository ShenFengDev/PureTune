using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using CloudLitePlayer.Services;

internal static class NcmChecks
{
    private static int _assertions;

    public static async Task<int> RunAsync()
    {
        _assertions = 0;
        string root = Path.Combine(Path.GetTempPath(), "PureTune-NcmChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await CheckFormats(Path.Combine(root, "formats"));
            await CheckMetadata(Path.Combine(root, "metadata"));
            await CheckCorruption(Path.Combine(root, "corruption"));
            await CheckCache(Path.Combine(root, "cache"));
            var large = NcmFixtures.Large(Path.Combine(root, "large.ncm"), 64 * 1024 * 1024 + 37);
            await CheckCancellation(Path.Combine(root, "cancellation"), large);
            await CheckChangedDuringDecode(Path.Combine(root, "changing"), large);
            await CheckDispose(Path.Combine(root, "disposal"), large);
            return _assertions;
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task CheckFormats(string root)
    {
        string cacheParent = Path.Combine(root, "owned-cache");
        using var first = new NcmAudioService(cacheParent);
        Assert(!Directory.Exists(cacheParent), "cache creation is lazy");
        foreach (string kind in new[] { "id3", "mpeg", "flac" })
        {
            byte[] audio = NcmFixtures.Audio(kind);
            var source = NcmFixtures.Create(Path.Combine(root, kind + ".ncm"), audio, coverCapacity: 731, imageLength: 19);
            byte[] original = await File.ReadAllBytesAsync(source.Path);
            DateTime modified = File.GetLastWriteTimeUtc(source.Path);
            var metadata = NcmAudioService.TryReadMetadata(source.Path);
            Assert(metadata is not null, "valid NCM metadata returned: " + kind);
            Equal("容器测试标题 🎵", metadata!.Title, "NCM Unicode title");
            Equal("歌手甲 / 歌手乙", metadata.Artist, "all NCM artists retained");
            Equal("本地专辑", metadata.Album, "NCM album");
            Equal(2612L, metadata.DurationMs, "NCM duration");
            string playable = await first.GetPlayableFileAsync(source.Path);
            Equal(kind == "flac" ? ".flac" : ".mp3", Path.GetExtension(playable), "payload signature determines extension rather than JSON format");
            Assert(Path.GetFullPath(playable).StartsWith(Path.GetFullPath(cacheParent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "decoded file belongs to the requested cache parent");
            Equal(32, Path.GetFileName(Path.GetDirectoryName(playable)!).Length, "instance directory is GUID-named");
            await EqualAudio(audio, playable, "streamed payload survives multiple buffers and a non-256-byte tail");
            Equal(playable, await first.GetPlayableFileAsync(Path.Combine(root, ".", kind + ".ncm").ToUpperInvariant()), "normalized case-insensitive cache hit");
            Equal(modified, File.GetLastWriteTimeUtc(source.Path), "decoding preserves source mtime");
            byte[] after = await File.ReadAllBytesAsync(source.Path);
            Assert(original.SequenceEqual(after), "decoding preserves all source bytes");
        }
        byte[] flac = NcmFixtures.Audio("flac");
        flac[4] = 0;
        byte[] paddedFlac = [.. flac.AsSpan(0, 42), 0x81, 0, 0, 13, .. new byte[13], .. flac.AsSpan(42)];
        var withBlocks = NcmFixtures.Create(Path.Combine(root, "flac-metadata-chain.ncm"), paddedFlac);
        string chained = await first.GetPlayableFileAsync(withBlocks.Path);
        Equal(".flac", Path.GetExtension(chained), "FLAC metadata chains are followed to their audio frame");
        await EqualAudio(paddedFlac, chained, "FLAC additional metadata blocks preserve every byte");
        Equal(1, Directory.GetDirectories(cacheParent).Length, "one instance uses one GUID directory");
        Equal(0, Directory.GetFiles(cacheParent, "*.partial", SearchOption.AllDirectories).Length, "successful decoding leaves no partial files");

        string sentinel = Path.Combine(cacheParent, "unrelated.txt");
        await File.WriteAllTextAsync(sentinel, "preserve parent-owned content");
        var extra = NcmFixtures.Create(Path.Combine(root, "second-instance.ncm"), NcmFixtures.Audio("mpeg"));
        using var second = new NcmAudioService(cacheParent);
        string firstPath = await first.GetPlayableFileAsync(extra.Path);
        string secondPath = await second.GetPlayableFileAsync(extra.Path);
        Assert(firstPath != secondPath, "instances never share output files");
        first.Dispose();
        Assert(!Directory.Exists(Path.GetDirectoryName(firstPath)), "Dispose removes its own GUID cache");
        Assert(File.Exists(secondPath), "Dispose preserves other instances");
        Assert(File.Exists(sentinel) && File.Exists(extra.Path), "Dispose preserves cache-parent content and source files");
        second.Dispose();
        Assert(!Directory.Exists(Path.GetDirectoryName(secondPath)), "second instance also cleans its cache");
        Assert(File.Exists(sentinel), "cache parent is never recursively deleted");
    }

    private static async Task CheckMetadata(string root)
    {
        byte[] audio = NcmFixtures.Audio("mpeg");
        (string Name, string? Json, byte[]? Encoded, bool Padding)[] variants =
        [
            ("missing", null, null, false),
            ("broken-json", "{broken", null, false),
            ("json-null", "null", null, false),
            ("json-array", "[]", null, false),
            ("wrong-types", "{\"musicName\":3,\"artist\":[null,[],[1,2]],\"album\":[],\"duration\":-1}", null, false),
            ("wrong-prefix", null, NcmFixtures.MaskedMetadata("different prefix"), false),
            ("bad-base64", null, NcmFixtures.MaskedMetadata("163 key(Don't modify):!!bad-base64!!"), false),
            ("unaligned-cipher", null, NcmFixtures.MaskedMetadata("163 key(Don't modify):" + Convert.ToBase64String(new byte[17])), false),
            ("wrong-clear-prefix", null, NcmFixtures.EncodedMetadata("other:{}"), false),
            ("bad-padding", "{}", null, true)
        ];
        using var service = new NcmAudioService(Path.Combine(root, "cache"));
        foreach (var variant in variants)
        {
            var file = NcmFixtures.Create(Path.Combine(root, variant.Name + ".ncm"), audio, variant.Json,
                rawMetadata: variant.Encoded, invalidMetadataPadding: variant.Padding);
            var tags = NcmAudioService.TryReadMetadata(file.Path);
            Assert(tags is not null, "optional metadata damage does not hide a recognized payload: " + variant.Name);
            Equal(string.Empty, tags!.Title, "bad optional metadata has no title");
            Equal(string.Empty, tags.Artist, "bad optional metadata has no artists");
            Equal(string.Empty, tags.Album, "bad optional metadata has no album");
            Equal(0L, tags.DurationMs, "missing optional duration remains zero");
            await EqualAudio(audio, await service.GetPlayableFileAsync(file.Path), "optional metadata damage preserves playback payload");
        }
        var noDuration = NcmFixtures.Create(Path.Combine(root, "no-duration.ncm"), audio, "{\"musicName\":\"仅标题\",\"duration\":0,\"format\":\"unknown\"}");
        var result = NcmAudioService.TryReadMetadata(noDuration.Path);
        Assert(result is not null && result.Title == "仅标题" && result.DurationMs == 0, "valid NCM tags do not require duration or a trusted format");
        var extremeDuration = NcmFixtures.Create(Path.Combine(root, "extreme-duration.ncm"), audio, "{\"duration\":9223372036854775807}");
        var bounded = NcmAudioService.TryReadMetadata(extremeDuration.Path);
        Equal(TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond, bounded!.DurationMs, "untrusted NCM duration stays within TimeSpan range");
        Assert(TimeSpan.FromMilliseconds(bounded.DurationMs).Ticks > 0, "bounded duration can be rendered by the player");
    }

    private static async Task CheckCorruption(string root)
    {
        var valid = NcmFixtures.Create(Path.Combine(root, "valid.ncm"), NcmFixtures.Audio("mpeg"), coverCapacity: 32, imageLength: 7);
        byte[] original = await File.ReadAllBytesAsync(valid.Path);
        var invalid = new List<(string Name, byte[] Bytes)>();
        void Alter(string name, Action<byte[]> edit)
        {
            var copy = original.ToArray(); edit(copy); invalid.Add((name, copy));
        }
        Alter("signature", b => b[0] = 0);
        foreach (uint length in new[] { 0U, 15U, 17U, 65552U, uint.MaxValue })
            Alter("key-length-" + length, b => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(10), length));
        foreach (uint length in new[] { 16U * 1024 * 1024 + 1, uint.MaxValue, (uint)original.Length })
            Alter("metadata-length-" + length, b => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(valid.MetadataLengthOffset), length));
        Alter("cover-overflow", b => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(valid.CoverCapacityOffset), uint.MaxValue));
        Alter("image-exceeds-capacity", b => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(valid.ImageLengthOffset), 33));
        foreach (int cutoff in new[] { 0, 9, 12, valid.KeyOffset + valid.KeyLength - 1, valid.MetadataOffset - 1,
            valid.MetadataOffset + valid.MetadataLength - 1, valid.CoverCapacityOffset - 1, valid.ImageLengthOffset + 3, valid.AudioOffset - 1, valid.AudioOffset + 3 })
            invalid.Add(("truncated-at-" + cutoff, original.AsSpan(0, cutoff).ToArray()));
        var unknown = original.ToArray();
        unknown.AsSpan(valid.AudioOffset).Clear(); invalid.Add(("unknown-payload", unknown));
        var unterminatedFlac = NcmFixtures.Audio("flac"); unterminatedFlac[4] = 0;
        var malformed = new[]
        {
            NcmFixtures.Create(Path.Combine(root, "key-padding.ncm"), NcmFixtures.Audio("mpeg"), invalidKeyPadding: true),
            NcmFixtures.Create(Path.Combine(root, "key-prefix.ncm"), NcmFixtures.Audio("mpeg"), clearKey: Encoding.ASCII.GetBytes("different-prefix:stream-key")),
            NcmFixtures.Create(Path.Combine(root, "empty-stream-key.ncm"), NcmFixtures.Audio("mpeg"), clearKey: "neteasecloudmusic"u8.ToArray()),
            NcmFixtures.Create(Path.Combine(root, "no-audio.ncm"), []),
            NcmFixtures.Create(Path.Combine(root, "flac-signature-only.ncm"), "fLaC"u8.ToArray()),
            NcmFixtures.Create(Path.Combine(root, "flac-metadata-only.ncm"), NcmFixtures.Audio("flac").AsSpan(0, 42).ToArray()),
            NcmFixtures.Create(Path.Combine(root, "flac-partial-frame.ncm"), NcmFixtures.Audio("flac").AsSpan(0, 44).ToArray()),
            NcmFixtures.Create(Path.Combine(root, "flac-unterminated-metadata.ncm"), unterminatedFlac),
            NcmFixtures.Create(Path.Combine(root, "id3-signature-only.ncm"), [73, 68, 51, 4, 0, 0, 0, 0, 0, 0]),
            NcmFixtures.Create(Path.Combine(root, "mpeg-signature-only.ncm"), [0xff, 0xfb, 0x90, 0]),
            NcmFixtures.Create(Path.Combine(root, "id3-huge-length.ncm"), [73, 68, 51, 4, 0, 0, 127, 127, 127, 127, .. new byte[512]]),
            NcmFixtures.Create(Path.Combine(root, "id3-invalid-size.ncm"), [73, 68, 51, 4, 0, 0, 128, 0, 0, 0, .. new byte[512]])
        };
        foreach (var file in malformed) invalid.Add((Path.GetFileNameWithoutExtension(file.Path), await File.ReadAllBytesAsync(file.Path)));
        string cache = Path.Combine(root, "bad-cache");
        using var service = new NcmAudioService(cache);
        foreach (var sample in invalid)
        {
            string path = Path.Combine(root, sample.Name + "-check.ncm");
            await File.WriteAllBytesAsync(path, sample.Bytes);
            Assert(NcmAudioService.TryReadMetadata(path) is null, "structural damage produces no metadata: " + sample.Name);
            await Throws<InvalidDataException>(() => service.GetPlayableFileAsync(path), "structural damage propagates: " + sample.Name);
            var current = await File.ReadAllBytesAsync(path);
            Assert(sample.Bytes.SequenceEqual(current), "invalid source is never repaired or changed");
        }
        Assert(!Directory.Exists(cache), "invalid files never create output directories");
        Assert(NcmAudioService.TryReadMetadata(Path.Combine(root, "missing.ncm")) is null, "missing source has no metadata");
        await Throws<FileNotFoundException>(() => service.GetPlayableFileAsync(Path.Combine(root, "missing.ncm")), "missing source is reported");
    }

    private static async Task CheckCache(string root)
    {
        byte[] audio = NcmFixtures.Audio("mpeg");
        var file = NcmFixtures.Create(Path.Combine(root, "changing.ncm"), audio);
        using var service = new NcmAudioService(Path.Combine(root, "cache"));
        string first = await service.GetPlayableFileAsync(file.Path);
        DateTime original = File.GetLastWriteTimeUtc(file.Path);
        File.SetLastWriteTimeUtc(file.Path, original.AddSeconds(10));
        string timestampChanged = await service.GetPlayableFileAsync(file.Path);
        Assert(first != timestampChanged && File.Exists(first), "mtime invalidates cache while the prior playback file remains available");
        byte[] replacement = NcmFixtures.Audio("flac", 70139);
        NcmFixtures.Create(file.Path, replacement);
        string sizeChanged = await service.GetPlayableFileAsync(file.Path);
        Assert(sizeChanged != timestampChanged && File.Exists(timestampChanged), "source replacement never reuses stale decoded data");
        Equal(".flac", Path.GetExtension(sizeChanged), "replacement payload is sniffed again");
        await EqualAudio(replacement, sizeChanged, "new source content is decoded");
        DateTime preservedTime = File.GetLastWriteTimeUtc(file.Path);
        byte[] longer = NcmFixtures.Audio("mpeg", 80413);
        NcmFixtures.Create(file.Path, longer);
        File.SetLastWriteTimeUtc(file.Path, preservedTime);
        string onlySizeChanged = await service.GetPlayableFileAsync(file.Path);
        Assert(onlySizeChanged != sizeChanged, "length independently invalidates cache even when mtime is restored");
        await EqualAudio(longer, onlySizeChanged, "length-only replacement has fresh payload");
        byte[] sameSize = longer.ToArray(); sameSize[^1] ^= 0x73;
        NcmFixtures.Create(file.Path, sameSize);
        File.SetLastWriteTimeUtc(file.Path, preservedTime.AddSeconds(20));
        string sameSizeChanged = await service.GetPlayableFileAsync(file.Path);
        Assert(sameSizeChanged != onlySizeChanged, "same-length content with changed mtime invalidates cache");
        await EqualAudio(sameSize, sameSizeChanged, "same-length replacement has fresh payload");
        File.Delete(sameSizeChanged);
        string repaired = await service.GetPlayableFileAsync(file.Path);
        Assert(repaired != sameSizeChanged && File.Exists(repaired), "externally removed owned output is regenerated");
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => service.GetPlayableFileAsync(file.Path)));
        Equal(1, concurrent.Distinct().Count(), "concurrent requests share one committed result");
        Equal(repaired, concurrent[0], "concurrent requests use the current source identity");
    }

    private static async Task CheckCancellation(string root, NcmFixtures.Container large)
    {
        string beforeStart = Path.Combine(root, "pre-cancelled");
        using (var service = new NcmAudioService(beforeStart))
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            await Throws<OperationCanceledException>(() => service.GetPlayableFileAsync(large.Path, cancelled.Token), "pre-cancellation propagates");
            Assert(!Directory.Exists(beforeStart), "pre-cancellation creates no cache");
        }
        string parent = Path.Combine(root, "active");
        using var active = new NcmAudioService(parent);
        using var cancellation = new CancellationTokenSource();
        using var watcher = WatchPartial(parent, cancellation.Cancel, out Task observed);
        Task<string> decoding = active.GetPlayableFileAsync(large.Path, cancellation.Token);
        Task<string> follower = active.GetPlayableFileAsync(large.Path);
        await observed.WaitAsync(TimeSpan.FromSeconds(15));
        await Throws<OperationCanceledException>(() => decoding, "in-flight cancellation propagates");
        string result = await follower;
        Equal((long)large.AudioLength, new FileInfo(result).Length, "a queued uncancelled request succeeds after cancelled work");
        Equal(0, Directory.GetFiles(parent, "*.partial", SearchOption.AllDirectories).Length, "cancellation deletes every partial");
        Equal(1, Directory.GetFiles(parent, "*", SearchOption.AllDirectories).Length, "cancelled work never publishes an output");
        active.Dispose();
        Equal(0, Directory.GetDirectories(parent).Length, "disposing after cancellation removes the instance directory");
        Assert(File.Exists(large.Path), "cancellation and Dispose preserve the source");
    }

    private static async Task CheckChangedDuringDecode(string root, NcmFixtures.Container large)
    {
        string parent = Path.Combine(root, "cache");
        DateTime original = File.GetLastWriteTimeUtc(large.Path);
        using var service = new NcmAudioService(parent);
        using var watcher = WatchPartial(parent, () => File.SetLastWriteTimeUtc(large.Path, original.AddMinutes(5)), out Task observed);
        Task<string> decoding = service.GetPlayableFileAsync(large.Path);
        await observed.WaitAsync(TimeSpan.FromSeconds(15));
        await Throws<InvalidDataException>(() => decoding, "a source changing during decode never enters the cache");
        Equal(0, Directory.GetFiles(parent, "*", SearchOption.AllDirectories).Length, "source-change failure cleans partial and completed output");
        Assert(File.Exists(large.Path), "source-change failure leaves source available");
        string retry = await service.GetPlayableFileAsync(large.Path);
        Equal((long)large.AudioLength, new FileInfo(retry).Length, "retry after a source change can decode the new identity");
    }

    private static async Task CheckDispose(string root, NcmFixtures.Container large)
    {
        string parent = Path.Combine(root, "cache");
        using var service = new NcmAudioService(parent);
        using var watcher = WatchPartial(parent, service.Dispose, out Task observed);
        Task<string> active = service.GetPlayableFileAsync(large.Path);
        Task<string> waiting = service.GetPlayableFileAsync(large.Path);
        await observed.WaitAsync(TimeSpan.FromSeconds(15));
        await Throws<OperationCanceledException>(() => active, "Dispose cancels active decoding");
        await Throws<OperationCanceledException>(() => waiting, "Dispose cancels queued decoding");
        Equal(0, Directory.GetDirectories(parent).Length, "Dispose drains active work and deletes its GUID cache");
        Assert(File.Exists(large.Path), "Dispose never deletes the NCM source");
        service.Dispose();
        await Throws<ObjectDisposedException>(() => service.GetPlayableFileAsync(large.Path), "disposed service rejects new work");
    }

    private static FileSystemWatcher WatchPartial(string parent, Action action, out Task observed)
    {
        Directory.CreateDirectory(parent);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int invoked = 0;
        var watcher = new FileSystemWatcher(parent, "*.partial") { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName };
        watcher.Created += (_, _) =>
        {
            if (Interlocked.Exchange(ref invoked, 1) != 0) return;
            try { action(); completion.TrySetResult(); }
            catch (Exception ex) { completion.TrySetException(ex); }
        };
        watcher.EnableRaisingEvents = true;
        observed = completion.Task;
        return watcher;
    }

    private static async Task EqualAudio(byte[] expected, string path, string message)
    {
        byte[] actual = await File.ReadAllBytesAsync(path);
        Equal(expected.Length, actual.Length, message + " length");
        Assert(expected.SequenceEqual(actual), message + " byte-for-byte");
        Equal(Convert.ToHexString(SHA256.HashData(expected)), Convert.ToHexString(SHA256.HashData(actual)), message + " SHA256");
    }
    private static void Assert(bool condition, string message)
    {
        _assertions++;
        if (!condition) throw new InvalidOperationException("NCM assertion failed: " + message);
    }
    private static void Equal<T>(T expected, T actual, string message) => Assert(EqualityComparer<T>.Default.Equals(expected, actual), $"{message}; expected={expected}, actual={actual}");
    private static async Task Throws<T>(Func<Task> action, string message) where T : Exception
    {
        try { await action(); }
        catch (T) { _assertions++; return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name + ": " + message);
    }
}
