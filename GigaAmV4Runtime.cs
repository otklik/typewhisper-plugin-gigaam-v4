using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace TypeWhisper.Plugin.GigaAmV4;

internal interface IGigaAmV4Recognizer : IDisposable
{
    int CpuThreads { get; }
    string Transcribe(float[] samples, CancellationToken ct);
}

/// <summary>
/// CPU ONNX Runtime inference engine for GigaAM-v4 RNN-T (dual-head; outputs E2E head with punctuation and capitalization).
/// Configured with session.intra_op.allow_spinning=0 and bounded thread count for minimal background CPU impact.
/// </summary>
internal sealed class GigaAmV4Runtime : IGigaAmV4Recognizer
{
    private readonly GigaAmV4Features _features;
    private readonly GigaAmV4Tokenizer _tokenizer;
    private readonly InferenceSession _encoder;
    private readonly InferenceSession _advance;
    private readonly string _encoderFeaturesInput;
    private readonly string _encoderLengthsInput;
    private readonly string _encoderLengthsOutput;
    private readonly string _encoderProjectedOutput;
    private readonly string _advanceProjectedInput;
    private readonly string _advanceLengthsInput;
    private readonly string _advanceTokensOutput;
    private bool _disposed;

    public int CpuThreads { get; }

    public GigaAmV4Runtime(string modelDirectory, int cpuThreads = 8)
    {
        CpuThreads = Math.Clamp(cpuThreads, 1, 16);
        _features = GigaAmV4Features.LoadFromNpz(Path.Join(modelDirectory, GigaAmV4ModelFiles.Mel));
        _tokenizer = GigaAmV4Tokenizer.Load(Path.Join(modelDirectory, GigaAmV4ModelFiles.E2eTokenizer));

        var sessions = new List<InferenceSession>(2);
        try
        {
            _encoder = CreateSession(Path.Join(modelDirectory, GigaAmV4ModelFiles.Encoder), CpuThreads);
            sessions.Add(_encoder);
            _advance = CreateSession(Path.Join(modelDirectory, GigaAmV4ModelFiles.Advance), CpuThreads);
            sessions.Add(_advance);
        }
        catch
        {
            foreach (var s in sessions) s.Dispose();
            throw;
        }

        // Resolve input/output names dynamically from model metadata to avoid brittle assumptions.
        var encInputs = _encoder.InputMetadata.Keys.ToList();
        if (encInputs.Count != 2)
            throw new InvalidDataException($"Expected 2 encoder inputs, got [{string.Join(", ", encInputs)}].");
        _encoderFeaturesInput = encInputs[0];
        _encoderLengthsInput = encInputs[1];

        var encOutputs = _encoder.OutputMetadata.Keys.ToList();
        _encoderLengthsOutput = encOutputs.FirstOrDefault(n => n.Contains("len", StringComparison.OrdinalIgnoreCase)) ?? encOutputs[0];
        _encoderProjectedOutput = encOutputs.FirstOrDefault(n => !string.Equals(n, _encoderLengthsOutput, StringComparison.Ordinal))
            ?? throw new InvalidDataException($"Unexpected encoder outputs: [{string.Join(", ", encOutputs)}].");

        var advInputs = _advance.InputMetadata.Keys.ToList();
        _advanceProjectedInput = advInputs.FirstOrDefault(n => n.Contains("proj", StringComparison.OrdinalIgnoreCase)) ?? advInputs[0];
        _advanceLengthsInput = advInputs.FirstOrDefault(n => !string.Equals(n, _advanceProjectedInput, StringComparison.Ordinal)) ?? advInputs[1];
        _advanceTokensOutput = _advance.OutputMetadata.Keys.First();
    }

