using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Shellbridge;

/// <summary>
/// The session code: what the person at the PC reads out to their helper, and what every request must carry
/// (<see cref="RequestDispatcher"/> checks it). The agent never sends the code itself, only its hash with the
/// routing id (hello's codeHash).
/// </summary>
sealed class SessionCode(string? fixedCode)
{
    public const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    // With Start with Windows on, the PC's fixed code (and no idle end); otherwise a new one every session.
    readonly string code = fixedCode ?? New();

    /// <summary>Whether this is the PC's fixed code (Start with Windows).</summary>
    public bool Fixed { get; } = fixedCode is not null;

    /// <summary>The code as the window shows it, in two halves.</summary>
    public string Display => code.Length == 6 ? $"{code[..3]}-{code[3..]}" : code;

    public static string New() => Random(6);

    /// <summary>Random characters from the code's alphabet: codes, and the relay's routing id.</summary>
    public static string Random(int length) =>
        string.Concat(Enumerable.Range(0, length).Select(_ => Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]));

    /// <summary>hello's codeHash: lowercase hex SHA-256 of "sid:code", which the relay finds the session by.</summary>
    public string Hash(string sid) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{sid}:{code}"))).ToLowerInvariant();

    /// <summary>Whether a request carries this code: SHA-256 of both, compared in fixed time.</summary>
    public bool Matches(JsonElement m)
    {
        if (!m.TryGetProperty("code", out var c) || c.ValueKind != JsonValueKind.String) return false;
        var given = SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(c.GetString())));
        var mine = SHA256.HashData(Encoding.UTF8.GetBytes(code));
        return CryptographicOperations.FixedTimeEquals(given, mine);
    }

    static string Normalize(string? s) => new((s ?? "").ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
}
