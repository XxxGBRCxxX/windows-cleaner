using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace WindowsCleaner.Core.Ipc;

/// <summary>
/// 命名管道上的帧格式（任务书 3「命名管道 + 消息完整性校验」）：
///   [4 字节魔数 "PTF1"][4 字节小端长度][32 字节 HMAC-SHA256][payload]
/// HMAC 的键由管道名派生。这里要说实话：它的作用是「防篡改 / 防错帧 / 防串话」，
/// 不是对抗同一个用户下已经能写进程内存的对手——那种对手本来就能直接读 Worker 的内存。
/// 真正的隔离来自 PipeOptions.CurrentUserOnly（别的用户连不上）。
/// </summary>
public static class PipeFrame
{
    public static ReadOnlySpan<byte> Magic => "PTF1"u8;

    public const int LengthOffset = 4;
    public const int MacOffset = 8;
    public const int MacSize = 32;
    public const int HeaderSize = 8 + MacSize;
    public const int MaxPayload = 16 * 1024 * 1024;

    public static byte[] DeriveKey(string pipeName) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("WindowsCleaner/v1/" + pipeName.ToLowerInvariant()));

    public static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> payload, byte[] key, CancellationToken ct)
    {
        if (payload.Length > MaxPayload) throw new InvalidOperationException("帧太大：" + payload.Length);

        var header = new byte[HeaderSize];
        Magic.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(LengthOffset), payload.Length);

        var mac = ComputeMac(header, payload, key);
        mac.CopyTo(header, MacOffset);

        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>读一帧。流干净结束时返回 null（对端正常关闭）。</summary>
    public static async Task<byte[]?> ReadAsync(Stream stream, byte[] key, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        var got = await ReadExactAsync(stream, header, ct).ConfigureAwait(false);
        if (got == 0) return null;
        if (got < HeaderSize) throw new InvalidDataException("帧头不完整");

        if (!header.AsSpan(0, 4).SequenceEqual(Magic)) throw new InvalidDataException("帧魔数不对，不是本程序的管道");

        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(LengthOffset));
        if (length < 0 || length > MaxPayload) throw new InvalidDataException("帧长度非法：" + length);

        var payload = new byte[length];
        if (length > 0 && await ReadExactAsync(stream, payload, ct).ConfigureAwait(false) < length)
            throw new InvalidDataException("帧体不完整");

        var expected = ComputeMac(header, payload, key);
        if (!CryptographicOperations.FixedTimeEquals(expected, header.AsSpan(MacOffset, MacSize)))
            throw new InvalidDataException("消息完整性校验失败（HMAC 不匹配）");

        return payload;
    }

    private static byte[] ComputeMac(byte[] header, ReadOnlyMemory<byte> payload, byte[] key)
    {
        using var hmac = new HMACSHA256(key);
        hmac.TransformBlock(header, 0, LengthOffset, null, 0);
        if (!payload.IsEmpty) hmac.TransformBlock(payload.ToArray(), 0, payload.Length, null, 0);
        hmac.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return hmac.Hash!;
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset), ct).ConfigureAwait(false);
            if (n == 0) break;
            offset += n;
        }
        return offset;
    }
}
