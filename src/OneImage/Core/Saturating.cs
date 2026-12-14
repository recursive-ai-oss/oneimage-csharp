namespace OneImage;

/// <summary>
/// Double to integer conversions that clamp instead of wrapping. From .NET 9 the plain cast already saturates (and maps NaN to 0)
/// on every platform; on .NET 8 an out-of-range cast gives a platform-dependent value (int.MinValue on x64), so the net8.0
/// build clamps explicitly to behave the same.
/// </summary>
internal static class Saturating
{
    /// <summary>The nearest <see cref="int"/> to <paramref name="value"/>, truncating toward zero; NaN is 0.</summary>
    public static int ToInt32(double value) =>
#if NET9_0_OR_GREATER
        (int)value;
#else
        double.IsNaN(value) ? 0 : value >= int.MaxValue ? int.MaxValue : value <= int.MinValue ? int.MinValue : (int)value;
#endif

    /// <summary>The nearest <see cref="int"/> to <paramref name="value"/>, truncating toward zero; NaN is 0.</summary>
    public static int ToInt32(float value) =>
#if NET9_0_OR_GREATER
        (int)value;
#else
        float.IsNaN(value) ? 0 : value >= int.MaxValue ? int.MaxValue : value <= int.MinValue ? int.MinValue : (int)value;
#endif

    /// <summary>The low byte of the saturated integer: what a plain <c>(byte)</c> cast gives on .NET 9 and later (values beyond the int range give 255 or 0, NaN gives 0).</summary>
    public static byte ToByte(double value) => (byte)ToInt32(value);

    /// <summary>The nearest <see cref="long"/> to <paramref name="value"/>, truncating toward zero; NaN is 0.</summary>
    public static long ToInt64(double value) =>
#if NET9_0_OR_GREATER
        (long)value;
#else
        double.IsNaN(value) ? 0 : value >= 9223372036854775807.0 ? long.MaxValue : value <= -9223372036854775808.0 ? long.MinValue : (long)value;
#endif
}