    private static SessionOptions CreateOptions(int threads)
    {
        var opts = new SessionOptions
        {
            IntraOpNumThreads = threads,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        opts.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        opts.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
        return opts;
    }

    private static InferenceSession CreateSession(string path, int threads)
    {
        using var opts = CreateOptions(threads);
        return new InferenceSession(path, opts);
    }

    public string Transcribe(float[] samples, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (samples.Length == 0) return "";
        ct.ThrowIfCancellationRequested();

        var (mel, frames) = _features.Extract(samples);
        var featuresTensor = new DenseTensor<float>(mel, [1, GigaAmV4Features.MelBins, frames]);
        var lengthsTensor = new DenseTensor<long>(new long[] { frames }, [1]);

        using var encResults = _encoder.Run(
        [
            NamedOnnxValue.CreateFromTensor(_encoderFeaturesInput, featuresTensor),
            NamedOnnxValue.CreateFromTensor(_encoderLengthsInput, lengthsTensor)
        ]);

        ct.ThrowIfCancellationRequested();

        var encLengths = GetNamed(encResults, _encoderLengthsOutput);
        var encProjected = GetNamed(encResults, _encoderProjectedOutput);

        using var advResults = _advance.Run(
        [
            CloneValue(_advanceProjectedInput, encProjected),
            CloneValue(_advanceLengthsInput, encLengths)
        ]);

        var tokensTensor = GetNamed(advResults, _advanceTokensOutput).AsTensor<long>();
        LastTokenDims = tokensTensor.Dimensions.ToArray();
        var e2eTokens = ExtractE2eHead(tokensTensor);
        return _tokenizer.Decode(e2eTokens);
    }

    /// <summary>
    /// Matches rnnt_transcribe.py: rows = tokens.transpose(1, 2, 0)[:, 0, :] -> head 0 ("e2e").
    /// Therefore tokens[t, headIndex, batchIndex] = tokens[t, 0, 0] for head 0, batch 0.
    /// </summary>
    internal static int[] ExtractE2eHead(Tensor<long> tokens)
    {
        var dims = tokens.Dimensions;
        if (dims.Length == 3)
        {
            // Shape [T, H, B] -> transpose(1,2,0) is [H, B, T] -> [:, 0, :] is [H, T].
            // Check which axis is heads (size 2) and which is batch (size 1) to stay safe.
            var d0 = dims[0];
            var d1 = dims[1];
            var d2 = dims[2];

            int[] result;
            if (d1 == 2 && d2 == 1)
            {
                result = new int[d0];
                for (var t = 0; t < d0; t++)
                    result[t] = (int)tokens[t, 0, 0];
                return result;
            }
            if (d0 == 2 && d1 == 1)
            {
                result = new int[d2];
                for (var t = 0; t < d2; t++)
                    result[t] = (int)tokens[0, 0, t];
                return result;
            }
            if (d0 == 1 && d1 == 2)
            {
                result = new int[d2];
                for (var t = 0; t < d2; t++)
                    result[t] = (int)tokens[0, 0, t];
                return result;
            }
            // Fallback matching literal transpose(1,2,0)[:,0,:] -> [t, 0, 0]
            result = new int[d0];
            for (var t = 0; t < d0; t++)
                result[t] = (int)tokens[t, 0, 0];
            return result;
        }
        throw new InvalidDataException($"Unexpected advance output rank {dims.Length}: [{string.Join(", ", dims.ToArray())}].");
    }

    private static NamedOnnxValue CloneValue(string targetName, NamedOnnxValue value)
    {
        return value.Value switch
        {
            Tensor<float> f => NamedOnnxValue.CreateFromTensor(targetName, new DenseTensor<float>(f.ToArray(), f.Dimensions.ToArray())),
            Tensor<long> l => NamedOnnxValue.CreateFromTensor(targetName, new DenseTensor<long>(l.ToArray(), l.Dimensions.ToArray())),
            Tensor<int> i => NamedOnnxValue.CreateFromTensor(targetName, new DenseTensor<int>(i.ToArray(), i.Dimensions.ToArray())),
            _ => throw new InvalidDataException($"Unsupported encoder output value type: {value.Value?.GetType().Name ?? "null"}")
        };
    }

    private static NamedOnnxValue GetNamed(IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results, string name)
        => results.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.Ordinal))
           ?? throw new InvalidDataException($"ONNX output '{name}' was not returned.");

    public string DebugMetadataSummary()
    {
        var encIn = string.Join(", ", _encoder.InputMetadata.Select(kv => $"{kv.Key}:{kv.Value.ElementType}[{string.Join(',', kv.Value.Dimensions)}]"));
        var encOut = string.Join(", ", _encoder.OutputMetadata.Select(kv => $"{kv.Key}:{kv.Value.ElementType}[{string.Join(',', kv.Value.Dimensions)}]"));
        var advIn = string.Join(", ", _advance.InputMetadata.Select(kv => $"{kv.Key}:{kv.Value.ElementType}[{string.Join(',', kv.Value.Dimensions)}]"));
        var advOut = string.Join(", ", _advance.OutputMetadata.Select(kv => $"{kv.Key}:{kv.Value.ElementType}[{string.Join(',', kv.Value.Dimensions)}]"));
        return $"ENC IN({encIn}) OUT({encOut}) | ADV IN({advIn}) OUT({advOut}) | VOCAB({_tokenizer.VocabSize})";
    }

    public int[]? LastTokenDims { get; private set; }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _advance.Dispose();
        _encoder.Dispose();
    }
}
