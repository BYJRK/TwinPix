using System;
using System.Buffers;
using System.IO;
using System.IO.Hashing;
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace TwinPix.Services;

/// <summary>
/// 基于 AVX2 / FMA / Vector256 / TensorPrimitives / POPCNT 的零分配图像特征哈希与比对引擎。
/// </summary>
public static class SimdImageHasher
{
    // 预计算的 8×32 二维可分离 DCT-II 正交基底矩阵（每行 32 个 float，完美对齐 4 个 Vector256<float>）
    private static readonly float[] DctBasis8x32 = CreateDctBasis8x32();

    private static float[] CreateDctBasis8x32()
    {
        float[] basis = new float[8 * 32];
        double scale0 = Math.Sqrt(1.0 / 32.0);
        double scaleAc = Math.Sqrt(2.0 / 32.0);

        for (int u = 0; u < 8; u++)
        {
            double alpha = u == 0 ? scale0 : scaleAc;
            for (int x = 0; x < 32; x++)
            {
                basis[(u * 32) + x] = (float)(alpha * Math.Cos(((2 * x) + 1) * u * Math.PI / 64.0));
            }
        }

        return basis;
    }

    /// <summary>
    /// 计算标准 64-bit 2D-DCT 感知哈希（PHash）。输入必须为 32×32（1024 字节）单通道灰度像素。
    /// </summary>
    public static unsafe ulong ComputePHash64(ReadOnlySpan<byte> gray32x32)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(gray32x32.Length, 1024);

        Span<float> pixels = stackalloc float[1024];

        // 1. AVX2 硬件指令加速 byte[1024] -> float[1024] 零扩展与浮点转换
        if (Avx2.IsSupported)
        {
            fixed (byte* srcPtr = gray32x32)
            fixed (float* dstPtr = pixels)
            {
                for (int i = 0; i < 1024; i += 8)
                {
                    Vector256<int> intVec = Avx2.ConvertToVector256Int32(srcPtr + i);
                    Vector256<float> floatVec = Avx.ConvertToVector256Single(intVec);
                    Avx.Store(dstPtr + i, floatVec);
                }
            }
        }
        else
        {
            for (int i = 0; i < 1024; i++)
            {
                pixels[i] = gray32x32[i];
            }
        }

        // 2. 第一趟纵向变换：U[8×32] = Basis[8×32] * Image[32×32]，使用 Vector256 + FMA 四路寄存器展开
        Span<float> uMatrix = stackalloc float[8 * 32];
        ReadOnlySpan<float> basis = DctBasis8x32;

        if (Vector256.IsHardwareAccelerated)
        {
            ref float pixelsRef = ref MemoryMarshal.GetReference(pixels);
            ref float basisRef = ref MemoryMarshal.GetReference(basis);
            ref float uRef = ref MemoryMarshal.GetReference(uMatrix);

            for (int u = 0; u < 8; u++)
            {
                Vector256<float> acc0 = Vector256<float>.Zero;
                Vector256<float> acc1 = Vector256<float>.Zero;
                Vector256<float> acc2 = Vector256<float>.Zero;
                Vector256<float> acc3 = Vector256<float>.Zero;

                int basisRowOffset = u * 32;
                for (int y = 0; y < 32; y++)
                {
                    Vector256<float> c = Vector256.Create(Unsafe.Add(ref basisRef, basisRowOffset + y));
                    int imgRowOffset = y * 32;

                    Vector256<float> r0 = Vector256.LoadUnsafe(ref pixelsRef, (nuint)imgRowOffset);
                    Vector256<float> r1 = Vector256.LoadUnsafe(ref pixelsRef, (nuint)(imgRowOffset + 8));
                    Vector256<float> r2 = Vector256.LoadUnsafe(ref pixelsRef, (nuint)(imgRowOffset + 16));
                    Vector256<float> r3 = Vector256.LoadUnsafe(ref pixelsRef, (nuint)(imgRowOffset + 24));

                    if (Fma.IsSupported)
                    {
                        acc0 = Fma.MultiplyAdd(c, r0, acc0);
                        acc1 = Fma.MultiplyAdd(c, r1, acc1);
                        acc2 = Fma.MultiplyAdd(c, r2, acc2);
                        acc3 = Fma.MultiplyAdd(c, r3, acc3);
                    }
                    else
                    {
                        acc0 += c * r0;
                        acc1 += c * r1;
                        acc2 += c * r2;
                        acc3 += c * r3;
                    }
                }

                nuint uRowOffset = (nuint)(u * 32);
                acc0.StoreUnsafe(ref uRef, uRowOffset);
                acc1.StoreUnsafe(ref uRef, uRowOffset + 8);
                acc2.StoreUnsafe(ref uRef, uRowOffset + 16);
                acc3.StoreUnsafe(ref uRef, uRowOffset + 24);
            }
        }
        else
        {
            uMatrix.Clear();
            for (int u = 0; u < 8; u++)
            {
                Span<float> uRow = uMatrix.Slice(u * 32, 32);
                for (int y = 0; y < 32; y++)
                {
                    TensorPrimitives.MultiplyAdd(
                        pixels.Slice(y * 32, 32),
                        basis[(u * 32) + y],
                        uRow,
                        uRow);
                }
            }
        }

