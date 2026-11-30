// Middleware sessions: what a set-up device holds to use the gateway (Gateway.cs) instead of a
// D365FO token. Got from /api/session with a request signed by the device key (TokenService.SessionAsync).
//
// A session is "payload.signature": the payload is base64url JSON {d: deviceId, r: D365FO resource,
// e: expiry (unix seconds)}, the signature base64url HMAC-SHA256 of the payload with SESSION_KEY. No
// state is kept: any instance of the Function App can check any session, and changing SESSION_KEY
// ends every session at once (devices simply ask for a new one).
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace HsMobileOps.TokenFunction;

public sealed record Session(string DeviceId, string Resource, DateTimeOffset Expires);

public sealed class SessionTokens
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(60);
    private readonly byte[] _key;

    /// <param name="keyBase64">SESSION_KEY: base64 of at least 32 random bytes (setup.ps1 makes one).</param>
    public SessionTokens(string? keyBase64)
    {
        byte[] key;
        try
        {
            key = Convert.FromBase64String(keyBase64 ?? "");
        }
        catch (FormatException)
        {
            key = [];
        }
        if (key.Length < 32) throw new ArgumentException("SESSION_KEY must be base64 of at least 32 bytes");
        _key = key;
    }

    public (string Token, DateTimeOffset Expires) Issue(string deviceId, string resource, DateTimeOffset now, TimeSpan? lifetime = null)
    {
        var expires = now + (lifetime ?? Lifetime);
        var payload = B64(Encoding.UTF8.GetBytes(new JsonObject
        {
            ["d"] = deviceId, ["r"] = resource, ["e"] = expires.ToUnixTimeSeconds(),
        }.ToJsonString()));
        return (payload + "." + B64(Sign(payload)), expires);
    }

    /// <summary>The session in <paramref name="token"/>, or null when it is malformed, tampered with or expired.</summary>
    public Session? Check(string? token, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 2000) return null;
        var dot = token.IndexOf('.');
        if (dot <= 0 || dot == token.Length - 1) return null;
        var payload = token[..dot];
        byte[] given;
        try
        {
            given = FromB64(token[(dot + 1)..]);
        }
        catch (FormatException)
        {
            return null;
        }
        if (!CryptographicOperations.FixedTimeEquals(given, Sign(payload))) return null;
        try
        {
            var json = JsonNode.Parse(Encoding.UTF8.GetString(FromB64(payload)))!.AsObject();
            var expires = DateTimeOffset.FromUnixTimeSeconds(json["e"]!.GetValue<long>());
            if (expires <= now) return null;
            return new Session(json["d"]!.GetValue<string>(), json["r"]!.GetValue<string>(), expires);
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or InvalidOperationException or NullReferenceException)
        {
            return null;
        }
    }

    private byte[] Sign(string payload) => HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes(payload));

    private static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromB64(string s)
    {
        var b = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(b.PadRight(b.Length + (4 - b.Length % 4) % 4, '='));
    }
}
