using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace CloudLitePlayer.Services;

internal sealed class LocalMusicMetadata
{
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public long DurationMs { get; set; }
}

/// <summary>
/// Bounded, read-only metadata parsing. No Shell/WinRT apartment, audio device, native DLL, or network
/// is needed. Recognizes the same basic containers as BASS + BASSFLAC, not arbitrary renamed files.
/// MPEG duration uses Xing/VBRI when present, otherwise the first frame's bitrate (CBR estimate).
/// Container checks are not a replacement for the playback decoder's full bitstream validation.
/// </summary>
internal static class LocalMusicMetadataReader
{
    private const int MaxTagBytes = 16 * 1024 * 1024;
    private const int MaxCommentBytes = 1024 * 1024;

    public static LocalMusicMetadata? TryRead(string path)
    {
        try
        {
            if (Path.GetExtension(path).Equals(".ncm", StringComparison.OrdinalIgnoreCase))
                return NcmAudioService.TryReadMetadata(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess);
            if (stream.Length < 12) return null;
            var result = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".wav" => ReadWave(stream),
                ".flac" => ReadFlac(stream),
                ".aif" or ".aiff" => ReadAiff(stream),
                ".ogg" => ReadOgg(stream),
                ".mp3" or ".mp2" or ".mp1" => ReadMpeg(stream),
                _ => null
            };
            return result?.DurationMs > 0 ? result : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    private static LocalMusicMetadata ReadWave(FileStream stream)
    {
        var header = ReadAt(stream, 0, 12);
        Require(Is(header, 0, "RIFF") && Is(header, 8, "WAVE"));
        long limit = 8L + U32(header, 4);
        Require(limit <= stream.Length && limit >= 12);
        var result = new LocalMusicMetadata();
        long audioBytes = 0;
        uint byteRate = 0;
        for (long offset = 12; offset + 8 <= limit;)
        {
            var chunk = ReadAt(stream, offset, 8);
            long size = U32(chunk, 4), start = offset + 8;
            Require(start + size <= limit);
            if (Is(chunk, 0, "fmt "))
            {
                Require(size >= 16);
                var format = ReadAt(stream, start, 16);
                Require(U16(format, 0) != 0 && U16(format, 2) > 0 && U32(format, 4) > 0 && U16(format, 12) > 0);
                byteRate = U32(format, 8);
            }
            else if (Is(chunk, 0, "data")) audioBytes += size;
            else if (Is(chunk, 0, "LIST") && size is >= 4 and <= MaxCommentBytes)
                ReadWaveInfo(ReadAt(stream, start, (int)size), result);
            offset = start + size + (size & 1);
        }
        Require(byteRate > 0 && audioBytes > 0);
        result.DurationMs = Milliseconds(audioBytes, byteRate);
        return result;
    }

    private static void ReadWaveInfo(byte[] data, LocalMusicMetadata result)
    {
        if (!Is(data, 0, "INFO")) return;
        for (int offset = 4; offset + 8 <= data.Length;)
        {
            uint length = U32(data, offset + 4);
            if (length > data.Length - offset - 8) break;
            var value = Encoding.UTF8.GetString(data, offset + 8, (int)length).TrimEnd('\0').Trim();
            if (Is(data, offset, "INAM")) result.Title = value;
            else if (Is(data, offset, "IART")) result.Artist = value;
            else if (Is(data, offset, "IPRD")) result.Album = value;
            offset += 8 + (int)length + ((int)length & 1);
        }
    }

    private static LocalMusicMetadata ReadFlac(FileStream stream)
    {
        Require(Is(ReadAt(stream, 0, 4), 0, "fLaC"));
        var result = new LocalMusicMetadata();
        long offset = 4, metadataBytes = 0;
        bool last = false, hasStreamInfo = false;
        while (!last)
        {
            var block = ReadAt(stream, offset, 4);
            last = (block[0] & 0x80) != 0;
            int kind = block[0] & 0x7f;
            int size = (block[1] << 16) | (block[2] << 8) | block[3];
            offset += 4;
            metadataBytes += size + 4L;
            Require(metadataBytes <= MaxTagBytes && offset + size <= stream.Length);
            if (kind == 0)
            {
                Require(!hasStreamInfo && size == 34);
                var info = ReadAt(stream, offset, size);
                ulong packed = BinaryPrimitives.ReadUInt64BigEndian(info.AsSpan(10));
                long sampleRate = (long)(packed >> 44);
                long samples = (long)(packed & 0xFFFFFFFFFUL);
                Require(sampleRate > 0 && samples > 0);
                result.DurationMs = Milliseconds(samples, sampleRate);
                hasStreamInfo = true;
            }
            else if (kind == 4 && size <= MaxCommentBytes) ReadVorbisComments(ReadAt(stream, offset, size), 0, result);
            offset += size;
        }
        var frame = ReadAt(stream, offset, 4);
        Require(hasStreamInfo && frame[0] == 0xff && (frame[1] & 0xfe) == 0xf8);
        return result;
    }

    private static LocalMusicMetadata ReadAiff(FileStream stream)
    {
        var header = ReadAt(stream, 0, 12);
        Require(Is(header, 0, "FORM") && (Is(header, 8, "AIFF") || Is(header, 8, "AIFC")));
        long limit = 8L + Be32(header, 4);
        Require(limit <= stream.Length && limit >= 12);
        var result = new LocalMusicMetadata();
        double sampleRate = 0;
        uint frames = 0;
        bool sound = false;
        for (long offset = 12; offset + 8 <= limit;)
        {
            var chunk = ReadAt(stream, offset, 8);
            long size = Be32(chunk, 4), start = offset + 8;
            Require(start + size <= limit);
            if (Is(chunk, 0, "COMM"))
            {
                Require(size >= 18);
                var common = ReadAt(stream, start, 18);
                Require(BinaryPrimitives.ReadUInt16BigEndian(common) > 0);
                frames = Be32(common, 2);
                ushort exponent = BinaryPrimitives.ReadUInt16BigEndian(common.AsSpan(8));
                ulong mantissa = BinaryPrimitives.ReadUInt64BigEndian(common.AsSpan(10));
                Require((exponent & 0x8000) == 0 && exponent is > 0 and < 0x7fff);
                sampleRate = Math.ScaleB((double)mantissa, exponent - 16383 - 63);
            }
            else if (Is(chunk, 0, "SSND")) sound |= size > 8;
            else if (size <= MaxCommentBytes && (Is(chunk, 0, "NAME") || Is(chunk, 0, "AUTH")))
            {
                string value = Encoding.UTF8.GetString(ReadAt(stream, start, (int)size)).TrimEnd('\0').Trim();
                if (Is(chunk, 0, "NAME")) result.Title = value;
                else result.Artist = value;
            }
            offset = start + size + (size & 1);
        }
        Require(sound && frames > 0 && double.IsFinite(sampleRate) && sampleRate > 0);
        result.DurationMs = Milliseconds(frames, sampleRate);
        return result;
    }

    private static LocalMusicMetadata ReadOgg(FileStream stream)
    {
        var result = new LocalMusicMetadata();
        long offset = 0;
        uint serial = 0, sampleRate = 0;
        using var packet = new MemoryStream();
        int packetIndex = 0;
        while (offset < stream.Length && offset < MaxCommentBytes && packetIndex < 2)
        {
            var page = ReadAt(stream, offset, 27);
            Require(Is(page, 0, "OggS") && page[4] == 0);
            if (offset == 0) serial = U32(page, 14);
            Require(U32(page, 14) == serial);
            var lacing = ReadAt(stream, offset + 27, page[26]);
            int bodyLength = lacing.Sum(b => (int)b);
            var body = ReadAt(stream, offset + 27 + lacing.Length, bodyLength);
            int bodyOffset = 0;
            foreach (var length in lacing)
            {
                Require(packet.Length + length <= MaxCommentBytes);
                packet.Write(body, bodyOffset, length);
                bodyOffset += length;
                if (length == 255) continue;
                var data = packet.ToArray();
                if (packetIndex == 0)
                {
                    Require(data.Length >= 30 && data[0] == 1 && Is(data, 1, "vorbis") && U32(data, 7) == 0 && data[11] > 0);
                    sampleRate = U32(data, 12);
                }
                else if (packetIndex == 1 && data.Length >= 7 && data[0] == 3 && Is(data, 1, "vorbis"))
                    ReadVorbisComments(data, 7, result);
                packet.SetLength(0);
                packetIndex++;
                if (packetIndex >= 2) break;
            }
            offset += 27 + lacing.Length + bodyLength;
        }
        Require(sampleRate > 0);
        int tailLength = (int)Math.Min(stream.Length, 128 * 1024);
        var tail = ReadAt(stream, stream.Length - tailLength, tailLength);
        long lastGranule = -1;
        for (int i = 0; i + 27 <= tail.Length; i++)
        {
            if (!Is(tail, i, "OggS") || tail[i + 4] != 0 || U32(tail, i + 14) != serial) continue;
            int segmentCount = tail[i + 26], end = i + 27 + segmentCount;
            if (end > tail.Length) continue;
            for (int j = 0; j < segmentCount; j++) end += tail[i + 27 + j];
            if (end > tail.Length) continue;
            long granule = BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(i + 6));
            if (granule >= 0) lastGranule = granule;
            i = end - 1;
        }
        Require(lastGranule > 0);
        result.DurationMs = Milliseconds(lastGranule, sampleRate);
        return result;
    }

