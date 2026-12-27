using System.Buffers;

namespace TreeTools.IO;

public static class PathHelper
{
    private static readonly SearchValues<char> InvalidFileNameChars = SearchValues.Create(Path.GetInvalidFileNameChars());

    public static string SanitizeFileName
    (
        string? value,
        string  fallback,
        bool    trim = true
    )
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;

        var span = trim ? value.AsSpan().Trim() : value.AsSpan();
        if (span.IsEmpty)
            return fallback;

        if (!span.ContainsAny(InvalidFileNameChars))
            return span.Length == value.Length ? value : span.ToString();

        var buffer = span.Length <= 256 ? stackalloc char[span.Length] : new char[span.Length];
        for (var index = 0; index < span.Length; index++)
        {
            var character = span[index];
            buffer[index] = InvalidFileNameChars.Contains(character) ? '_' : character;
        }

        var sanitized = trim ? buffer.Trim() : buffer;
        return sanitized.IsEmpty || sanitized.IsWhiteSpace() ? fallback : sanitized.ToString();
    }
}
