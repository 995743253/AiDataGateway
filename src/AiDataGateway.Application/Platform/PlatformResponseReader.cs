using System.Text;

namespace AiDataGateway.Application.Platform;

/// <summary>Reads a platform response body with a hard character limit, so an oversized answer never has to be held in memory.</summary>
public static class PlatformResponseReader
{
    private const int BufferCharacters = 65_536;

    /// <summary>Returns at most <paramref name="maxCharacters"/> characters; the flag is true when more were waiting.</summary>
    public static async Task<(string Text, bool Truncated)> ReadAsync(HttpContent content, int maxCharacters, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = new StringBuilder(Math.Min(maxCharacters, BufferCharacters));
        var buffer = new char[BufferCharacters];

        while (text.Length <= maxCharacters)
        {
            var wanted = Math.Min(buffer.Length, maxCharacters + 1 - text.Length);
            var read = await reader.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken);
            if (read == 0) break;
            text.Append(buffer, 0, read);
        }

        return text.Length <= maxCharacters ? (text.ToString(), false) : (text.ToString(0, maxCharacters), true);
    }
}