        // 3. 第二趟横向变换：D[8×8] = U[8×32] * Basis[8×32]^T，使用 TensorPrimitives.Dot (AVX2/AVX-512)
        Span<float> dct64 = stackalloc float[64];
        for (int u = 0; u < 8; u++)
        {
            ReadOnlySpan<float> uRow = uMatrix.Slice(u * 32, 32);
            int dstRow = u * 8;
            for (int v = 0; v < 8; v++)
            {
                dct64[dstRow + v] = TensorPrimitives.Dot(uRow, basis.Slice(v * 32, 32));
            }
        }

        // 4. 跳过 [0,0] 直流分量（消除整体亮度偏移影响），求其余 63 个低频交流系数的精确中位数
        Span<float> sortedAc = stackalloc float[63];
        dct64.Slice(1, 63).CopyTo(sortedAc);
        sortedAc.Sort();
        float median = sortedAc[31];
        // 当画面高度对称导致大量奇次频率系数趋近于 0 时，施加微小噪声门限防止浮点/压缩舍入抖动翻转位
        float threshold = MathF.Abs(median) < 0.25f ? 0.25f : median;

        ulong hash = 0UL;
        for (int i = 1; i < 64; i++)
        {
            if (dct64[i] > threshold)
            {
                hash |= 1UL << i;
            }
        }

