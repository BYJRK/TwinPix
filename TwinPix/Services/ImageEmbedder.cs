using System;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace TwinPix.Services;

/// <summary>
/// 使用本地 DINOv2 模型提取图片内容特征。实例可由多线程并发调用，模型内存随实例释放。
/// </summary>
public sealed class ImageEmbedder : IDisposable
{
    public const int InputSize = 224;
    public const int InputLength = 3 * InputSize * InputSize;
    public const int Dimensions = 384;

    private static readonly long[] InputShape = [1, 3, InputSize, InputSize];
    private static readonly string[] InputNames = ["pixel_values"];
    private static readonly string[] OutputNames = ["last_hidden_state"];

    private readonly InferenceSession _session;
    private readonly RunOptions _runOptions = new();

    public ImageEmbedder()
    {
        try
        {
            OrtEnv.Instance().DisableTelemetryEvents();

            // 多核吞吐由外层并行调度，单张图片内部不再拆分线程
            using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
            _session = new InferenceSession(SimilarityModelService.ModelPath, options);
        }
        catch (OnnxRuntimeException ex)
        {
            SimilarityModelService.Remove();
            throw new InvalidOperationException("识别模型已损坏，请重新下载", ex);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("无法加载相似照片模型，请重新安装 TwinPix 后再试", ex);
        }
    }

    /// <summary>
    /// 计算特征向量，输入为按通道排列并完成标准化的 224×224 RGB 像素。
    /// </summary>
    public float[] Compute(Memory<float> input)
    {
        using OrtValue tensor = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, input, InputShape);
        using IDisposableReadOnlyCollection<OrtValue> outputs = _session.Run(_runOptions, InputNames, [tensor], OutputNames);

        // 第一个 token 汇总了整张图片的内容
        ReadOnlySpan<float> features = outputs[0].GetTensorDataAsSpan<float>()[..Dimensions];

        // 与缓存读取的结果保持逐位一致，避免首次扫描与再次扫描的分组不同
        return Unpack(Pack(features));
    }

    /// <summary>
    /// 将特征向量压缩为每维 1 字节用于缓存。
    /// </summary>
    public static byte[] Pack(ReadOnlySpan<float> embedding)
    {
        float max = MathF.Abs(TensorPrimitives.MaxMagnitude(embedding));
        float scale = max > 0 ? sbyte.MaxValue / max : 0;
        byte[] packed = new byte[Dimensions];
        Span<sbyte> values = MemoryMarshal.Cast<byte, sbyte>(packed.AsSpan());
        for (int i = 0; i < Dimensions; i++)
        {
            values[i] = (sbyte)MathF.Round(embedding[i] * scale);
        }

        return packed;
    }

    /// <summary>
    /// 还原为单位长度的特征向量，两个向量的点积即为余弦相似度。
    /// </summary>
    public static float[] Unpack(ReadOnlySpan<byte> packed)
    {
        ReadOnlySpan<sbyte> values = MemoryMarshal.Cast<byte, sbyte>(packed);
        float[] embedding = new float[Dimensions];
        for (int i = 0; i < Dimensions; i++)
        {
            embedding[i] = values[i];
        }

        float norm = TensorPrimitives.Norm(embedding);
        if (norm > 0)
        {
            TensorPrimitives.Divide(embedding, norm, embedding);
        }

        return embedding;
    }

    public void Dispose()
    {
        _runOptions.Dispose();
        _session.Dispose();
    }
}
