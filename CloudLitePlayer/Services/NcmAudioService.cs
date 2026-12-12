using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CloudLitePlayer.Services;

/// <summary>
/// Reads the NCM container locally and unwraps its MP3/FLAC payload into an instance-owned cache.
/// Protocol reference: https://github.com/taurusxin/ncmdump (container layout only).
/// This implementation uses platform cryptography and does not execute or copy upstream code.
/// Completed files remain available until Dispose, so a playing native decoder keeps a valid path.
/// </summary>
internal sealed class NcmAudioService : IDisposable
{
    private const int MaximumKeyBytes = 64 * 1024;
    private const int MaximumMetadataBytes = 16 * 1024 * 1024;
    private const int BufferSize = 32768;
    private static readonly byte[] CoreKey = "hzHRAmso5kInbaxW"u8.ToArray();
    private static readonly byte[] MetadataKey = [0x23, 0x31, 0x34, 0x6c, 0x6a, 0x6b, 0x5f, 0x21, 0x5c, 0x5d, 0x26, 0x30, 0x55, 0x3c, 0x27, 0x28];
    private readonly string _cacheDirectory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _state = new();
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <param name="cacheRoot">Optional cache parent; this instance always owns a fresh GUID child only.</param>
    public NcmAudioService(string? cacheRoot = null)
    {
        string parent = cacheRoot is null ? Path.Combine(Path.GetTempPath(), "PureTune", "ncm") : Path.GetFullPath(cacheRoot);
        _cacheDirectory = Path.Combine(parent, Guid.NewGuid().ToString("N"));
    }