    private static void ReadVorbisComments(byte[] bytes, int offset, LocalMusicMetadata result)
    {
        if (offset + 4 > bytes.Length) return;
        uint vendorLength = U32(bytes, offset);
        if (vendorLength > bytes.Length - offset - 4) return;
        offset += 4 + (int)vendorLength;
        if (offset + 4 > bytes.Length) return;
        uint count = U32(bytes, offset);
        offset += 4;
        for (uint i = 0; i < count && offset + 4 <= bytes.Length; i++)
        {
            uint length = U32(bytes, offset);
            offset += 4;
            if (length > bytes.Length - offset) return;
            string comment = Encoding.UTF8.GetString(bytes, offset, (int)length);
            offset += (int)length;
            int equals = comment.IndexOf('=');
            if (equals < 1) continue;
            string key = comment[..equals], value = comment[(equals + 1)..].Trim();
            if (key.Equals("TITLE", StringComparison.OrdinalIgnoreCase)) result.Title = value;
            else if (key.Equals("ARTIST", StringComparison.OrdinalIgnoreCase))
                result.Artist = string.IsNullOrEmpty(result.Artist) ? value : result.Artist + " / " + value;
            else if (key.Equals("ALBUM", StringComparison.OrdinalIgnoreCase)) result.Album = value;
        }
    }

