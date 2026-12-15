using System.IO;
using System.Reflection;
using System.Runtime.Intrinsics.X86;
using Microsoft.ML.OnnxRuntime.Tensors;
using OverTranslate.Services.Ocr;
using RapidOcrNet;
using SkiaSharp;
using Xunit;

namespace OverTranslate.Tests;

public class OnnxFastRecognizerTests
{
    private static readonly MethodInfo LibraryNormalize =
        typeof(RapidOcr).Assembly.GetType("RapidOcrNet.OcrUtils")!
            .GetMethod("SubtractMeanNormalize", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly SKSamplingOptions LibraryNetworkSampling =
        (SKSamplingOptions)typeof(RapidOcr).Assembly.GetType("RapidOcrNet.OcrUtils")!
            .GetField("NetworkSampling", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

    private static readonly float[] RecognizerMean =
        (float[])typeof(TextRecognizer).GetField("MeanValues", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

    private static readonly float[] RecognizerNorm =
        (float[])typeof(TextRecognizer).GetField("NormValues", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

    private static readonly FieldInfo KeysField =
        typeof(TextRecognizer).GetField("_keys", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static readonly MethodInfo LibraryScoreToTextLine =
        typeof(TextRecognizer).GetMethod("ScoreToTextLine", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static SKBitmap NoiseBitmap(int width, int height, SKColorType colorType, int seed, int rowPadding = 0)
    {
        var info = new SKImageInfo(width, height, colorType, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info, info.RowBytes + rowPadding);
        new Random(seed).NextBytes(bitmap.GetPixelSpan());
        return bitmap;
    }

    private static TextLine InvokeLibraryDecode(DenseTensor<float> tensor, string[] keys)
    {
        var recognizer = new TextRecognizer();
        KeysField.SetValue(recognizer, keys);
        return (TextLine)LibraryScoreToTextLine.Invoke(recognizer, [tensor])!;
    }

    private static void AssertLinesBitIdentical(TextLine expected, TextLine actual)
    {
        Assert.Equal(expected.Chars, actual.Chars);
        Assert.Equal(expected.CharCols, actual.CharCols);
        Assert.Equal(expected.ColCount, actual.ColCount);

        if (expected.CharScores is null)
        {
            Assert.Null(actual.CharScores);
            return;
        }

        Assert.NotNull(actual.CharScores);
        Assert.Equal(expected.CharScores.Length, actual.CharScores!.Length);
        for (int i = 0; i < expected.CharScores.Length; i++)
        {
            Assert.Equal(
                BitConverter.SingleToInt32Bits(expected.CharScores[i]),
                BitConverter.SingleToInt32Bits(actual.CharScores[i]));
        }

        if (expected.CharScores.Length > 0)
            Assert.Equal(expected.CharScores.Average(), actual.CharScores.Average());
    }

    private static void AssertAllArgMaxImplementationsAgree(ReadOnlySpan<float> row, int expectedIdx, float expectedVal)
    {
        var scalar = OnnxFastRecognizer.ArgMaxScalar(row);
        Assert.Equal(expectedIdx, scalar.Index);
        Assert.Equal(BitConverter.SingleToInt32Bits(expectedVal), BitConverter.SingleToInt32Bits(scalar.Value));

        var dispatch = OnnxFastRecognizer.ArgMax(row);
        Assert.Equal(expectedIdx, dispatch.Index);
        Assert.Equal(BitConverter.SingleToInt32Bits(expectedVal), BitConverter.SingleToInt32Bits(dispatch.Value));

        if (Sse.IsSupported)
        {
            var sse = OnnxFastRecognizer.ArgMaxSse(row);
            Assert.Equal(expectedIdx, sse.Index);
            Assert.Equal(BitConverter.SingleToInt32Bits(expectedVal), BitConverter.SingleToInt32Bits(sse.Value));
        }

        if (Avx.IsSupported)
        {
            var avx = OnnxFastRecognizer.ArgMaxAvx(row);
            Assert.Equal(expectedIdx, avx.Index);
            Assert.Equal(BitConverter.SingleToInt32Bits(expectedVal), BitConverter.SingleToInt32Bits(avx.Value));
        }
    }

    [Theory]
    [InlineData(SKColorType.Bgra8888, 1, 48, 0)]
    [InlineData(SKColorType.Bgra8888, 37, 48, 0)]
    [InlineData(SKColorType.Bgra8888, 128, 48, 16)]
    [InlineData(SKColorType.Bgra8888, 63, 24, 8)]
    [InlineData(SKColorType.Gray8, 37, 48, 0)]
    [InlineData(SKColorType.Gray8, 95, 48, 5)]
    public void FillNormalizedInput_MatchesLibrarySubtractMeanNormalize_BitForBit(
        SKColorType colorType, int width, int height, int rowPadding)
    {
        using var bitmap = NoiseBitmap(width, height, colorType, seed: width * 31 + height, rowPadding);
        var expected = ((DenseTensor<float>)LibraryNormalize.Invoke(null, [bitmap, RecognizerMean, RecognizerNorm])!)
            .Buffer.ToArray();

        var actual = new float[3 * width * height];
        OnnxFastRecognizer.FillNormalizedInput(bitmap, actual);

        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            if (BitConverter.SingleToInt32Bits(expected[i]) != BitConverter.SingleToInt32Bits(actual[i]))
                Assert.Fail($"Mismatch at index {i}: expected={expected[i]}, actual={actual[i]}");
        }
    }

    [Fact]
    public void FillNormalizedInput_RefusesUnsupportedColorType()
    {
        using var bitmap = NoiseBitmap(16, 48, SKColorType.Rgba8888, seed: 42);
        var destination = new float[3 * 16 * 48];
        Assert.Throws<ArgumentException>(() => OnnxFastRecognizer.FillNormalizedInput(bitmap, destination));
    }

    [Theory]
    [InlineData(SKColorType.Bgra8888, 64, 48)]
    [InlineData(SKColorType.Bgra8888, 320, 160)]
    [InlineData(SKColorType.Gray8, 64, 48)]
    public void IdentityMitchellResize_ProducesBitIdenticalPixels(SKColorType colorType, int width, int height)
    {
        using var bitmap = NoiseBitmap(width, height, colorType, seed: width * 17 + height);
        using var resized = bitmap.Resize(new SKSizeI(width, height), LibraryNetworkSampling);

        Assert.NotNull(resized);
        Assert.True(bitmap.GetPixelSpan().SequenceEqual(resized.GetPixelSpan()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(39)]
    [InlineData(40)]
    [InlineData(41)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(129)]
    [InlineData(18710)]
    public void ArgMax_AllBelowOrEqualNegative1000_ReturnsBlankAndFloor(int length)
    {
        var allBelow = new float[length];
        Array.Fill(allBelow, -1500f);
        AssertAllArgMaxImplementationsAgree(allBelow, 0, -1000f);

        var allExactFloor = new float[length];
        Array.Fill(allExactFloor, -1000f);
        AssertAllArgMaxImplementationsAgree(allExactFloor, 0, -1000f);

        var allNegInf = new float[length];
        Array.Fill(allNegInf, float.NegativeInfinity);
        AssertAllArgMaxImplementationsAgree(allNegInf, 0, -1000f);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(8, 7)]
    [InlineData(32, 0)]
    [InlineData(32, 15)]
    [InlineData(32, 31)]
    [InlineData(41, 40)]
    [InlineData(100, 64)]
    [InlineData(100, 99)]
    public void ArgMax_OneUlpAboveNegative1000_WinsOverFloor(int length, int peakIndex)
    {
        var row = new float[length];
        Array.Fill(row, -1000f);
        var justAbove = MathF.BitIncrement(-1000f);
        row[peakIndex] = justAbove;

        AssertAllArgMaxImplementationsAgree(row, peakIndex, justAbove);
    }

    [Fact]
    public void ArgMax_StrictGreaterThanTieBreaking_PicksSmallestIndex()
    {
        // Ties within a single 8-float vector, across 8-float vectors, and across 32-float blocks.
        var row = new float[105];
        Array.Fill(row, -500f);
        row[5] = 0.875f;
        row[6] = 0.875f;
        row[13] = 0.875f;
        row[37] = 0.875f;
        row[104] = 0.875f;
        AssertAllArgMaxImplementationsAgree(row, 5, 0.875f);

        // Tie at index 0 must stay index 0.
        var tieAtZero = new float[70];
        Array.Fill(tieAtZero, 0.25f);
        tieAtZero[0] = 0.9f;
        tieAtZero[35] = 0.9f;
        AssertAllArgMaxImplementationsAgree(tieAtZero, 0, 0.9f);

        // Signed zero tie: -0.0f before +0.0f keeps -0.0f and smaller index because +0.0f > -0.0f is false.
        var signedZero = new float[70];
        Array.Fill(signedZero, -2000f);
        signedZero[11] = -0.0f;
        signedZero[43] = +0.0f;
        AssertAllArgMaxImplementationsAgree(signedZero, 11, -0.0f);

        // Positive infinity tie picks smallest index.
        var infTie = new float[70];
        Array.Fill(infTie, 1f);
        infTie[29] = float.PositiveInfinity;
        infTie[67] = float.PositiveInfinity;
        AssertAllArgMaxImplementationsAgree(infTie, 29, float.PositiveInfinity);
    }

    [Fact]
    public void ArgMax_NaNValues_NeverWinOrCorruptMax()
    {
        var allNaN = new float[73];
        Array.Fill(allNaN, float.NaN);
        AssertAllArgMaxImplementationsAgree(allNaN, 0, -1000f);

        var mixed = new float[73];
        Array.Fill(mixed, float.NaN);
        mixed[2] = -50f;
        mixed[3] = float.NaN;
        mixed[33] = 0.5f;
        mixed[34] = float.NaN;
        mixed[72] = float.NaN;
        AssertAllArgMaxImplementationsAgree(mixed, 33, 0.5f);
    }

    [Fact]
    public void ArgMax_StrictlyIncreasingAndRandomizedRows_MatchScalarExactly()
    {
        var increasing = Enumerable.Range(0, 100).Select(i => -1000f + i * 0.5f).ToArray();
        AssertAllArgMaxImplementationsAgree(increasing, 99, -1000f + 99 * 0.5f);

        var rng = new Random(123456);
        foreach (var length in new[] { 1, 7, 8, 15, 16, 31, 32, 33, 40, 64, 137, 1024, 18710 })
        {
            var row = new float[length];
            for (int i = 0; i < length; i++)
            {
                int kind = rng.Next(20);
                row[i] = kind switch
                {
                    0 => float.NaN,
                    1 => -1000f,
                    2 => -2000f,
                    _ => (float)(rng.NextDouble() * 2.0 - 1.0),
                };
            }

            // Force an exact tie somewhere later in the row.
            if (length > 10)
            {
                int a = rng.Next(length / 2);
                int b = rng.Next(length / 2, length);
                row[a] = 0.999f;
                row[b] = 0.999f;
            }

            var expected = OnnxFastRecognizer.ArgMaxScalar(row);
            AssertAllArgMaxImplementationsAgree(row, expected.Index, expected.Value);
        }
    }

    [Fact]
    public void DecodeCtc_EdgeCases_MatchLibraryScoreToTextLineBitForBit()
    {
        // keys[0] = "#" (blank), keys[1..4] = A, B, C, D
        string[] keys = ["#", "A", "B", "C", "D"];
        const int classes = 40; // deliberately larger than keys.Length to test out-of-range class indices

        // Construct 12 timesteps exercising every CTC rule:
        // t=0: A (index 1) -> emit A
        // t=1: A (index 1, duplicate) -> collapse
        // t=2: blank (index 0) -> reset lastIndex=0
        // t=3: A (index 1, after blank) -> emit A
        // t=4: exact -1000f everywhere -> maxIndex=0 (blank), reset lastIndex=0
        // t=5: A (index 1, after -1000f floor) -> emit A
        // t=6: out-of-range class (index 37 >= keys.Length) -> skipped, sets lastIndex=37
        // t=7: A (index 1, after out-of-range) -> emit A
        // t=8: tie between B (2) and C (3) -> strict '>' picks B
        // t=9: tie between blank (0) and D (4) -> strict '>' picks blank (0)
        // t=10: all below -1000f with NaN -> blank (0)
        // t=11: D (index 4) with negative score -12.5f (> -1000f) -> emit D
        const int steps = 12;
        var tensor = new DenseTensor<float>([1, steps, classes]);
        tensor.Buffer.Span.Fill(-2000f);

        tensor[0, 0, 1] = 0.95f;
        tensor[0, 1, 1] = 0.99f;
        tensor[0, 2, 0] = 0.90f;
        tensor[0, 3, 1] = 0.88f;
        for (int c = 0; c < classes; c++) tensor[0, 4, c] = -1000f;
        tensor[0, 5, 1] = 0.77f;
        tensor[0, 6, 37] = 0.92f;
        tensor[0, 7, 1] = 0.66f;
        tensor[0, 8, 2] = 0.80f;
        tensor[0, 8, 3] = 0.80f;
        tensor[0, 9, 0] = 0.75f;
        tensor[0, 9, 4] = 0.75f;
        tensor[0, 10, 2] = float.NaN;
        tensor[0, 11, 4] = -12.5f;

        var expected = InvokeLibraryDecode(tensor, keys);
        var actual = OnnxFastRecognizer.DecodeCtc(tensor, keys);

        AssertLinesBitIdentical(expected, actual);
        Assert.Equal(new[] { "A", "A", "A", "A", "B", "D" }, actual.Chars);
        Assert.Equal(new[] { 0, 3, 5, 7, 8, 11 }, actual.CharCols);
    }

    [Fact]
    public void DecodeCtc_EmptyAndAllBlankSequences_MatchLibrary()
    {
        string[] keys = ["#", "A", "B"];

        var empty = new DenseTensor<float>([1, 0, 10]);
        AssertLinesBitIdentical(InvokeLibraryDecode(empty, keys), OnnxFastRecognizer.DecodeCtc(empty, keys));

        var allBlank = new DenseTensor<float>([1, 5, 35]);
        allBlank.Buffer.Span.Fill(-1500f);
        AssertLinesBitIdentical(InvokeLibraryDecode(allBlank, keys), OnnxFastRecognizer.DecodeCtc(allBlank, keys));
    }

    [Fact]
    public void DecodeCtc_LargeVocabulary_MatchesLibraryAndAllocatesNearZero()
    {
        const int steps = 64;
        const int classes = 18710;
        var keys = new string[classes];
        keys[0] = "#";
        for (int i = 1; i < classes; i++)
            keys[i] = $"k{i}";

        var tensor = new DenseTensor<float>([1, steps, classes]);
        var span = tensor.Buffer.Span;
        span.Fill(0.0001f);
        var rng = new Random(99);
        for (int t = 0; t < steps; t++)
        {
            int chosen = t % 3 == 0 ? 0 : rng.Next(1, classes);
            span[t * classes + chosen] = 0.92f + (t % 5) * 0.01f;
        }

        var expected = InvokeLibraryDecode(tensor, keys);

        // Warm JIT
        var warm = OnnxFastRecognizer.DecodeCtc(tensor, keys);
        AssertLinesBitIdentical(expected, warm);

        long before = GC.GetAllocatedBytesForCurrentThread();
        var actual = OnnxFastRecognizer.DecodeCtc(tensor, keys);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        AssertLinesBitIdentical(expected, actual);
        // RapidOcrNet allocates ~48 MB (64 * 18710 * 40 B) for this single call; we should stay under 32 KB.
        Assert.True(allocated < 32 * 1024, $"Expected < 32 KB allocation, observed {allocated} bytes");
    }

    [Fact]
    public void RealCjkModel_FastRecognizerMatchesRapidOcrNetBitForBit()
    {
        var modelDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ocrmodels", "onnx", "cjk");
        var recPath = Path.Combine(modelDir, "rec.onnx");
        var dictPath = Path.Combine(modelDir, "dict.txt");
        Assert.True(File.Exists(recPath), $"Expected model at {recPath}");
        Assert.True(File.Exists(dictPath), $"Expected dictionary at {dictPath}");

        using var recognizer = new TextRecognizer();
        recognizer.InitModel(recPath, dictPath, numThread: 2);

        // Render synthetic crops at height != 48 (triggers Mitchell resize), height == 48 (skips resize),
        // narrow width, wide width, and blank crop.
        var crops = new[]
        {
            RenderTextCrop("Hello World 12345", width: 280, height: 36, fontSize: 24),
            RenderTextCrop("Exact Height 48 Test", width: 320, height: 48, fontSize: 30),
            RenderTextCrop("日本語テスト", width: 220, height: 48, fontSize: 28),
            RenderTextCrop("AB", width: 48, height: 32, fontSize: 20),
            RenderBlankCrop(160, 48),
        };

        try
        {
            var bound = OnnxFastRecognizer.Bind(recognizer);
            foreach (var crop in crops)
            {
                var expected = recognizer.GetTextLine(crop);
                var actual = OnnxFastRecognizer.GetTextLine(bound, crop);
                AssertLinesBitIdentical(expected, actual);
            }

            // Batch call parity
            var expectedBatch = recognizer.GetTextLines(crops);
            var actualBatch = OnnxFastRecognizer.GetTextLines(recognizer, crops);
            Assert.Equal(expectedBatch.Length, actualBatch.Length);
            for (int i = 0; i < expectedBatch.Length; i++)
                AssertLinesBitIdentical(expectedBatch[i], actualBatch[i]);

            // Verify steady-state allocation on a 320x48 crop is orders of magnitude lower than RapidOcrNet.
            var sample = crops[1];
            _ = OnnxFastRecognizer.GetTextLine(bound, sample);
            long beforeFast = GC.GetAllocatedBytesForCurrentThread();
            _ = OnnxFastRecognizer.GetTextLine(bound, sample);
            long fastBytes = GC.GetAllocatedBytesForCurrentThread() - beforeFast;

            long beforeLib = GC.GetAllocatedBytesForCurrentThread();
            _ = recognizer.GetTextLine(sample);
            long libBytes = GC.GetAllocatedBytesForCurrentThread() - beforeLib;

            Assert.True(fastBytes < 64 * 1024, $"Expected < 64 KB fast-path allocation, got {fastBytes} bytes");
            Assert.True(libBytes > 10 * 1024 * 1024, $"Expected > 10 MB library allocation, got {libBytes} bytes");
        }
        finally
        {
            foreach (var crop in crops) crop.Dispose();
        }
    }

    [Fact]
    public void DecodeCtc_ReversedStrideTensorFallback_MatchesLibrary()
    {
        string[] keys = ["#", "X", "Y"];
        var reversed = new DenseTensor<float>([1, 4, 5], reverseStride: true);
        reversed.Buffer.Span.Fill(-1500f);
        reversed[0, 0, 1] = 0.9f;
        reversed[0, 1, 1] = 0.8f;
        reversed[0, 2, 0] = 0.95f;
        reversed[0, 3, 2] = 0.85f;

        var expected = InvokeLibraryDecode(reversed, keys);
        var actual = OnnxFastRecognizer.DecodeCtc(reversed, keys);
        AssertLinesBitIdentical(expected, actual);
        Assert.Equal(new[] { "X", "Y" }, actual.Chars);
    }

    [Fact]
    public void GetTextLine_OnSessionError_ReturnsEmptyTextLineMatchingLibrary()
    {
        var modelDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ocrmodels", "onnx", "cjk");
        var recognizer = new TextRecognizer();
        recognizer.InitModel(Path.Combine(modelDir, "rec.onnx"), Path.Combine(modelDir, "dict.txt"), numThread: 1);
        var bound = OnnxFastRecognizer.Bind(recognizer);
        recognizer.Dispose();

        using var crop = RenderBlankCrop(80, 48);
        var line = OnnxFastRecognizer.GetTextLine(bound, crop);

        Assert.NotNull(line);
        Assert.Null(line.Chars);
        Assert.Null(line.CharScores);
    }

    private static SKBitmap RenderTextCrop(string text, int width, int height, float fontSize)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        using var typeface = SKTypeface.FromFamilyName("Yu Gothic UI") ?? SKTypeface.Default;
        using var font = new SKFont(typeface, fontSize);
        using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        canvas.DrawText(text, 8, height * 0.75f, SKTextAlign.Left, font, paint);
        return bitmap;
    }

    private static SKBitmap RenderBlankCrop(int width, int height)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        bitmap.Erase(SKColors.White);
        return bitmap;
    }
}