    public async Task<string> GetPlayableFileAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        string path = Path.GetFullPath(sourcePath);
        CancellationTokenSource operation;
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        }
        using (operation)
        {
            await _gate.WaitAsync(operation.Token).ConfigureAwait(false);
            try
            {
                operation.Token.ThrowIfCancellationRequested();
                // Header AES/JSON parsing is bounded but can still be expensive; keep it off the UI thread.
                return await Task.Run(() => DecodeAsync(path, operation.Token), operation.Token).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }
    }

    /// <summary>Returns empty tags for a valid payload whose optional metadata is absent or damaged.</summary>
    public static LocalMusicMetadata? TryReadMetadata(string sourcePath)
    {
        try
        {
            string path = Path.GetFullPath(sourcePath);
            SourceStamp stamp = Stamp(path);
            using var source = OpenSource(path, asynchronous: false);
            Require(source.Length == stamp.Length, "The NCM source changed before reading.");
            Header header = ReadHeader(source);
            VerifyUnchanged(path, source, stamp);
            return header.Metadata;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OverflowException)
        {
            return null;
        }
    }

    private async Task<string> DecodeAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        SourceStamp stamp = Stamp(path);
        if (_cache.TryGetValue(path, out var cached) && cached.Stamp == stamp && File.Exists(cached.Path))
        {
            token.ThrowIfCancellationRequested();
            Require(Stamp(path) == stamp, "The NCM source changed while checking its cache.");
            return cached.Path;
        }

        using var source = OpenSource(path, asynchronous: true);
        Require(source.Length == stamp.Length, "The NCM source changed before decoding.");
        Header header = ReadHeader(source);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_cacheDirectory);
        string name = Guid.NewGuid().ToString("N");
        string partial = Path.Combine(_cacheDirectory, name + ".partial");
        string destination = Path.Combine(_cacheDirectory, name + header.Extension);
        bool published = false, moved = false;
        try
        {
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                source.Position = header.AudioOffset;
                long remaining = stamp.Length - header.AudioOffset, position = 0;
                var buffer = new byte[BufferSize];
                while (remaining > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), token).ConfigureAwait(false);
                    Require(count > 0, "The NCM payload is truncated.");
                    Transform(buffer.AsSpan(0, count), header.Mask, position);
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    position += count;
                    remaining -= count;
                }
                await output.FlushAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            VerifyUnchanged(path, source, stamp);
            File.Move(partial, destination);
            moved = true;
            token.ThrowIfCancellationRequested();
            _cache[path] = new CacheEntry(stamp, destination);
            published = true;
            return destination;
        }
        finally
        {
            DeleteFile(partial);
            if (moved && !published) DeleteFile(destination);
        }
    }

    private static FileStream OpenSource(string path, bool asynchronous) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, BufferSize,
        FileOptions.SequentialScan | (asynchronous ? FileOptions.Asynchronous : FileOptions.None));

    private static Header ReadHeader(FileStream source)
    {
        var magic = ReadBlock(source, 10);
        Require(magic.AsSpan(0, 8).SequenceEqual("CTENFDAM"u8), "Invalid NCM signature.");
        uint keyLength = ReadUInt32(source);
        Require(keyLength is >= 16 and <= MaximumKeyBytes && keyLength % 16 == 0, "Invalid NCM key length.");
        var encodedKey = ReadBlock(source, (int)keyLength);
        for (int i = 0; i < encodedKey.Length; i++) encodedKey[i] ^= 0x64;
        byte[] clearKey;
        try { clearKey = Decrypt(encodedKey, CoreKey); }
        catch (CryptographicException ex) { throw new InvalidDataException("Invalid NCM key padding.", ex); }
        byte[] mask;
        try
        {
            Require(clearKey.Length > 17 && clearKey.AsSpan(0, 17).SequenceEqual("neteasecloudmusic"u8), "Invalid NCM key prefix.");
            mask = CreateMask(clearKey.AsSpan(17));
        }
        finally { CryptographicOperations.ZeroMemory(clearKey); }

        uint metadataLength = ReadUInt32(source);
        Require(metadataLength <= MaximumMetadataBytes, "NCM metadata exceeds its size limit.");
        var metadata = ParseMetadata(ReadBlock(source, (int)metadataLength));
        ReadBlock(source, 5); // CRC32 and version; neither changes the stream cipher.
        uint coverCapacity = ReadUInt32(source), imageLength = ReadUInt32(source);
        Require(imageLength <= coverCapacity, "Invalid NCM cover capacity.");
        Require(coverCapacity <= source.Length - source.Position, "The NCM cover is truncated.");
        source.Position += coverCapacity; // The frame may reserve more bytes than the actual image occupies.
        long audioOffset = source.Position;
        string extension = DetectExtension(source, audioOffset, mask);
        return new Header(audioOffset, mask, metadata, extension);
    }

    private static LocalMusicMetadata ParseMetadata(byte[] encoded)
    {
        var empty = new LocalMusicMetadata();
        if (encoded.Length == 0) return empty;
        try
        {
            for (int i = 0; i < encoded.Length; i++) encoded[i] ^= 0x63;
            ReadOnlySpan<byte> prefix = "163 key(Don't modify):"u8;
            if (!encoded.AsSpan().StartsWith(prefix)) return empty;
            var cipher = Convert.FromBase64String(Encoding.ASCII.GetString(encoded, prefix.Length, encoded.Length - prefix.Length));
            if (cipher.Length < 16 || cipher.Length % 16 != 0) return empty;
            var clear = Decrypt(cipher, MetadataKey);
            if (!clear.AsSpan().StartsWith("music:"u8)) return empty;
            using var document = JsonDocument.Parse(clear.AsMemory(6));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return empty;
            var result = new LocalMusicMetadata { Title = Text(root, "musicName"), Album = Text(root, "album") };
            if (root.TryGetProperty("duration", out var duration) && duration.ValueKind == JsonValueKind.Number && duration.TryGetInt64(out long milliseconds) && milliseconds >= 0)
                result.DurationMs = Math.Min(milliseconds, TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond);
            if (root.TryGetProperty("artist", out var artists) && artists.ValueKind == JsonValueKind.Array)
            {
                var names = new List<string>();
                foreach (var artist in artists.EnumerateArray())
                {
                    if (artist.ValueKind != JsonValueKind.Array || artist.GetArrayLength() == 0) continue;
                    var name = artist[0];
                    if (name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString())) names.Add(name.GetString()!.Trim());
                }
                result.Artist = string.Join(" / ", names);
            }
            return result;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException or ArgumentException)
        {
            return empty;
        }
    }

    private static string Text(JsonElement element, string property) => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
        ? value.GetString()?.Trim() ?? string.Empty : string.Empty;

    private static byte[] Decrypt(byte[] cipher, byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptEcb(cipher, PaddingMode.PKCS7);
    }

    private static byte[] CreateMask(ReadOnlySpan<byte> key)
    {
        var box = new byte[256];
        for (int i = 0; i < box.Length; i++) box[i] = (byte)i;
        int cursor = 0;
        for (int i = 0; i < box.Length; i++)
        {
            cursor = (cursor + box[i] + key[i % key.Length]) & 255;
            (box[i], box[cursor]) = (box[cursor], box[i]);
        }
        // NCM repeats this fixed lookup every 256 bytes; its payload is not standard RC4 PRGA.
        var mask = new byte[256];
        for (int i = 0; i < mask.Length; i++)
        {
            int j = (i + 1) & 255;
            mask[i] = box[(box[j] + box[(box[j] + j) & 255]) & 255];
        }
        return mask;
    }

    private static void Transform(Span<byte> bytes, byte[] mask, long position)
    {
        for (int i = 0; i < bytes.Length; i++) bytes[i] ^= mask[(int)((position + i) & 255)];
    }

    private static string DetectExtension(FileStream source, long audioOffset, byte[] mask)
    {
        long length = source.Length - audioOffset;
        Require(length >= 4, "The NCM audio payload is missing or truncated.");
        byte[] prefix = ReadAudio(source, audioOffset, mask, 0, (int)Math.Min(42, length));
        if (prefix.AsSpan(0, 4).SequenceEqual("fLaC"u8))
        {
            Require(length >= 46 && (prefix[4] & 0x7f) == 0 && prefix[5] == 0 && prefix[6] == 0 && prefix[7] == 34,
                "The NCM FLAC header is truncated or invalid.");
            long offset = 4;
            bool last;
            do
            {
                byte[] block = ReadAudio(source, audioOffset, mask, offset, 4);
                last = (block[0] & 0x80) != 0;
                int size = (block[1] << 16) | (block[2] << 8) | block[3];
                Require((block[0] & 0x7f) != 127 && size <= length - offset - 4, "Invalid NCM FLAC metadata block.");
                offset += 4L + size;
                Require(offset <= MaximumMetadataBytes && offset <= length - 4, "The NCM FLAC metadata or frame is truncated.");
            } while (!last);
            byte[] frame = ReadAudio(source, audioOffset, mask, offset, 4);
            Require(frame[0] == 0xff && (frame[1] & 0xfe) == 0xf8, "Invalid NCM FLAC frame signature.");
            return ".flac";
        }
        long mpegOffset = 0;
        bool hasId3 = prefix.AsSpan().StartsWith("ID3"u8);
        if (hasId3)
        {
            Require(prefix.Length >= 10 && prefix[3] is >= 2 and <= 4 && (prefix[6] | prefix[7] | prefix[8] | prefix[9]) < 128,
                "Invalid NCM ID3 header.");
            mpegOffset = 10L + (prefix[6] << 21) + (prefix[7] << 14) + (prefix[8] << 7) + prefix[9];
            if (prefix[3] == 4 && (prefix[5] & 0x10) != 0) mpegOffset += 10;
        }
        Require(mpegOffset <= length - 4, "The NCM MPEG payload is truncated.");
        byte[] frames = ReadAudio(source, audioOffset, mask, mpegOffset, (int)Math.Min(hasId3 ? 65536 : 4, length - mpegOffset));
        for (int offset = 0; offset + 4 <= frames.Length; offset++)
            if (IsMp3Frame(frames.AsSpan(offset, 4), length - mpegOffset - offset)) return ".mp3";
        throw new InvalidDataException("The NCM payload is not supported MP3 or FLAC audio.");
    }

    private static bool IsMp3Frame(ReadOnlySpan<byte> bytes, long remaining)
    {
        uint value = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        if ((value & 0xffe00000) != 0xffe00000) return false;
        int version = (int)((value >> 19) & 3), layer = (int)((value >> 17) & 3);
        int bitrate = (int)((value >> 12) & 15), rate = (int)((value >> 10) & 3);
        if (version == 1 || layer != 1 || bitrate is 0 or 15 || rate == 3) return false;
        int[] rates = [44100, 48000, 32000];
        int[] bitrates = version == 3 ? [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320]
            : [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
        int sampleRate = rates[rate] / (version == 3 ? 1 : version == 2 ? 2 : 4);
        int size = (version == 3 ? 144 : 72) * bitrates[bitrate] * 1000 / sampleRate + (int)((value >> 9) & 1);
        return size >= 4 && size <= remaining;
    }

    private static byte[] ReadAudio(FileStream source, long audioOffset, byte[] mask, long position, int count)
    {
        source.Position = audioOffset + position;
        var bytes = ReadBlock(source, count);
        Transform(bytes, mask, position);
        return bytes;
    }

    private static byte[] ReadBlock(FileStream source, int count)
    {
        Require(count >= 0 && count <= source.Length - source.Position, "The NCM container is truncated.");
        var bytes = new byte[count];
        source.ReadExactly(bytes);
        return bytes;
    }

    private static uint ReadUInt32(FileStream source) => BinaryPrimitives.ReadUInt32LittleEndian(ReadBlock(source, 4));
    private static SourceStamp Stamp(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("The NCM source does not exist.", path);
        return new SourceStamp(info.Length, info.LastWriteTimeUtc.Ticks);
    }
    private static void VerifyUnchanged(string path, FileStream source, SourceStamp stamp) => Require(source.Length == stamp.Length && Stamp(path) == stamp,
        "The NCM source changed during reading; retry playback.");
    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }
    private static void DeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        lock (_state)
        {
            if (_disposed) return;
            _disposed = true;
            _lifetime.Cancel();
        }
        // All async continuations avoid the UI context, so disposal can synchronously drain decoding.
        _gate.Wait();
        try
        {
            _cache.Clear();
            if (Directory.Exists(_cacheDirectory)) Directory.Delete(_cacheDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        finally
        {
            _gate.Release(); // Do not dispose the gate while cancelled waiters may still be unwinding.
            _lifetime.Dispose();
        }
    }

    private readonly record struct SourceStamp(long Length, long ModifiedTicks);
    private sealed record CacheEntry(SourceStamp Stamp, string Path);
    private sealed record Header(long AudioOffset, byte[] Mask, LocalMusicMetadata Metadata, string Extension);
}