        return hash;
    }

    /// <summary>
    /// 计算 64-bit 横向梯度差异哈希（DHash）。输入必须为 9×8（72 字节）单通道灰度像素。
    /// </summary>
    public static ulong ComputeDHash64(ReadOnlySpan<byte> gray9x8)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(gray9x8.Length, 72);

        ulong hash = 0UL;
        if (Vector128.IsHardwareAccelerated)
        {
            ref byte baseRef = ref MemoryMarshal.GetReference(gray9x8);
            for (int y = 0; y < 8; y++)
            {
                nuint rowOffset = (nuint)(y * 9);
                Vector128<byte> left = Vector64.LoadUnsafe(ref baseRef, rowOffset).ToVector128Unsafe();
                Vector128<byte> right = Vector64.LoadUnsafe(ref baseRef, rowOffset + 1).ToVector128Unsafe();
                uint rowMask = Vector128.GreaterThan(left, right).ExtractMostSignificantBits() & 0xFFu;
                hash |= (ulong)rowMask << (y * 8);
            }
        }
        else
        {
            for (int y = 0; y < 8; y++)
            {
                int rowOffset = y * 9;
                int bitBase = y * 8;
                for (int x = 0; x < 8; x++)
                {
                    if (gray9x8[rowOffset + x] > gray9x8[rowOffset + x + 1])
                    {
                        hash |= 1UL << (bitBase + x);
                    }
                }
            }
        }

        return hash;
    }

    /// <summary>
    /// 计算 64-bit 均值感知哈希（AHash）。输入必须为 8×8（64 字节）单通道灰度像素。
    /// </summary>
    public static ulong ComputeAHash64(ReadOnlySpan<byte> gray8x8)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(gray8x8.Length, 64);

        uint sum = 0;
        for (int i = 0; i < 64; i++)
        {
            sum += gray8x8[i];
        }

        byte mean = (byte)(sum >> 6);
        return PackGreaterThanThreshold64(gray8x8, mean);
    }

    /// <summary>
    /// 计算 64-bit 中值感知哈希（MHash）。输入必须为 8×8（64 字节）单通道灰度像素。
    /// </summary>
    public static ulong ComputeMHash64(ReadOnlySpan<byte> gray8x8)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(gray8x8.Length, 64);

        Span<byte> sorted = stackalloc byte[64];
        gray8x8[..64].CopyTo(sorted);
        sorted.Sort();
        byte median = (byte)((sorted[31] + sorted[32]) >> 1);
        return PackGreaterThanThreshold64(gray8x8, median);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PackGreaterThanThreshold64(ReadOnlySpan<byte> gray64, byte threshold)
    {
        if (Vector256.IsHardwareAccelerated)
        {
            ref byte baseRef = ref MemoryMarshal.GetReference(gray64);
            Vector256<byte> thresholdVec = Vector256.Create(threshold);
            uint lo = Vector256.GreaterThan(Vector256.LoadUnsafe(ref baseRef, 0), thresholdVec).ExtractMostSignificantBits();
            uint hi = Vector256.GreaterThan(Vector256.LoadUnsafe(ref baseRef, 32), thresholdVec).ExtractMostSignificantBits();
            return lo | ((ulong)hi << 32);
        }

        ulong hash = 0UL;
        for (int i = 0; i < 64; i++)
        {
            if (gray64[i] > threshold)
            {
                hash |= 1UL << i;
            }
        }

        return hash;
    }

    /// <summary>
    /// 使用硬件加速的 XxHash3 计算文件原始字节流 64-bit 指纹（池化缓冲区零 GC 分配）。
    /// </summary>
    public static ulong ComputeFileXxHash3(string filePath)
    {
        const int BufferSize = 128 * 1024;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            var hasher = new XxHash3();
            using var stream = new FileStream(
                filePath,
                new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.Read,
                    Options = FileOptions.SequentialScan,
                    BufferSize = 4096
                });

            int bytesRead;
            while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                hasher.Append(buffer.AsSpan(0, bytesRead));
            }

            return hasher.GetCurrentHashAsUInt64();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// 使用单条硬件 POPCNT 指令计算两个 64-bit 哈希的汉明距离 [0..64]。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int HammingDistance(ulong hashA, ulong hashB)
        => BitOperations.PopCount(hashA ^ hashB);

    /// <summary>
    /// 将汉明距离换算为相似度百分比 [0..100]。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double DistanceToSimilarityPercent(int hammingDistance)
        => Math.Clamp((64 - hammingDistance) * (100.0 / 64.0), 0.0, 100.0);

    /// <summary>
    /// 将用户设置的相似度阈值百分比换算为允许的最大汉明距离。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ThresholdPercentToMaxDistance(int thresholdPercent)
    {
        int clamped = Math.Clamp(thresholdPercent, 50, 100);
        return (int)Math.Floor(64.0 * (100 - clamped) / 100.0);
    }

    /// <summary>
    /// 使用 Vector256&lt;ulong&gt; (AVX2 VPXOR) + 硬件 POPCNT 批量筛选距离小于等于 maxDistance 的候选索引。
    /// </summary>
    public static void FindMatchesWithinDistance(
        ulong anchorHash,
        ReadOnlySpan<ulong> candidateHashes,
        ReadOnlySpan<byte> assignedFlags,
        int startIndex,
        int maxDistance,
        Span<int> matchedIndicesBuffer,
        out int matchCount)
    {
        matchCount = 0;
        int length = candidateHashes.Length;
        int i = startIndex;

        if (Vector256.IsHardwareAccelerated && length - i >= 4)
        {
            Vector256<ulong> anchorVec = Vector256.Create(anchorHash);
            ref ulong hashesRef = ref MemoryMarshal.GetReference(candidateHashes);
            Span<ulong> xorLane = stackalloc ulong[4];
            ref ulong xorRef = ref MemoryMarshal.GetReference(xorLane);

            for (; i <= length - 4; i += 4)
            {
                // 如果这 4 个候选项均已被分配到前面的组，整块跳过
                if ((assignedFlags[i] & assignedFlags[i + 1] & assignedFlags[i + 2] & assignedFlags[i + 3]) != 0)
                {
                    continue;
                }

                Vector256<ulong> batch = Vector256.LoadUnsafe(ref hashesRef, (nuint)i);
                Vector256<ulong> xored = anchorVec ^ batch;
                xored.StoreUnsafe(ref xorRef);

                for (int lane = 0; lane < 4; lane++)
                {
                    int idx = i + lane;
                    if (assignedFlags[idx] == 0 && BitOperations.PopCount(xorLane[lane]) <= maxDistance)
                    {
                        matchedIndicesBuffer[matchCount++] = idx;
                    }
                }
            }
        }

        for (; i < length; i++)
        {
            if (assignedFlags[i] == 0 && BitOperations.PopCount(anchorHash ^ candidateHashes[i]) <= maxDistance)
            {
                matchedIndicesBuffer[matchCount++] = i;
            }
        }
    }
}