    private static LocalMusicMetadata ReadMpeg(FileStream stream)
    {
        var result = new LocalMusicMetadata();
        long start = ReadId3(stream, result), end = stream.Length;
        if (end >= 128)
        {
            var tag = ReadAt(stream, end - 128, 128);
            if (Is(tag, 0, "TAG"))
            {
                end -= 128;
                if (string.IsNullOrEmpty(result.Title)) result.Title = LatinText(tag, 3, 30);
                if (string.IsNullOrEmpty(result.Artist)) result.Artist = LatinText(tag, 33, 30);
                if (string.IsNullOrEmpty(result.Album)) result.Album = LatinText(tag, 63, 30);
            }
        }
        int searchSize = (int)Math.Min(65536, end - start);
        Require(searchSize >= 4);
        var search = ReadAt(stream, start, searchSize);
        MpegFrame? first = null;
        long frameStart = 0;
        for (int i = 0; i + 4 <= search.Length; i++)
        {
            var frame = ParseMpegFrame(search.AsSpan(i));
            if (frame is null || start + i + frame.Value.Length > end) continue;
            long next = start + i + frame.Value.Length;
            if (next + 4 <= end)
            {
                var nextFrame = ParseMpegFrame(ReadAt(stream, next, 4));
                if (nextFrame is null || nextFrame.Value.SampleRate != frame.Value.SampleRate || nextFrame.Value.Layer != frame.Value.Layer) continue;
            }
            first = frame;
            frameStart = start + i;
            break;
        }
        Require(first is not null);
        var f = first!.Value;
        var prefix = ReadAt(stream, frameStart, Math.Min(f.Length, 256));
        uint frameCount = 0;
        int xing = 4 + (f.HasCrc ? 2 : 0) + (f.Version == 3 ? (f.Mono ? 17 : 32) : (f.Mono ? 9 : 17));
        if (xing + 12 <= prefix.Length && (Is(prefix, xing, "Xing") || Is(prefix, xing, "Info")) && (Be32(prefix, xing + 4) & 1) != 0)
            frameCount = Be32(prefix, xing + 8);
        else if (prefix.Length >= 54 && Is(prefix, 36, "VBRI")) frameCount = Be32(prefix, 50);
        result.DurationMs = frameCount > 0
            ? Milliseconds((double)frameCount * f.Samples, f.SampleRate)
            : Milliseconds((double)(end - frameStart) * 8, f.Bitrate);
        return result;
    }

