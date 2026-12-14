using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace OneImage.Kernels;

/// <summary>
/// Float to int lane conversions that saturate and map NaN to 0, as <c>Vector128.ConvertToInt32</c> does from .NET 9. On .NET 8 the
/// framework method returns int.MinValue for NaN and, on x64, for values of 2^31 or more, so a very large sample would clamp to the
/// wrong end. From .NET 9 these call the framework's methods.
/// </summary>
internal static class SaturatingVector
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<int> ConvertToInt32(Vector128<float> vector)
    {
#if NET9_0_OR_GREATER
        return Vector128.ConvertToInt32(vector);
#else
        Vector128<int> r = Vector128.ConvertToInt32(vector);
        r = Vector128.ConditionalSelect(Vector128.GreaterThanOrEqual(vector, Vector128.Create(2147483648f)).AsInt32(), Vector128.Create(int.MaxValue), r);
        return Vector128.ConditionalSelect(Vector128.Equals(vector, vector).AsInt32(), r, Vector128<int>.Zero);
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<int> ConvertToInt32(Vector256<float> vector)
    {
#if NET9_0_OR_GREATER
        return Vector256.ConvertToInt32(vector);
#else
        Vector256<int> r = Vector256.ConvertToInt32(vector);
        r = Vector256.ConditionalSelect(Vector256.GreaterThanOrEqual(vector, Vector256.Create(2147483648f)).AsInt32(), Vector256.Create(int.MaxValue), r);
        return Vector256.ConditionalSelect(Vector256.Equals(vector, vector).AsInt32(), r, Vector256<int>.Zero);
#endif
    }
}
