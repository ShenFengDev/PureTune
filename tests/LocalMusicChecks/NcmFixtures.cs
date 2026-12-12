using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

internal static class NcmFixtures
{
    public const string Metadata = "{\"musicName\":\"容器测试标题 🎵\",\"artist\":[[\"歌手甲\",1],[\"歌手乙\",2]],\"album\":\"本地专辑\",\"duration\":2612,\"format\":\"flac\"}";
    private static readonly byte[] AudioKey = Enumerable.Range(0, 193).Select(i => (byte)(i * 73 + 19)).ToArray();
    private static readonly byte[] KeyEncryptionKey = Encoding.ASCII.GetBytes("hzHRAmso5kInbaxW");
    private static readonly byte[] TagEncryptionKey = Encoding.ASCII.GetBytes("#14ljk_!\\]&0U<'(");

    // These are deterministic signature/container fixtures, not claims of complete playable audio.
    public static byte[] Audio(string format, int length = 65573)
    {
        var audio = new byte[length];
        for (int i = 0; i < audio.Length; i++) audio[i] = (byte)(i * 31 + (i >> 8) * 17);
        if (format == "flac")
        {
            "fLaC"u8.CopyTo(audio);
            audio[4] = 0x80; audio[5] = 0; audio[6] = 0; audio[7] = 34;
            audio.AsSpan(8, 34).Clear();
            BinaryPrimitives.WriteUInt16BigEndian(audio.AsSpan(8), 4096);
            BinaryPrimitives.WriteUInt16BigEndian(audio.AsSpan(10), 4096);
            BinaryPrimitives.WriteUInt64BigEndian(audio.AsSpan(18), (48000UL << 44) | (15UL << 36) | 48000UL);
            audio[42] = 0xff; audio[43] = 0xf8;
        }
        else
        {
            int offset = 0;
            if (format == "id3")
            {
                audio.AsSpan(0, 10).Clear(); "ID3"u8.CopyTo(audio); audio[3] = 4;
                offset = 10;
            }
            audio[offset] = 0xff; audio[offset + 1] = 0xfb; audio[offset + 2] = 0x90; audio[offset + 3] = 0;
        }
        return audio;
    }

    public static Container Create(string path, byte[] audio, string? metadata = Metadata, int coverCapacity = 0, int imageLength = 0,
        byte[]? rawMetadata = null, byte[]? clearKey = null, bool invalidKeyPadding = false, bool invalidMetadataPadding = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var output = File.Create(path);
        Container result = WriteHeader(output, path, audio.Length, metadata, coverCapacity, imageLength, rawMetadata, clearKey, invalidKeyPadding, invalidMetadataPadding);
        WriteEncryptedAudio(output, audio.Length, i => audio[(int)i]);
        return result;
    }

    public static Container Large(string path, int length)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var output = File.Create(path);
        Container result = WriteHeader(output, path, length, Metadata, 0, 0, null, null, false, false);
        byte[] first = Audio("mpeg", 512);
        WriteEncryptedAudio(output, length, i => i < first.Length ? first[(int)i] : (byte)(i * 31 + (i >> 8) * 17));
        return result;
    }

    public static byte[] EncodedMetadata(string clear, bool invalidPadding = false)
    {
        byte[] encrypted = Encrypt(Encoding.UTF8.GetBytes(clear), TagEncryptionKey, invalidPadding);
        return Xor(Encoding.ASCII.GetBytes("163 key(Don't modify):" + Convert.ToBase64String(encrypted)), 0x63);
    }

    public static byte[] MaskedMetadata(string clear) => Xor(Encoding.ASCII.GetBytes(clear), 0x63);

    private static Container WriteHeader(Stream output, string path, int audioLength, string? metadata, int coverCapacity, int imageLength,
        byte[]? rawMetadata, byte[]? clearKey, bool invalidKeyPadding, bool invalidMetadataPadding)
    {
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        writer.Write("CTENFDAM"u8); writer.Write((ushort)0);
        byte[] encryptedKey = Xor(Encrypt(clearKey ?? [.. "neteasecloudmusic"u8, .. AudioKey], KeyEncryptionKey, invalidKeyPadding), 0x64);
        writer.Write((uint)encryptedKey.Length);
        int keyOffset = (int)output.Position;
        writer.Write(encryptedKey);
        byte[] tags = rawMetadata ?? (metadata is null ? [] : EncodedMetadata("music:" + metadata, invalidMetadataPadding));
        int metadataLengthOffset = (int)output.Position;
        writer.Write((uint)tags.Length);
        int metadataOffset = (int)output.Position;
        writer.Write(tags); writer.Write(0U); writer.Write((byte)1);
        int coverCapacityOffset = (int)output.Position;
        writer.Write((uint)coverCapacity); writer.Write((uint)imageLength);
        for (int i = 0; i < coverCapacity; i++) writer.Write((byte)(i * 13 + 7));
        return new Container(path, keyOffset, encryptedKey.Length, metadataLengthOffset, metadataOffset, tags.Length, coverCapacityOffset,
            coverCapacityOffset + 4, (int)output.Position, audioLength);
    }

    private static byte[] Encrypt(byte[] clear, byte[] key, bool invalidPadding)
    {
        // Build padding explicitly here so corruption fixtures have a deterministic invalid last byte.
        int padding = 16 - clear.Length % 16;
        var blocks = new byte[clear.Length + padding];
        clear.CopyTo(blocks, 0); blocks.AsSpan(clear.Length).Fill((byte)padding);
        if (invalidPadding) blocks[^1] = 0;
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptEcb(blocks, PaddingMode.None);
    }

    private static byte[] Xor(byte[] bytes, byte value)
    {
        for (int i = 0; i < bytes.Length; i++) bytes[i] ^= value;
        return bytes;
    }

    private static void WriteEncryptedAudio(Stream output, int count, Func<long, byte> sample)
    {
        // Fixture encoder is independent of production methods and emits deliberately unaligned chunks.
        int[] permutation = Enumerable.Range(0, 256).ToArray();
        int slot = 0;
        for (int round = 0; round != 256; round++)
        {
            slot = (slot + permutation[round] + AudioKey[round % AudioKey.Length]) % 256;
            int previous = permutation[round]; permutation[round] = permutation[slot]; permutation[slot] = previous;
        }
        var period = new byte[256];
        for (int position = 0; position != 256; position++)
        {
            int next = (position + 1) % 256;
            int inner = permutation[(permutation[next] + next) % 256];
            period[position] = (byte)permutation[(permutation[next] + inner) % 256];
        }
        var buffer = new byte[8191];
        for (long start = 0; start < count;)
        {
            int available = (int)Math.Min(buffer.Length, count - start);
            for (int i = 0; i < available; i++) buffer[i] = (byte)(sample(start + i) ^ period[(int)((start + i) % 256)]);
            output.Write(buffer, 0, available);
            start += available;
        }
    }

    internal sealed record Container(string Path, int KeyOffset, int KeyLength, int MetadataLengthOffset, int MetadataOffset,
        int MetadataLength, int CoverCapacityOffset, int ImageLengthOffset, int AudioOffset, int AudioLength);
}
