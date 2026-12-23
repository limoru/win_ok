using System.Runtime.InteropServices;
using System.Text;
using Automation.Core.Frames;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace Automation.Vision.Onnx;

public sealed record OcrRecognitionResult(string Text, double Score);

public sealed class PpOcrRecognizer : IDisposable
{
    private const int TargetHeight = 48;

    /// <summary>
    /// Minimum tensor width. This must stay small: a short crop such as "610" is resized to
    /// 48 px high and roughly 87 px wide, and padding it out to 320 leaves the glyphs in only
    /// 27% of the tensor, which the recognizer then reads as garbage ("610" -&gt; "[ba0").
    /// Measured on a live screenshot: 320 gave score 0.46 and a wrong string, 64 gives
    /// score 1.00 and the exact text — and the same fix repairs shop prices, the credit
    /// counter and the battle hand counter.
    /// </summary>
    private const int MinimumTargetWidth = 64;

    private const int MaximumTargetWidth = 1920;

    private readonly object _gate = new();
    private readonly InferenceSession _session;
    private readonly string _inputName;
    private readonly string[] _characters;
    private volatile bool _batchSupported = OcrRuntimeOptions.BatchingEnabled;

    private PpOcrRecognizer(
        InferenceSession session,
        string inputName,
        string[] characters,
        string modelDirectory)
    {
        _session = session;
        _inputName = inputName;
        _characters = characters;
        ModelDirectory = modelDirectory;
    }

    public string ModelDirectory { get; }

    /// <summary>False once the model has rejected a batched call.</summary>
    public bool BatchSupported => _batchSupported;

    public static bool TryCreateDefault(out PpOcrRecognizer? recognizer, out string status)
    {
        if (!PpOcrModelLocator.TryFind(out var paths, out status))
        {
            recognizer = null;
            return false;
        }

        return TryCreate(paths, out recognizer, out status);
    }

