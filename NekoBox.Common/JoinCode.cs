using System.Security.Cryptography;

namespace NekoBox.Common;

public static class JoinCode
{
    // No I, O, 0 or 1, which are easily confused.
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int Length = 12;

    public static string Create() => RandomNumberGenerator.GetString(Alphabet, Length);

    /// <summary>Strips separators and case. Returns null if the text cannot be a join code.</summary>
    public static string? Normalize(string? text)
    {
        if (text is null || text.Length > 64)
        {
            return null;
        }

        var code = new string(text.Where(c => c != '-' && !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();
        return code.Length == Length && code.All(c => Alphabet.Contains(c)) ? code : null;
    }

    public static string Format(string code) => string.Join('-', code.Chunk(4).Select(part => new string(part)));
}
