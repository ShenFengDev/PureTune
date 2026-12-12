using System.Buffers.Binary;
using System.IO;
using System.Text;

internal static class AudioFixtures
{
    public static string Wave(string path, bool tags = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var contents = new MemoryStream();
        using (var writer = new BinaryWriter(contents, Encoding.UTF8, true))
        {
            writer.Write(Encoding.ASCII.GetBytes("WAVE"));
            using var format = new MemoryStream();
            using (var f = new BinaryWriter(format, Encoding.UTF8, true))
            {
                f.Write((ushort)1); f.Write((ushort)1); f.Write(8000U); f.Write(16000U); f.Write((ushort)2); f.Write((ushort)16);
            }
            Chunk(writer, "fmt ", format.ToArray());
            if (tags)
            {
                using var info = new MemoryStream();
                using (var i = new BinaryWriter(info, Encoding.UTF8, true))
                {
                    i.Write(Encoding.ASCII.GetBytes("INFO"));
                    Chunk(i, "INAM", Encoding.UTF8.GetBytes("测试标题\0"));
                    Chunk(i, "IART", Encoding.UTF8.GetBytes("测试歌手\0"));
                    Chunk(i, "IPRD", Encoding.UTF8.GetBytes("测试专辑\0"));
                }
                Chunk(writer, "LIST", info.ToArray());
            }
            Chunk(writer, "data", new byte[16000]);
        }
        using var output = File.Create(path);
        using var header = new BinaryWriter(output);
        header.Write(Encoding.ASCII.GetBytes("RIFF")); header.Write((uint)contents.Length); header.Write(contents.ToArray());
        return path;
    }

    // Header/container fixtures test bounded metadata extraction; only Wave is a complete PCM audio fixture.
    public static string Flac(string path)
    {
        using var file = File.Create(path);
        file.Write("fLaC"u8);
        file.Write([0, 0, 0, 34]);
        var streamInfo = new byte[34];
        BinaryPrimitives.WriteUInt16BigEndian(streamInfo, 4096);
        BinaryPrimitives.WriteUInt16BigEndian(streamInfo.AsSpan(2), 4096);
        ulong packed = (48000UL << 44) | (15UL << 36) | 48000UL;
        BinaryPrimitives.WriteUInt64BigEndian(streamInfo.AsSpan(10), packed);
        file.Write(streamInfo);
        var comments = VorbisComments();
        file.Write([(byte)0x84, (byte)(comments.Length >> 16), (byte)(comments.Length >> 8), (byte)comments.Length]);
        file.Write(comments);
        file.Write([0xff, 0xf8, 0x69, 0, 0, 0]);
        return path;
    }

    public static string Aiff(string path)
    {
        using var data = new MemoryStream();
        using (var chunks = new BinaryWriter(data, Encoding.UTF8, true))
        {
            chunks.Write("AIFF"u8);
            var common = new byte[18];
            BinaryPrimitives.WriteUInt16BigEndian(common, 1);
            BinaryPrimitives.WriteUInt32BigEndian(common.AsSpan(2), 8000);
            BinaryPrimitives.WriteUInt16BigEndian(common.AsSpan(6), 16);
            BinaryPrimitives.WriteUInt16BigEndian(common.AsSpan(8), 0x400b);
            BinaryPrimitives.WriteUInt64BigEndian(common.AsSpan(10), 0xfa00000000000000UL);
            Chunk(chunks, "COMM", common, bigEndian: true);
            Chunk(chunks, "NAME", Encoding.UTF8.GetBytes("测试标题"), bigEndian: true);
            Chunk(chunks, "AUTH", Encoding.UTF8.GetBytes("测试歌手"), bigEndian: true);
            Chunk(chunks, "SSND", new byte[16008], bigEndian: true);
        }
        using var file = File.Create(path);
        file.Write("FORM"u8);
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        file.Write(length); file.Write(data.ToArray());
        return path;
    }

    public static string Ogg(string path)
    {
        using var file = File.Create(path);
        var identify = new byte[30];
        identify[0] = 1; "vorbis"u8.CopyTo(identify.AsSpan(1)); identify[11] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(identify.AsSpan(12), 48000);
        identify[28] = 0x88; identify[29] = 1;
        OggPage(file, identify, 0, 0, 2);
        byte[] comments = [3, .. "vorbis"u8.ToArray(), .. VorbisComments(), 1];
        OggPage(file, comments, 1, 0, 0);
        OggPage(file, [0], 2, 48000, 4);
        return path;
    }

    public static string Mpeg(string path, int layer = 3, bool tags = true, bool xing = true)
    {
        using var output = File.Create(path);
        if (tags)
        {
            using var frames = new MemoryStream();
            using var writer = new BinaryWriter(frames, Encoding.UTF8, true);
            foreach (var (key, text) in new[] { ("TIT2", "测试标题"), ("TPE1", "测试歌手"), ("TALB", "测试专辑") })
            {
                byte[] value = [3, .. Encoding.UTF8.GetBytes(text)];
                writer.Write(Encoding.ASCII.GetBytes(key));
                var size = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(size, value.Length); writer.Write(size);
                writer.Write((ushort)0); writer.Write(value);
            }
            int length = (int)frames.Length;
            output.Write([73, 68, 51, 3, 0, 0, (byte)(length >> 21), (byte)((length >> 14) & 127), (byte)((length >> 7) & 127), (byte)(length & 127)]);
            output.Write(frames.ToArray());
        }
        int frameLength = layer == 1 ? 312 : layer == 2 ? 522 : 417;
        byte second = layer == 1 ? (byte)0xff : layer == 2 ? (byte)0xfd : (byte)0xfb;
        for (int i = 0; i < 4; i++)
        {
            var frame = new byte[frameLength];
            frame[0] = 0xff; frame[1] = second; frame[2] = 0x90; frame[3] = 0;
            if (i == 0 && layer == 3 && xing)
            {
                "Xing"u8.CopyTo(frame.AsSpan(36));
                BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(40), 1);
                BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(44), 100);
            }
            output.Write(frame);
        }
        return path;
    }

    private static byte[] VorbisComments()
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data, Encoding.UTF8, true);
        var vendor = Encoding.UTF8.GetBytes("PureTune checks");
        writer.Write((uint)vendor.Length); writer.Write(vendor); writer.Write(3U);
        foreach (var comment in new[] { "TITLE=测试标题", "ARTIST=测试歌手", "ALBUM=测试专辑" })
        {
            var bytes = Encoding.UTF8.GetBytes(comment);
            writer.Write((uint)bytes.Length); writer.Write(bytes);
        }
        return data.ToArray();
    }

    private static void OggPage(Stream file, byte[] body, uint sequence, long granule, byte flags)
    {
        var page = new byte[28];
        "OggS"u8.CopyTo(page); page[5] = flags;
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(6), granule);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(14), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(18), sequence);
        page[26] = 1; page[27] = checked((byte)body.Length);
        file.Write(page); file.Write(body);
    }

    private static void Chunk(BinaryWriter writer, string name, byte[] data, bool bigEndian = false)
    {
        writer.Write(Encoding.ASCII.GetBytes(name));
        if (bigEndian)
        {
            var size = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(size, (uint)data.Length); writer.Write(size);
        }
        else writer.Write((uint)data.Length);
        writer.Write(data);
        if ((data.Length & 1) != 0) writer.Write((byte)0);
    }
}
