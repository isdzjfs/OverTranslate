using System.Buffers;
using System.Reflection;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using RapidOcrNet;
using SkiaSharp;

namespace OverTranslate.Services.Ocr;

/// <summary>
/// Allocation-free replacement for <see cref="TextRecognizer.GetTextLine"/> and
/// <see cref="TextRecognizer.GetTextLines"/> on the ONNX recognition hot path (S2-01).
/// </summary>
/// <remarks>
/// <para>RapidOcrNet 3.0.0's <c>ScoreToTextLine</c> indexes the <c>[1, T, V]</c> output tensor
/// with <c>new int[3]</c> on every <c>(t, c)</c> step (40 B × 18,710 classes × T ≈ 56 MB of Gen0
/// garbage per 600 px line, or 1–3.5 GB per multi-line capture), and <c>SubtractMeanNormalize</c>
/// allocates three <c>new int[4]</c> index arrays per pixel plus a new managed <c>DenseTensor</c>
/// per crop.</para>
///
/// <para>This wrapper binds directly to <see cref="TextRecognizer"/>'s session, input name, and
/// dictionary keys, normalizes crops into pooled <see cref="ArrayPool{T}"/> buffers via
/// precomputed per-channel lookup tables matching <c>OcrUtils.SubtractMeanNormalize</c> to the
/// bit, skips the 1:1 resize when height is already 48, and decodes CTC logits with a
/// zero-dependency <see cref="Vector256{T}"/> AVX argmax loop (with SSE and scalar fallbacks)
/// preserving the library's exact <c>-1000f</c> floor, strict <c>&gt;</c> tie-breaking, blank
/// index 0, duplicate collapse, and exception-to-empty-<see cref="TextLine"/> contract.</para>
/// </remarks>
internal static class OnnxFastRecognizer
{
    internal const int TargetHeight = 48;
    internal const float InitialMaxValue = -1000f;