    private readonly record struct MpegFrame(int Version, int Layer, int SampleRate, int Bitrate, int Samples, int Length, bool Mono, bool HasCrc);

    private static MpegFrame? ParseMpegFrame(ReadOnlySpan<byte> bytes)
    {
        uint h = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        if ((h & 0xffe00000) != 0xffe00000) return null;
        int version = (int)((h >> 19) & 3), layerBits = (int)((h >> 17) & 3);
        int bitrateIndex = (int)((h >> 12) & 15), rateIndex = (int)((h >> 10) & 3);
        if (version == 1 || layerBits == 0 || bitrateIndex is 0 or 15 || rateIndex == 3) return null;
        int layer = 4 - layerBits;
        int[] rates = [44100, 48000, 32000];
        int sampleRate = rates[rateIndex] / (version == 3 ? 1 : version == 2 ? 2 : 4);
        int[] bitrates = (version == 3, layer) switch
        {
            (true, 1) => [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448],
            (true, 2) => [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384],
            (true, 3) => [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320],
            (false, 1) => [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256],
            _ => [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160]
        };
        int bitrate = bitrates[bitrateIndex] * 1000, padding = (int)((h >> 9) & 1);
        int samples = layer == 1 ? 384 : layer == 3 && version != 3 ? 576 : 1152;
        int length = layer == 1 ? (12 * bitrate / sampleRate + padding) * 4
            : (layer == 3 && version != 3 ? 72 : 144) * bitrate / sampleRate + padding;
        return new(version, layer, sampleRate, bitrate, samples, length, ((h >> 6) & 3) == 3, (h & 0x10000) == 0);
    }

