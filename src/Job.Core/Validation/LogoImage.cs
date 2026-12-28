namespace Job.Core.Validation;

/// <summary>
/// Uploaded company logo rules: PNG, JPEG or WebP up to 2 MB. The format is detected from the file
/// signature, never from the client's Content-Type header.
/// </summary>
public static class LogoImage
{
    public const int MaxBytes = 2 * 1024 * 1024;
    public const int MaxKilobytes = MaxBytes / 1024;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool TryDetectContentType(ReadOnlySpan<byte> bytes, out string contentType)
    {
        if (bytes.Length >= PngSignature.Length && bytes[..PngSignature.Length].SequenceEqual(PngSignature))
        {
            contentType = "image/png";
            return true;
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            contentType = "image/jpeg";
            return true;
        }

        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            contentType = "image/webp";
            return true;
        }

        contentType = "";
        return false;
    }
}