    public static bool TryCreate(
        PpOcrModelPaths paths,
        out PpOcrRecognizer? recognizer,
        out string status)
    {
        try
        {
            var options = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                IntraOpNumThreads = OcrRuntimeOptions.Threads,
                InterOpNumThreads = 1
            };

            var session = new InferenceSession(paths.RecognitionModelPath, options);
            var inputName = session.InputMetadata.Keys.First();
            var dictionary = File.ReadAllLines(paths.CharacterDictionaryPath, Encoding.UTF8);
            var characters = new string[dictionary.Length + 2];
            characters[0] = "blank";
            Array.Copy(dictionary, 0, characters, 1, dictionary.Length);
            characters[^1] = " ";

            recognizer = new PpOcrRecognizer(session, inputName, characters, paths.ModelDirectory);
            status = $"PP-OCRv5 识别模型已加载：{paths.RecognitionModelPath}";
            return true;
        }
        catch (Exception exception)
        {
            recognizer = null;
            status = $"PP-OCRv5 识别模型加载失败：{exception.Message}";
            return false;
        }
    }

    public OcrRecognitionResult Recognize(BgraFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return RecognizeBatch([frame])[0];
    }

    /// <summary>
    /// Recognize several cropped text lines. When the model accepts a batch this is a
    /// single session run instead of one run per line, which removes most of the
    /// per-call overhead in a full-frame OCR (~20 lines).
    /// </summary>
    public IReadOnlyList<OcrRecognitionResult> RecognizeBatch(IReadOnlyList<BgraFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0)
        {
            return [];
        }

        foreach (var frame in frames)
        {
            ArgumentNullException.ThrowIfNull(frame);
            if (frame.Width <= 0 || frame.Height <= 0)
            {
                throw new ArgumentException("The frame is empty.", nameof(frame));
            }
        }

        if (frames.Count == 1 || !_batchSupported)
        {
            return RecognizeIndividually(frames);
        }

        try
        {
            // Batch only lines that share the same padded width. Padding a narrow line
            // out to a wide line's canvas changes its aspect ratio and degrades the
            // CTC decode, so width is used as the bucketing key.
            var results = new OcrRecognitionResult[frames.Count];
            var buckets = new Dictionary<int, List<int>>();
            for (var index = 0; index < frames.Count; index++)
            {
                var key = PaddedWidth(frames[index]);
                if (!buckets.TryGetValue(key, out var bucket))
                {
                    bucket = [];
                    buckets[key] = bucket;
                }

                bucket.Add(index);
            }

            var batchSize = Math.Max(1, OcrRuntimeOptions.BatchSize);
            foreach (var bucket in buckets.Values)
            {
                for (var offset = 0; offset < bucket.Count; offset += batchSize)
                {
                    var count = Math.Min(batchSize, bucket.Count - offset);
                    var chunk = new BgraFrame[count];
                    for (var index = 0; index < count; index++)
                    {
                        chunk[index] = frames[bucket[offset + index]];
                    }

                    var decoded = RunBatch(chunk);
                    for (var index = 0; index < count; index++)
                    {
                        results[bucket[offset + index]] = decoded[index];
                    }
                }
            }

            return results;
        }
        catch (Exception exception) when (exception is not ArgumentException)
        {
            // The recognition model may be exported with a fixed batch dimension.
            // Disable batching for the rest of the session and fall back to per-line.
            _batchSupported = false;
            return RecognizeIndividually(frames);
        }
    }

    private static int NaturalWidth(BgraFrame frame)
    {
        var ratio = frame.Width / (double)frame.Height;
        return Math.Clamp((int)Math.Ceiling(TargetHeight * ratio), 1, MaximumTargetWidth);
    }

    private static int PaddedWidth(BgraFrame frame)
        => Math.Clamp(NaturalWidth(frame), MinimumTargetWidth, MaximumTargetWidth);

    private IReadOnlyList<OcrRecognitionResult> RecognizeIndividually(IReadOnlyList<BgraFrame> frames)
    {
        var results = new List<OcrRecognitionResult>(frames.Count);
        foreach (var frame in frames)
        {
            results.Add(RunSingle(frame));
        }

        return results;
    }

    private OcrRecognitionResult RunSingle(BgraFrame frame)
    {
        var input = CreateBatchTensor([frame], out _);
        lock (_gate)
        {
            using var results = _session.Run(
                new[] { NamedOnnxValue.CreateFromTensor(_inputName, input) });
            return Decode(results[0].AsTensor<float>(), 0);
        }
    }

    private IReadOnlyList<OcrRecognitionResult> RunBatch(IReadOnlyList<BgraFrame> frames)
    {
        var input = CreateBatchTensor(frames, out _);
        lock (_gate)
        {
            using var results = _session.Run(
                new[] { NamedOnnxValue.CreateFromTensor(_inputName, input) });
            var output = results[0].AsTensor<float>();
            var decoded = new List<OcrRecognitionResult>(frames.Count);
            for (var index = 0; index < frames.Count; index++)
            {
                decoded.Add(Decode(output, index));
            }

            return decoded;
        }
    }

    private static DenseTensor<float> CreateBatchTensor(
        IReadOnlyList<BgraFrame> frames,
        out int batchWidth)
    {
        batchWidth = MinimumTargetWidth;
        var natural = new int[frames.Count];
        var padded = new int[frames.Count];
        for (var index = 0; index < frames.Count; index++)
        {
            natural[index] = NaturalWidth(frames[index]);
            padded[index] = Math.Clamp(natural[index], MinimumTargetWidth, MaximumTargetWidth);
            batchWidth = Math.Max(batchWidth, padded[index]);
        }

        var tensor = new DenseTensor<float>(
            new[] { frames.Count, 3, TargetHeight, batchWidth });
        var buffer = tensor.Buffer.Span;
        // Padding is the normalized value of a black pixel, matching the previous
        // single-line behaviour where the right side of the tensor stayed at zero.
        buffer.Fill(-1f);

        for (var index = 0; index < frames.Count; index++)
        {
            var frame = frames[index];
            using var bgra = new Mat(frame.Height, frame.Width, MatType.CV_8UC4);
            Marshal.Copy(frame.Pixels, 0, bgra.Data, frame.Pixels.Length);

            using var bgr = bgra.CvtColor(ColorConversionCodes.BGRA2BGR);
            using var resized = bgr.Resize(
                new Size(natural[index], TargetHeight),
                0,
                0,
                InterpolationFlags.Linear);
            using var continuous = resized.Clone();

            var resizedBytes = new byte[TargetHeight * natural[index] * 3];
            Marshal.Copy(continuous.Data, resizedBytes, 0, resizedBytes.Length);

            for (var y = 0; y < TargetHeight; y++)
            {
                for (var x = 0; x < natural[index]; x++)
                {
                    var sourceIndex = ((y * natural[index]) + x) * 3;
                    for (var channel = 0; channel < 3; channel++)
                    {
                        var targetIndex =
                            (((index * 3) + channel) * TargetHeight + y) * batchWidth + x;
                        buffer[targetIndex] =
                            (resizedBytes[sourceIndex + channel] / 127.5f) - 1.0f;
                    }
                }
            }
        }

        return tensor;
    }

    private OcrRecognitionResult Decode(Tensor<float> output, int batchIndex)
    {
        if (output.Dimensions.Length != 3 || output.Dimensions[0] <= batchIndex)
        {
            throw new InvalidOperationException(
                $"Unexpected OCR output shape: {string.Join("x", output.Dimensions.ToArray())}");
        }

        var timesteps = output.Dimensions[1];
        var classCount = output.Dimensions[2];
        var text = new StringBuilder();
        var confidenceTotal = 0d;
        var confidenceCount = 0;
        var previousIndex = -1;

        for (var timestep = 0; timestep < timesteps; timestep++)
        {
            var bestIndex = 0;
            var bestProbability = float.NegativeInfinity;
            for (var classIndex = 0; classIndex < classCount; classIndex++)
            {
                var value = output[batchIndex, timestep, classIndex];
                if (value > bestProbability)
                {
                    bestProbability = value;
                    bestIndex = classIndex;
                }
            }

            if (bestIndex == previousIndex)
            {
                continue;
            }

            previousIndex = bestIndex;
            if (bestIndex == 0 || bestIndex >= _characters.Length)
            {
                continue;
            }

            var character = _characters[bestIndex];
            if (!string.IsNullOrEmpty(character))
            {
                text.Append(character);
                confidenceTotal += Math.Clamp(bestProbability, 0, 1);
                confidenceCount++;
            }
        }

        return new OcrRecognitionResult(
            text.ToString().Trim(),
            confidenceCount == 0 ? 0 : confidenceTotal / confidenceCount);
    }

    public void Dispose()
    {
        _session.Dispose();
    }
}