    private static long ReadId3(FileStream stream, LocalMusicMetadata result)
    {
        var header = ReadAt(stream, 0, 10);
        if (!Is(header, 0, "ID3")) return 0;
        Require(header[3] is >= 2 and <= 4);
        int size = SynchSafe(header.AsSpan(6, 4));
        long end = 10L + size + (header[3] == 4 && (header[5] & 0x10) != 0 ? 10 : 0);
        Require(size <= MaxTagBytes && end <= stream.Length);
        var tag = ReadAt(stream, 10, size);
        if ((header[5] & 0x80) != 0)
        {
            using var decoded = new MemoryStream();
            for (int i = 0; i < tag.Length; i++)
            {
                decoded.WriteByte(tag[i]);
                if (tag[i] == 0xff && i + 1 < tag.Length && tag[i + 1] == 0) i++;
            }
            tag = decoded.ToArray();
        }
        int offset = 0;
        if ((header[5] & 0x40) != 0 && header[3] >= 3 && tag.Length >= 4)
            offset = header[3] == 4 ? SynchSafe(tag.AsSpan(0, 4)) : checked((int)Be32(tag, 0) + 4);
        int frameHeaderSize = header[3] == 2 ? 6 : 10;
        while (offset >= 0 && offset + frameHeaderSize <= tag.Length && tag[offset] != 0)
        {
            int idLength = header[3] == 2 ? 3 : 4;
            string id = Encoding.ASCII.GetString(tag, offset, idLength);
            int length = header[3] == 2 ? (tag[offset + 3] << 16) | (tag[offset + 4] << 8) | tag[offset + 5]
                : header[3] == 4 ? SynchSafe(tag.AsSpan(offset + 4, 4)) : checked((int)Be32(tag, offset + 4));
            offset += frameHeaderSize;
            if (length <= 0 || length > tag.Length - offset) break;
            bool encoded = header[3] == 3 ? (tag[offset - 1] & 0xc0) != 0 : header[3] == 4 && (tag[offset - 1] & 0x4c) != 0;
            if (!encoded && id is "TIT2" or "TT2" or "TPE1" or "TP1" or "TALB" or "TAL")
            {
                string value = ReadId3Text(tag.AsSpan(offset, length));
                if (id is "TIT2" or "TT2") result.Title = value;
                else if (id is "TPE1" or "TP1") result.Artist = value;
                else result.Album = value;
            }
            offset += length;
        }
        return end;
    }

    private static string ReadId3Text(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2) return string.Empty;
        var text = bytes[1..];
        string value = bytes[0] switch
        {
            0 => Encoding.Latin1.GetString(text),
            1 when text.Length >= 2 && text[0] == 0xfe && text[1] == 0xff => Encoding.BigEndianUnicode.GetString(text[2..]),
            1 when text.Length >= 2 && text[0] == 0xff && text[1] == 0xfe => Encoding.Unicode.GetString(text[2..]),
            1 => Encoding.Unicode.GetString(text),
            2 => Encoding.BigEndianUnicode.GetString(text),
            3 => Encoding.UTF8.GetString(text),
            _ => string.Empty
        };
        return value.Trim('\0', '\ufeff', ' ').Replace("\0", " / ", StringComparison.Ordinal);
    }

    private static int SynchSafe(ReadOnlySpan<byte> value)
    {
        Require(value.Length >= 4 && (value[0] | value[1] | value[2] | value[3]) < 128);
        return (value[0] << 21) | (value[1] << 14) | (value[2] << 7) | value[3];
    }
    private static string LatinText(byte[] data, int offset, int count) => Encoding.Latin1.GetString(data, offset, count).Trim('\0', ' ');
    private static long Milliseconds(double count, double rate)
    {
        double value = count * 1000 / rate;
        Require(double.IsFinite(value) && value > 0 && value <= long.MaxValue);
        return Math.Max(1, (long)Math.Round(value));
    }
    private static byte[] ReadAt(FileStream stream, long offset, int count)
    {
        Require(offset >= 0 && count >= 0 && offset <= stream.Length - count);
        stream.Position = offset;
        var result = new byte[count];
        stream.ReadExactly(result);
        return result;
    }
    private static bool Is(byte[] bytes, int offset, string ascii)
    {
        if (offset < 0 || offset + ascii.Length > bytes.Length) return false;
        for (int i = 0; i < ascii.Length; i++) if (bytes[offset + i] != ascii[i]) return false;
        return true;
    }
    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
    private static ushort U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2));
    private static uint Be32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException("Invalid or truncated audio metadata.");
    }
}
