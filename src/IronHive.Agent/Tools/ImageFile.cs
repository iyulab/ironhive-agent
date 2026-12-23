namespace IronHive.Agent.Tools;

/// <summary>The image formats every provider takes, told by the first bytes of a file rather than by its name.</summary>
internal static class ImageFile
{
    // The smallest limit of the providers is 5 MB for the base64 text, which is a third longer than the file.
    internal const long MaxBytes = 5L * 1024 * 1024 * 3 / 4;

    /// <summary>The media type of the image in the file, or <c>null</c> when it is none.</summary>
    internal static async Task<string?> KindOfAsync(string fullPath, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 0, FileOptions.Asynchronous);
        var head = new byte[12];
        var read = await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellationToken);
        return KindOf(head.AsSpan(0, read));
    }

    internal static string? KindOf(ReadOnlySpan<byte> start) =>
        start.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]) ? "image/png"
        : start.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? "image/jpeg"
        : start.StartsWith("GIF87a"u8) || start.StartsWith("GIF89a"u8) ? "image/gif"
        : start.Length >= 12 && start.StartsWith("RIFF"u8) && start[8..].StartsWith("WEBP"u8) ? "image/webp"
        : null;
}
