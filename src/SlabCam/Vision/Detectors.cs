using System.Numerics;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SlabCam.Models;

namespace SlabCam.Vision;

internal static class OnnxModels
{
    public static InferenceSession Load(string fileName)
    {
        using Stream stream = typeof(OnnxModels).Assembly.GetManifestResourceStream(
            $"SlabCam.Vision.{fileName}"
        ) ?? throw new FileNotFoundException($"Embedded model {fileName} is missing.");
        byte[] model = new byte[stream.Length];
        stream.ReadExactly(model);

        // One thread: tracking runs next to decoding and must never compete with it for cores.
        using var options = new SessionOptions
        {
            IntraOpNumThreads = 1,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
        };
        return new InferenceSession(model, options);
    }

    public static ReadOnlySpan<float> Output(
        IReadOnlyCollection<DisposableNamedOnnxValue> results,
        string name
    )
    {
        foreach (DisposableNamedOnnxValue result in results)
        {
            if (result.Name == name)
                return ((DenseTensor<float>)result.AsTensor<float>()).Buffer.Span;
        }
        throw new KeyNotFoundException($"Missing ONNX output tensor '{name}'.");
    }

    /// <summary>Keeps the highest-scoring boxes, dropping any that overlap a kept one too much.</summary>
    public static List<T> SuppressOverlaps<T>(
        List<T> candidates,
        Func<T, NormRect> box,
        Func<T, float> score,
        float maxOverlap
    )
    {
        candidates.Sort((a, b) => score(b).CompareTo(score(a)));
        var kept = new List<T>();
        foreach (T candidate in candidates)
        {
            if (kept.TrueForAll(k => box(k).IntersectionOverUnion(box(candidate)) <= maxOverlap))
                kept.Add(candidate);
        }
        return kept;
    }
}

/// <summary>YuNet face detector: a box and five landmarks per face, about 2 ms at 320x320.</summary>
internal sealed class FaceDetector : IDisposable
{
    public const int MinInputSize = 64;
    public const int MaxInputSize = 640;
    private readonly InferenceSession _session = OnnxModels.Load("face_yunet.onnx");
    private float[] _input = [];

    /// <summary>
    /// Finds faces in the frame, or only in <paramref name="region"/>, sampled at
    /// <paramref name="inputSize"/> pixels square: smaller is faster but misses small faces.
    /// </summary>
    public List<Face> Detect(
        ReadOnlySpan<byte> i420,
        FrameDimensions dims,
        float minScore = 0.6f,
        int inputSize = 320,
        NormRect? region = null
    )
    {
        // The model's coarsest stride is 32, so its input must be a multiple of that.
        int size = Math.Clamp(inputSize / 32 * 32, MinInputSize, MaxInputSize);
        int length = 3 * size * size;
        if (_input.Length < length)
            _input = new float[length];
        Letterbox box = FrameSampler.Fill(
            i420,
            dims,
            _input,
            size,
            channelsLast: false,
            bgr: true,
            range: 255,
            region
        );
        var tensor = new DenseTensor<float>(_input.AsMemory(0, length), [1, 3, size, size]);
        using var results = _session.Run([NamedOnnxValue.CreateFromTensor("input", tensor)]);

        var faces = new List<Face>();
        foreach (int stride in (ReadOnlySpan<int>)[8, 16, 32])
        {
            ReadOnlySpan<float> cls = OnnxModels.Output(results, $"cls_{stride}");
            ReadOnlySpan<float> obj = OnnxModels.Output(results, $"obj_{stride}");
            ReadOnlySpan<float> bbox = OnnxModels.Output(results, $"bbox_{stride}");
            ReadOnlySpan<float> kps = OnnxModels.Output(results, $"kps_{stride}");
            int cols = size / stride;
            for (int i = 0; i < cls.Length; i++)
            {
                float score = MathF.Sqrt(Math.Clamp(cls[i], 0, 1) * Math.Clamp(obj[i], 0, 1));
                if (score < minScore)
                    continue;

                float col = i % cols;
                float row = i / cols;
                float cx = (col + bbox[i * 4]) * stride;
                float cy = (row + bbox[i * 4 + 1]) * stride;
                float w = MathF.Exp(bbox[i * 4 + 2]) * stride;
                float h = MathF.Exp(bbox[i * 4 + 3]) * stride;
                ReadOnlySpan<float> k = kps.Slice(i * 10, 10);
                Vector2 a = box.ToFrame((k[0] + col) * stride, (k[1] + row) * stride);
                Vector2 b = box.ToFrame((k[2] + col) * stride, (k[3] + row) * stride);
                faces.Add(
                    new Face(
                        box.ToFrame(cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2),
                        a.X <= b.X ? a : b,
                        a.X <= b.X ? b : a,
                        box.ToFrame((k[4] + col) * stride, (k[5] + row) * stride),
                        score
                    )
                );
            }
        }

        List<Face> kept = OnnxModels.SuppressOverlaps(faces, f => f.Box, f => f.Score, 0.3f);
        kept.Sort((x, y) => y.Box.Area.CompareTo(x.Box.Area));
        return kept;
    }

    public void Dispose() => _session.Dispose();
}

/// <summary>MediaPipe palm detector: about 10 ms at 192x192.</summary>
internal sealed class PalmDetector : IDisposable
{
    public const int InputSize = 192;

    // SSD anchors for the 192x192 model: two per cell on a 24x24 grid, six per cell on 12x12.
    private static readonly Vector2[] s_anchors = BuildAnchors();

    private readonly InferenceSession _session = OnnxModels.Load("palm_detection.onnx");
    private readonly float[] _input = new float[3 * InputSize * InputSize];

    internal static Vector2[] BuildAnchors()
    {
        var anchors = new List<Vector2>(2016);
        foreach ((int grid, int perCell) in (ReadOnlySpan<(int, int)>)[(24, 2), (12, 6)])
        {
            for (int y = 0; y < grid; y++)
            for (int x = 0; x < grid; x++)
            for (int a = 0; a < perCell; a++)
                anchors.Add(new Vector2((x + 0.5f) / grid, (y + 0.5f) / grid));
        }
        return [.. anchors];
    }

    public List<Hand> Detect(ReadOnlySpan<byte> i420, FrameDimensions dims, float minScore = 0.6f)
    {
        Letterbox box = FrameSampler.Fill(
            i420,
            dims,
            _input,
            InputSize,
            channelsLast: true,
            bgr: false,
            range: 1
        );
        var tensor = new DenseTensor<float>(_input, [1, InputSize, InputSize, 3]);
        using var results = _session.Run([NamedOnnxValue.CreateFromTensor("input_1", tensor)]);
        ReadOnlySpan<float> boxes = OnnxModels.Output(results, "Identity");
        ReadOnlySpan<float> scores = OnnxModels.Output(results, "Identity_1");

        var hands = new List<Hand>();
        for (int i = 0; i < s_anchors.Length; i++)
        {
            float score = 1f / (1f + MathF.Exp(-Math.Clamp(scores[i], -80f, 80f)));
            if (score < minScore)
                continue;

            ReadOnlySpan<float> d = boxes.Slice(i * 18, 4);
            float cx = d[0] + s_anchors[i].X * InputSize;
            float cy = d[1] + s_anchors[i].Y * InputSize;
            hands.Add(
                new Hand(
                    box.ToFrame(cx - d[2] / 2, cy - d[3] / 2, cx + d[2] / 2, cy + d[3] / 2),
                    score
                )
            );
        }

        return OnnxModels.SuppressOverlaps(hands, h => h.Box, h => h.Score, 0.3f);
    }

    public void Dispose() => _session.Dispose();
}
