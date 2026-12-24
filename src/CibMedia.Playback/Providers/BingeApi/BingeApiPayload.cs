using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace CibMedia.Playback.Providers.BingeApi;

// The player's BBCrypto reply envelope: base64url of a 16-byte IV followed by ciphertext, XORed in
// 32-byte blocks with SHA-256(key || IV || big-endian counter). The key is SHA-256(apiKey || ticket).
internal static class BingeApiPayload
{
    private const int IvLength = 16;
    private const int KeyLength = 32;
    private const int CounterLength = 4;
    private const int BlockLength = 32;

    public static byte[] DeriveKey(string apiKey, string ticket)
    {
        return SHA256.HashData(Encoding.UTF8.GetBytes(apiKey + ticket));
    }

    public static string? Decrypt(string value, byte[] key)
    {
        var payload = DecodeBase64Url(value);
        if (payload.Length <= IvLength || key.Length is not KeyLength) return null;

        var iv = payload.AsSpan(0, IvLength);
        var cipher = payload.AsSpan(IvLength);
        var plain = new byte[cipher.Length];
        Span<byte> input = stackalloc byte[KeyLength + IvLength + CounterLength];
        key.AsSpan().CopyTo(input);
        iv.CopyTo(input[KeyLength..]);
        Span<byte> stream = stackalloc byte[BlockLength];

        for (int offset = 0, counter = 0; offset < cipher.Length; offset += BlockLength, counter++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(input[(KeyLength + IvLength)..], (uint)counter);
            SHA256.HashData(input, stream);

            var length = Math.Min(BlockLength, cipher.Length - offset);
            for (var index = 0; index < length; index++)
                plain[offset + index] = (byte)(cipher[offset + index] ^ stream[index]);
        }

        return Encoding.UTF8.GetString(plain);
    }

    private static byte[] DecodeBase64Url(string value)
    {
        var bytes = new List<byte>(value.Length * 3 / 4);
        var accumulator = 0;
        var bits = 0;

        foreach (var character in value)
        {
            var digit = Digit(character);
            if (digit < 0) continue;

            accumulator = (accumulator << 6) | digit;
            bits += 6;
            if (bits < 8) continue;

            bits -= 8;
            bytes.Add((byte)((accumulator >> bits) & 0xFF));
        }

        return [.. bytes];
    }

    private static int Digit(char character)
    {
        return character switch
        {
            >= 'A' and <= 'Z' => character - 'A',
            >= 'a' and <= 'z' => character - 'a' + 26,
            >= '0' and <= '9' => character - '0' + 52,
            '-' or '+' => 62,
            '_' or '/' => 63,
            _ => -1
        };
    }
}
