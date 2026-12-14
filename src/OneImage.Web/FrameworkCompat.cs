namespace OneImage.Web;

// Small stand-ins for APIs that .NET 9 added, so the package builds for net8.0 with the same results. On net9 and later the
// framework's own methods are called.
internal static class FrameworkCompat
{
    /// <summary>Lowercase hexadecimal text of <paramref name="bytes"/>.</summary>
    public static string ToHexLower(ReadOnlySpan<byte> bytes) =>
#if NET9_0_OR_GREATER
        Convert.ToHexStringLower(bytes);
#else
        Convert.ToHexString(bytes).ToLowerInvariant();
#endif

    /// <summary>
    /// The nearest integer to <paramref name="value"/>, clamped to the int range, with NaN as 0. A plain cast does this from .NET 9; on .NET 8
    /// an out-of-range value gives int.MinValue, which would turn an oversized request into a 1-pixel one.
    /// </summary>
    public static int RoundToInt(double value)
    {
        double r = Math.Round(value);
#if NET9_0_OR_GREATER
        return (int)r;
#else
        return double.IsNaN(r) ? 0 : r >= int.MaxValue ? int.MaxValue : r <= int.MinValue ? int.MinValue : (int)r;
#endif
    }

    /// <summary>Writes <paramref name="data"/> to a new or truncated file.</summary>
    public static async Task WriteAllBytesAsync(string path, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
#if NET9_0_OR_GREATER
        await File.WriteAllBytesAsync(path, data, cancellationToken).ConfigureAwait(false);
#else
        var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 4096, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        }
#endif
    }
}
