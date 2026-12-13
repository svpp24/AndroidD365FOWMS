// Portal MFA (user, 13 Dec 2026: "Authenticator app"): RFC 6238 time-based codes, 6 digits, 30 seconds,
// HMAC-SHA1 (what Microsoft, Google and other authenticator apps use for otpauth:// QR codes).
using System.Security.Cryptography;
using System.Text;

namespace HsMobileOps.TokenFunction.Users;

public static class Totp
{
    public const int Digits = 6, PeriodSeconds = 30;
    private const string Base32Chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(20);

    public static long Step(DateTimeOffset at) => at.ToUnixTimeSeconds() / PeriodSeconds;

    public static string Code(byte[] secret, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        for (var i = 7; i >= 0; i--) { counter[i] = (byte)(step & 0xFF); step >>= 8; }
        var hash = HMACSHA1.HashData(secret, counter);
        var offset = hash[^1] & 0x0F;
        var value = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (value % 1_000_000).ToString("D6");
    }

    /// <summary>The step the code is for (now, or one step either side for a slow clock), or null.</summary>
    public static long? Match(byte[] secret, string code, DateTimeOffset now)
    {
        code = new string((code ?? "").Where(char.IsDigit).ToArray());
        if (code.Length != Digits) return null;
        var step = Step(now);
        foreach (var s in new[] { step, step - 1, step + 1 })
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(secret, s)), Encoding.ASCII.GetBytes(code))) return s;
        return null;
    }

    public static string Base32(byte[] data)
    {
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b; bits += 8;
            while (bits >= 5) { sb.Append(Base32Chars[(buffer >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) sb.Append(Base32Chars[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    /// <summary>The QR's text: the app shows "Inventory hub" and the user ID.</summary>
    public static string Uri(string issuer, string account, byte[] secret) =>
        $"otpauth://totp/{System.Uri.EscapeDataString(issuer)}:{System.Uri.EscapeDataString(account)}?secret={Base32(secret)}&issuer={System.Uri.EscapeDataString(issuer)}&digits={Digits}&period={PeriodSeconds}";

    /// <summary>The secret as kept in storage: AES-GCM under a key derived from SESSION_KEY (nonce|tag|data, base64).</summary>
    public static string Seal(byte[] key, byte[] secret)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var data = new byte[secret.Length];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, secret, data, tag);
        return Convert.ToBase64String([.. nonce, .. tag, .. data]);
    }

    public static byte[]? Open(byte[] key, string sealedText)
    {
        try
        {
            var all = Convert.FromBase64String(sealedText);
            if (all.Length < 29) return null;
            var data = new byte[all.Length - 28];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(all[..12], all[28..], all[12..28], data);
            return data;
        }
        catch (Exception e) when (e is FormatException or CryptographicException) { return null; }
    }
}
