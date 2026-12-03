using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace Runvoke.WinUI.Core;

internal static class MinisignVerifier
{
    // Exact plugins.updater.pubkey from src-tauri/tauri.conf.json. Never trust a manifest-supplied key.
    internal const string UpdaterPublicKey = "dW50cnVzdGVkIGNvbW1lbnQ6IG1pbmlzaWduIHB1YmxpYyBrZXk6IDE0QUZDODgwRUQyMjU5NzEKUldSeFdTTHRnTWl2RlBmcit5WTYvbXlwQ1NQUUpyU05DcnNRNWlidU9nbzVRalpQYmp6S0tGamoK";
    internal const int MaxEncodedTextLength = 16 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // Format and global-signature input match minisign-verify 0.2.5 (lib.rs:230-267,334-370)
    // and tauri-plugin-updater 2.10.1 (updater.rs:1453-1469). ED is NOT Ed25519ph.
    internal static async Task VerifyAsync(Stream file, string encodedSignature, string encodedPublicKey,
        long maximumBytes, CancellationToken cancellationToken = default)
    {
        var keyLines = DecodeLines(encodedPublicKey, 2);
        var lines = DecodeLines(encodedSignature, 4);
        if (!keyLines[0].StartsWith("untrusted comment: ", StringComparison.Ordinal) ||
            !lines[0].StartsWith("untrusted comment: ", StringComparison.Ordinal) ||
            !lines[2].StartsWith("trusted comment: ", StringComparison.Ordinal))
            throw InvalidFormat();
        var key = DecodeBase64(keyLines[1]);
        var packet = DecodeBase64(lines[1]);
        var global = DecodeBase64(lines[3]);
        if (key.Length != 42 || key[0] != (byte)'E' || key[1] != (byte)'d' ||
            packet.Length != 74 || packet[0] != (byte)'E' ||
            (packet[1] != (byte)'D' && packet[1] != (byte)'d') || global.Length != 64)
            throw InvalidFormat();
        if (!CryptographicOperations.FixedTimeEquals(key.AsSpan(2, 8), packet.AsSpan(2, 8)))
            throw new CryptographicException("更新包签名的密钥标识不匹配。");
        var publicKey = key.AsSpan(10, 32).ToArray();
        var signature = packet.AsSpan(10, 64).ToArray();
        var comment = StrictUtf8.GetBytes(lines[2][17..]);
        var globalMessage = new byte[signature.Length + comment.Length];
        signature.CopyTo(globalMessage, 0);
        comment.CopyTo(globalMessage, signature.Length);
        if (!Ed25519.Verify(global, 0, publicKey, 0, globalMessage, 0, globalMessage.Length))
            throw new CryptographicException("更新包可信注释签名校验失败。");

        var prehashed = packet[1] == (byte)'D';
        var digest = new Blake2bDigest(512);
        // Legacy Ed requires the original message; keep its allocation bounded by the download limit.
        using var original = prehashed ? null : new MemoryStream();
        var buffer = new byte[64 * 1024];
        long received = 0;
        while (true)
        {
            var count = await file.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (count == 0) break;
            if (count > maximumBytes - received) throw new InvalidDataException("更新包超过允许大小。");
            received += count;
            if (prehashed) digest.BlockUpdate(buffer, 0, count);
            else original!.Write(buffer, 0, count);
        }
        cancellationToken.ThrowIfCancellationRequested();
        byte[] message;
        int length;
        if (prehashed)
        {
            message = new byte[64];
            digest.DoFinal(message, 0);
            length = message.Length;
        }
        else
        {
            message = original!.GetBuffer();
            length = checked((int)original.Length);
        }
        if (!Ed25519.Verify(signature, 0, publicKey, 0, message, 0, length))
            throw new CryptographicException("更新包公钥签名校验失败，已阻止安装。");
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static string[] DecodeLines(string encoded, int count)
    {
        var bytes = DecodeBase64(encoded);
        string text;
        try { text = StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw InvalidFormat(); }
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length == count + 1 && lines[^1].Length == 0) lines = lines[..^1];
        if (lines.Length != count || lines.Any(line => line.Contains('\r') || line.Contains('\0')))
            throw InvalidFormat();
        return lines;
    }

    private static byte[] DecodeBase64(string encoded)
    {
        if (string.IsNullOrEmpty(encoded) || encoded.Length > MaxEncodedTextLength) throw InvalidFormat();
        // Allow only terminal newlines from .sig/.pub files, not embedded whitespace or ignored junk.
        encoded = encoded.TrimEnd('\r', '\n');
        if (encoded.Any(char.IsWhiteSpace)) throw InvalidFormat();
        try
        {
            var decoded = Convert.FromBase64String(encoded);
            if (!string.Equals(Convert.ToBase64String(decoded), encoded, StringComparison.Ordinal)) throw InvalidFormat();
            return decoded;
        }
        catch (FormatException) { throw InvalidFormat(); }
    }

    private static CryptographicException InvalidFormat() => new("更新包 minisign 签名或公钥格式无效。");
}