    private static readonly FieldInfo SessionField =
        typeof(TextRecognizer).GetField("_crnnNet", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static readonly FieldInfo InputNameField =
        typeof(TextRecognizer).GetField("_inputName", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static readonly FieldInfo KeysField =
        typeof(TextRecognizer).GetField("_keys", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static readonly SKSamplingOptions NetworkSampling =
        (SKSamplingOptions)typeof(RapidOcr).Assembly.GetType("RapidOcrNet.OcrUtils")!
            .GetField("NetworkSampling", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

    private static readonly float[] MeanValues =
        (float[])typeof(TextRecognizer).GetField("MeanValues", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

    private static readonly float[] NormValues =
        (float[])typeof(TextRecognizer).GetField("NormValues", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

    private static readonly float[] Lut0 = BuildLut(MeanValues[0], NormValues[0]);
    private static readonly float[] Lut1 = BuildLut(MeanValues[1], NormValues[1]);
    private static readonly float[] Lut2 = BuildLut(MeanValues[2], NormValues[2]);

    internal readonly record struct BoundRecognizer(InferenceSession Session, string InputName, string[] Keys);

    internal static BoundRecognizer Bind(TextRecognizer recognizer) => new(
        (InferenceSession)SessionField.GetValue(recognizer)!,
        (string)InputNameField.GetValue(recognizer)!,
        (string[])KeysField.GetValue(recognizer)!);

    internal static TextLine GetTextLine(TextRecognizer recognizer, SKBitmap src) =>
        GetTextLine(Bind(recognizer), src);

    internal static TextLine[] GetTextLines(TextRecognizer recognizer, SKBitmap[] partImages) =>
        GetTextLines(Bind(recognizer), partImages);

    internal static TextLine[] GetTextLines(in BoundRecognizer bound, SKBitmap[] partImages)
    {
        var results = new TextLine[partImages.Length];
        for (var i = 0; i < partImages.Length; i++)
            results[i] = GetTextLine(bound, partImages[i]);
        return results;
    }

    internal static TextLine GetTextLine(in BoundRecognizer bound, SKBitmap src)
    {
        if (src.Width <= 0 || src.Height <= 0)
            return new TextLine();

        // Matches TextRecognizer.GetTextLine: float scale = 48f / src.Height; int dstW = (int)(src.Width * scale);
        float scale = (float)TargetHeight / src.Height;
        int dstWidth = (int)(src.Width * scale);
        if (dstWidth <= 0)
            return new TextLine();

        SKBitmap? resized = null;
        SKBitmap inputBitmap;
        if (src.Height == TargetHeight && dstWidth == src.Width)
        {
            inputBitmap = src;
        }
        else
        {
            resized = src.Resize(new SKSizeI(dstWidth, TargetHeight), NetworkSampling);
            if (resized is null)
                return new TextLine();
            inputBitmap = resized;
        }

        int requiredFloats;
        try
        {
            requiredFloats = checked(3 * TargetHeight * dstWidth);
        }
        catch (OverflowException)
        {
            resized?.Dispose();
            return new TextLine();
        }

        var inputBuffer = ArrayPool<float>.Shared.Rent(requiredFloats);
        try
        {
            try
            {
                FillNormalizedInput(inputBitmap, inputBuffer.AsSpan(0, requiredFloats));
            }
            finally
            {
                resized?.Dispose();
                resized = null;
            }

            var tensor = new DenseTensor<float>(
                inputBuffer.AsMemory(0, requiredFloats),
                [1, 3, TargetHeight, dstWidth]);
            NamedOnnxValue[] inputs = [NamedOnnxValue.CreateFromTensor(bound.InputName, tensor)];

            try
            {
                using var results = bound.Session.Run(inputs);
                return DecodeCtc(results[0].AsTensor<float>(), bound.Keys);
            }
            catch (Exception)
            {
                return new TextLine();
            }
        }
        finally
        {
            resized?.Dispose();
            ArrayPool<float>.Shared.Return(inputBuffer);
        }
    }

    /// <summary>
    /// Normalizes <paramref name="source"/> into planar <c>[1, 3, H, W]</c> BGR float layout using
    /// RapidOcrNet's exact <c>(byte - mean[c]) * norm[c]</c> formula.
    /// </summary>
    internal static unsafe void FillNormalizedInput(SKBitmap source, Span<float> destination)
    {
        var colorType = source.Info.ColorType;
        if (colorType is not (SKColorType.Gray8 or SKColorType.Bgra8888))
            throw new ArgumentException(
                $"This image needs to be '{SKColorType.Bgra8888}' or '{SKColorType.Gray8}', but got '{colorType}'.");

        int width = source.Width;
        int height = source.Height;
        int plane = width * height;
        if (destination.Length < 3 * plane)
            throw new ArgumentException("Destination buffer is smaller than 3 * width * height.", nameof(destination));

        int rowBytes = source.RowBytes;
        int bytesPerPixel = source.BytesPerPixel;
        bool grey = colorType == SKColorType.Gray8;
        ReadOnlySpan<byte> pixels = source.GetPixelSpan();

        fixed (byte* srcBase = pixels)
        fixed (float* dstBase = destination)
        fixed (float* lut0 = Lut0)
        fixed (float* lut1 = Lut1)
        fixed (float* lut2 = Lut2)
        {
            float* c0 = dstBase;
            float* c1 = dstBase + plane;
            float* c2 = c1 + plane;

            for (int y = 0; y < height; y++)
            {
                byte* row = srcBase + (long)y * rowBytes;
                float* r0 = c0 + y * width;
                float* r1 = c1 + y * width;
                float* r2 = c2 + y * width;

                if (grey)
                {
                    for (int x = 0; x < width; x++)
                    {
                        byte v = row[x];
                        r0[x] = lut0[v];
                        r1[x] = lut1[v];
                        r2[x] = lut2[v];
                    }
                }
                else
                {
                    byte* p = row;
                    for (int x = 0; x < width; x++)
                    {
                        r0[x] = lut0[p[0]];
                        r1[x] = lut1[p[1]];
                        r2[x] = lut2[p[2]];
                        p += bytesPerPixel;
                    }
                }
            }
        }
    }

    internal static TextLine DecodeCtc(Tensor<float> srcData, string[] keys)
    {
        var dims = srcData.Dimensions;
        int steps = dims[1];
        int classes = dims[2];

        if (srcData is DenseTensor<float> dense && !dense.IsReversedStride)
            return DecodeCtcDense(dense.Buffer.Span, steps, classes, keys);

        return DecodeCtcGeneric(srcData, steps, classes, keys);
    }

    internal static TextLine DecodeCtcDense(
        ReadOnlySpan<float> data, int steps, int classes, string[] keys)
    {
        var scores = new List<float>();
        var chars = new List<string>();
        var cols = new List<int>();
        var lastIndex = 0;

        for (var t = 0; t < steps; t++)
        {
            var row = data.Slice(t * classes, classes);
            var (maxIndex, maxValue) = ArgMax(row);

            if (maxIndex > 0 && maxIndex < keys.Length && (t <= 0 || maxIndex != lastIndex))
            {
                scores.Add(maxValue);
                chars.Add(keys[maxIndex]);
                cols.Add(t);
            }

            lastIndex = maxIndex;
        }

        return new TextLine
        {
            Chars = chars.ToArray(),
            CharScores = scores.ToArray(),
            CharCols = cols.ToArray(),
            ColCount = steps,
        };
    }

    private static TextLine DecodeCtcGeneric(Tensor<float> srcData, int steps, int classes, string[] keys)
    {
        var scores = new List<float>();
        var chars = new List<string>();
        var cols = new List<int>();
        var lastIndex = 0;
        Span<int> indices = stackalloc int[3];
        indices[0] = 0;

        for (var t = 0; t < steps; t++)
        {
            indices[1] = t;
            var maxIndex = 0;
            var maxValue = InitialMaxValue;
            for (var c = 0; c < classes; c++)
            {
                indices[2] = c;
                var v = srcData[indices];
                if (v > maxValue)
                {
                    maxIndex = c;
                    maxValue = v;
                }
            }

            if (maxIndex > 0 && maxIndex < keys.Length && (t <= 0 || maxIndex != lastIndex))
            {
                scores.Add(maxValue);
                chars.Add(keys[maxIndex]);
                cols.Add(t);
            }

            lastIndex = maxIndex;
        }

        return new TextLine
        {
            Chars = chars.ToArray(),
            CharScores = scores.ToArray(),
            CharCols = cols.ToArray(),
            ColCount = steps,
        };
    }

    internal static (int Index, float Value) ArgMax(ReadOnlySpan<float> row)
    {
        if (Avx.IsSupported && row.Length >= Vector256<float>.Count)
            return ArgMaxAvx(row);
        if (Sse.IsSupported && row.Length >= Vector128<float>.Count)
            return ArgMaxSse(row);
        return ArgMaxScalar(row);
    }

    internal static unsafe (int Index, float Value) ArgMaxAvx(ReadOnlySpan<float> row)
    {
        int length = row.Length;
        int maxIndex = 0;
        float maxValue = InitialMaxValue;

        fixed (float* ptr = row)
        {
            int i = 0;
            var curMax = Vector256.Create(maxValue);

            int unrolledLimit = length - 32;
            for (; i <= unrolledLimit; i += 32)
            {
                var v0 = Vector256.Load(ptr + i);
                var v1 = Vector256.Load(ptr + i + 8);
                var v2 = Vector256.Load(ptr + i + 16);
                var v3 = Vector256.Load(ptr + i + 24);

                var c0 = Avx.Compare(v0, curMax, FloatComparisonMode.OrderedGreaterThanNonSignaling);
                var c1 = Avx.Compare(v1, curMax, FloatComparisonMode.OrderedGreaterThanNonSignaling);
                var c2 = Avx.Compare(v2, curMax, FloatComparisonMode.OrderedGreaterThanNonSignaling);
                var c3 = Avx.Compare(v3, curMax, FloatComparisonMode.OrderedGreaterThanNonSignaling);

                var any = Avx.Or(Avx.Or(c0, c1), Avx.Or(c2, c3));
                if (Avx.MoveMask(any) != 0)
                {
                    for (int k = i; k < i + 32; k++)
                    {
                        float v = ptr[k];
                        if (v > maxValue)
                        {
                            maxValue = v;
                            maxIndex = k;
                        }
                    }
                    curMax = Vector256.Create(maxValue);
                }
            }

            int vecLimit = length - 8;
            for (; i <= vecLimit; i += 8)
            {
                var v0 = Vector256.Load(ptr + i);
                var c0 = Avx.Compare(v0, curMax, FloatComparisonMode.OrderedGreaterThanNonSignaling);
                if (Avx.MoveMask(c0) != 0)
                {
                    for (int k = i; k < i + 8; k++)
                    {
                        float v = ptr[k];
                        if (v > maxValue)
                        {
                            maxValue = v;
                            maxIndex = k;
                        }
                    }
                    curMax = Vector256.Create(maxValue);
                }
            }

            for (; i < length; i++)
            {
                float v = ptr[i];
                if (v > maxValue)
                {
                    maxValue = v;
                    maxIndex = i;
                }
            }
        }

        return (maxIndex, maxValue);
    }

    internal static unsafe (int Index, float Value) ArgMaxSse(ReadOnlySpan<float> row)
    {
        int length = row.Length;
        int maxIndex = 0;
        float maxValue = InitialMaxValue;

        fixed (float* ptr = row)
        {
            int i = 0;
            var curMax = Vector128.Create(maxValue);

            int unrolledLimit = length - 16;
            for (; i <= unrolledLimit; i += 16)
            {
                var v0 = Vector128.Load(ptr + i);
                var v1 = Vector128.Load(ptr + i + 4);
                var v2 = Vector128.Load(ptr + i + 8);
                var v3 = Vector128.Load(ptr + i + 12);

                var c0 = Sse.CompareGreaterThan(v0, curMax);
                var c1 = Sse.CompareGreaterThan(v1, curMax);
                var c2 = Sse.CompareGreaterThan(v2, curMax);
                var c3 = Sse.CompareGreaterThan(v3, curMax);

                var any = Sse.Or(Sse.Or(c0, c1), Sse.Or(c2, c3));
                if (Sse.MoveMask(any) != 0)
                {
                    for (int k = i; k < i + 16; k++)
                    {
                        float v = ptr[k];
                        if (v > maxValue)
                        {
                            maxValue = v;
                            maxIndex = k;
                        }
                    }
                    curMax = Vector128.Create(maxValue);
                }
            }

            int vecLimit = length - 4;
            for (; i <= vecLimit; i += 4)
            {
                var v0 = Vector128.Load(ptr + i);
                var c0 = Sse.CompareGreaterThan(v0, curMax);
                if (Sse.MoveMask(c0) != 0)
                {
                    for (int k = i; k < i + 4; k++)
                    {
                        float v = ptr[k];
                        if (v > maxValue)
                        {
                            maxValue = v;
                            maxIndex = k;
                        }
                    }
                    curMax = Vector128.Create(maxValue);
                }
            }

            for (; i < length; i++)
            {
                float v = ptr[i];
                if (v > maxValue)
                {
                    maxValue = v;
                    maxIndex = i;
                }
            }
        }

        return (maxIndex, maxValue);
    }

    internal static (int Index, float Value) ArgMaxScalar(ReadOnlySpan<float> row)
    {
        int maxIndex = 0;
        float maxValue = InitialMaxValue;

        for (int i = 0; i < row.Length; i++)
        {
            float v = row[i];
            if (v > maxValue)
            {
                maxValue = v;
                maxIndex = i;
            }
        }

        return (maxIndex, maxValue);
    }

    private static float[] BuildLut(float mean, float norm)
    {
        var lut = new float[256];
        for (int i = 0; i < 256; i++)
            lut[i] = (i - mean) * norm;
        return lut;
    }
}
