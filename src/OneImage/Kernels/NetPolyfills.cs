#if !NET9_0_OR_GREATER
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace OneImage.Kernels;

// .NET 8 lacks several cross-platform vector helpers that .NET 9 added. These stand-ins give the same results for the inputs
// the kernels pass (finite, in range) so the net8.0 build computes the same bytes as net10.0. Each uses the hardware conversion
// directly where one exists, and a per-lane scalar fallback elsewhere. The net9+ builds call the framework's own methods.
internal static class VectorPolyfills
{
    extension(Vector128)
    {
        /// <summary>Truncating float to int conversion; out-of-range lanes are unspecified, as in the framework's Native variant.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<int> ConvertToInt32Native(Vector128<float> vector)
        {
            if (Sse2.IsSupported)
            {
                return Sse2.ConvertToVector128Int32WithTruncation(vector);
            }

            if (AdvSimd.IsSupported)
            {
                return AdvSimd.ConvertToInt32RoundToZero(vector);
            }

            return Vector128.ConvertToInt32(vector);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<float> MinNative(Vector128<float> left, Vector128<float> right) => Vector128.Min(left, right);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<float> MaxNative(Vector128<float> left, Vector128<float> right) => Vector128.Max(left, right);

        /// <summary>Rounds each lane to the nearest integer, ties to even.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector128<float> Round(Vector128<float> vector)
        {
            if (Sse41.IsSupported)
            {
                return Sse41.RoundToNearestInteger(vector);
            }

            if (AdvSimd.IsSupported)
            {
                return AdvSimd.RoundToNearest(vector);
            }

            return Vector128.Create(MathF.Round(vector.GetElement(0)), MathF.Round(vector.GetElement(1)), MathF.Round(vector.GetElement(2)), MathF.Round(vector.GetElement(3)));
        }
    }

    extension(Vector256)
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<int> ConvertToInt32Native(Vector256<float> vector)
        {
            if (Avx.IsSupported)
            {
                return Avx.ConvertToVector256Int32WithTruncation(vector);
            }

            return Vector256.Create(Vector128.ConvertToInt32Native(vector.GetLower()), Vector128.ConvertToInt32Native(vector.GetUpper()));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<float> MinNative(Vector256<float> left, Vector256<float> right) => Vector256.Min(left, right);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<float> MaxNative(Vector256<float> left, Vector256<float> right) => Vector256.Max(left, right);

        /// <summary>Rounds each lane to the nearest integer, ties to even.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector256<float> Round(Vector256<float> vector)
        {
            if (Avx.IsSupported)
            {
                return Avx.RoundToNearestInteger(vector);
            }

            return Vector256.Create(Vector128.Round(vector.GetLower()), Vector128.Round(vector.GetUpper()));
        }
    }
}

/// <summary>Lane indices 0, 1, 2, … for <see cref="Vector{T}"/> of int, which .NET 9 exposes as <c>Vector&lt;int&gt;.Indices</c>.</summary>
internal static class VectorIndexPolyfills
{
    private static readonly Vector<int> Lanes = CreateLanes();

    private static Vector<int> CreateLanes()
    {
        var lanes = new int[Vector<int>.Count];
        for (int i = 0; i < lanes.Length; i++)
        {
            lanes[i] = i;
        }

        return new Vector<int>(lanes);
    }

    extension(Vector<int>)
    {
        public static Vector<int> Indices => Lanes;
    }
}
#endif
