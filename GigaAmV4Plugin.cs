using System.Buffers.Binary;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.GigaAmV4;

/// <summary>
/// Local CPU speech-to-text plugin powered by GigaAM-v4 RNN-T (int8 ONNX).
/// Supports Russian and English with automatic punctuation and capitalization.
/// Runs with session.intra_op.allow_spinning=0 and bounded CPU threads (default: 3).
/// </summary>
public sealed class GigaAmV4Plugin : IPcmTranscriptionEnginePlugin, IPluginTextSettings
{
    internal const string Id = "com.local.gigaam-v4";
    internal const string ModelId = "gigaam-v4-e2e-rnnt";
    private const string SelectedModelSetting = "selectedModel";
    private const string CpuThreadsSetting = "cpuThreads";
    private const int DefaultCpuThreads = 8;

    private static readonly IReadOnlyList<string> SupportedLangs = ["ru", "en"];
    private static readonly IReadOnlyList<PluginSettingChoice> ThreadChoices =
    [
        new("1", "1 thread (ultra-light)"),
        new("2", "2 threads"),
        new("3", "3 threads (ultra-light)"),
        new("4", "4 threads"),
        new("6", "6 threads"),
        new("8", "8 threads (recommended)")
    ];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _http;
    private readonly GigaAmV4ModelAssets _assets;
    private IPluginHostServices? _host;
    private IGigaAmV4Recognizer? _recognizer;
    private string? _selected;
    private int _cpuThreads = DefaultCpuThreads;
    private bool _disposed;

    public GigaAmV4Plugin()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromHours(2) };
        _assets = new GigaAmV4ModelAssets(_http);
        var megabytes = (int)Math.Round(_assets.TotalBytes / (1024d * 1024));
        TranscriptionModels =
        [
            new(ModelId, "GigaAM v4 E2E RNN-T (RU + EN, CPU)")
            {
                Publisher = "Sber / ai-babai ONNX",
                SizeDescription = $"~{megabytes} MB",
                EstimatedSizeMB = megabytes,
                IsRecommended = true,
                LanguageCount = 2,
                LanguageCodes = SupportedLangs
            }
        ];
    }

    public string PluginId => Id;
    public string PluginName => "GigaAM v4 (Local CPU)";
    public string PluginVersion => "1.0.0";
    public string ProviderId => "gigaam-v4";
    public string ProviderDisplayName => PluginName;
    public bool IsConfigured => _selected is { } id && IsModelDownloaded(id);
    public string? SelectedModelId => _selected;
    public bool SupportsTranslation => false;
    public bool SupportsModelDownload => true;
    public bool SupportsModelRemoval => true;
    public bool SupportsLocalLivePreview => true;
    public IReadOnlyList<string> SupportedLanguages => SupportedLangs;
    public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; }

    public IReadOnlyList<PluginTextSetting> TextSettings =>
    [
        new(
            CpuThreadsSetting,
            "CPU threads",
            "Maximum ONNX Runtime worker threads used during transcription (no spinning in idle).",
            _cpuThreads.ToString(),
            MaxLength: 2)
        {
            Section = PluginSettingsSection.Transcription,
            SaveChoiceOnChange = true,
            Choices = ThreadChoices
        }
    ];

    public Task ActivateAsync(IPluginHostServices host)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _host = host;
        var savedModel = host.GetSetting<string>(SelectedModelSetting);
        _selected = savedModel == ModelId ? ModelId : null;
        _cpuThreads = ParseThreads(host.GetSetting<string>(CpuThreadsSetting));
        return Task.CompletedTask;
    }

    public async Task DeactivateAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Release();
            _host = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveTextSettingAsync(string id, string value, CancellationToken cancellationToken)
    {
        if (id != CpuThreadsSetting)
            throw new ArgumentException($"Unknown setting '{id}'.", nameof(id));
        var parsed = ParseThreads(value);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureActive();
            _host!.SetSetting(CpuThreadsSetting, parsed.ToString());
            if (parsed != _cpuThreads)
            {
                _cpuThreads = parsed;
                // Reload session lazily on next transcription with the new thread budget.
                Release();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void SelectModel(string modelId)
    {
        ValidateModel(modelId);
        EnsureActive();
        _host!.SetSetting(SelectedModelSetting, modelId);
        _selected = modelId;
    }

    public bool IsModelDownloaded(string modelId) =>
        modelId == ModelId && _host is not null && _assets.IsReady(ModelDirectory);

    public async Task DownloadModelAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
    {
        ValidateModel(modelId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureActive();
            await _assets.DownloadAsync(ModelDirectory, progress, ct).ConfigureAwait(false);
            _host!.NotifyCapabilitiesChanged();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveModelAsync(string modelId, CancellationToken ct)
    {
        ValidateModel(modelId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureActive();
            ct.ThrowIfCancellationRequested();
            Release();
            if (Directory.Exists(ModelDirectory))
                Directory.Delete(ModelDirectory, recursive: true);
            if (_selected == modelId)
            {
                _host!.SetSetting<string?>(SelectedModelSetting, null);
                _selected = null;
            }
            _host!.NotifyCapabilitiesChanged();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task LoadModelAsync(string modelId, CancellationToken ct)
    {
        ValidateModel(modelId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UnloadModelAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Release();
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return TranscribePcmAsync(DecodeWav(wavAudio), language, translate, ct);
    }

    public async Task<PluginTranscriptionResult> TranscribePcmAsync(
        ReadOnlyMemory<float> samples, string? language, bool translate, CancellationToken cancellationToken)
    {
        if (translate)
            throw new NotSupportedException("GigaAM v4 cannot translate. It transcribes Russian and English.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureActive();
            cancellationToken.ThrowIfCancellationRequested();
            if (samples.Span.ContainsAnyExceptInRange(-1f, 1f))
                throw new ArgumentException("PCM samples must be finite and normalized to [-1, 1].", nameof(samples));
            var detectedLang = language is "en" ? "en" : "ru";
            if (samples.IsEmpty)
                return new("", detectedLang, 0, null);

            await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            var recognizer = _recognizer!;
            return await Task.Run(() => TranscribeChunks(recognizer, samples, detectedLang, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static PluginTranscriptionResult TranscribeChunks(
        IGigaAmV4Recognizer recognizer, ReadOnlyMemory<float> samples, string language, CancellationToken ct)
    {
        const double SampleRate = GigaAmV4Features.SampleRate;
        var transcript = "";
        var segments = new List<PluginTranscriptionSegment>();
        var maxChunkSamples = GigaAmV4Chunking.MaximumChunkSeconds * GigaAmV4Features.SampleRate;

        foreach (var (offset, count) in GigaAmV4Chunking.ChunkRanges(samples.Span, maxChunkSamples))
        {
            ct.ThrowIfCancellationRequested();
            var raw = recognizer.Transcribe(samples.Slice(offset, count).ToArray(), ct).Trim();
            ct.ThrowIfCancellationRequested();
            var text = GigaAmV4Chunking.Continuing(transcript, raw);
            if (text.Length == 0) continue;
            transcript = GigaAmV4Chunking.Append(transcript, text);
            segments.Add(new(text, offset / SampleRate, (offset + count) / SampleRate));
        }

        return new(transcript, language, samples.Length / SampleRate, null) { Segments = segments };
    }

    private string ModelDirectory => Path.Join(_host!.PluginAssetDirectory, "Models", ModelId);

    private void EnsureActive()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_host is null)
            throw new InvalidOperationException("The GigaAM v4 plugin is not active.");
    }

    private async Task EnsureLoadedAsync(CancellationToken ct)
    {
        EnsureActive();
        ct.ThrowIfCancellationRequested();
        if (_recognizer is not null && _recognizer.CpuThreads == _cpuThreads) return;
        Release();
        if (!_assets.IsReady(ModelDirectory))
            throw new InvalidOperationException("Download the GigaAM v4 model before using it.");

        var directory = ModelDirectory;
        var threads = _cpuThreads;
        var loaded = await Task.Run(() => new GigaAmV4Runtime(directory, threads), ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
        {
            loaded.Dispose();
            ct.ThrowIfCancellationRequested();
        }
        _recognizer = loaded;
    }

    private void Release()
    {
        var existing = _recognizer;
        _recognizer = null;
        existing?.Dispose();
    }

    private static void ValidateModel(string modelId)
    {
        if (modelId != ModelId)
            throw new ArgumentException($"Unknown model '{modelId}'. Expected '{ModelId}'.", nameof(modelId));
    }

    private static int ParseThreads(string? value)
        => int.TryParse(value, out var n) && n is >= 1 and <= 16 ? n : DefaultCpuThreads;

    internal static float[] DecodeWav(byte[] wav)
    {
        if (wav.Length < 12 || !wav.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !wav.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new ArgumentException("Expected a RIFF WAVE audio buffer.", nameof(wav));

        var position = 12;
        var formatFound = false;
        while (position + 8 <= wav.Length)
        {
            var id = wav.AsSpan(position, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(position + 4, 4));
            var available = (int)Math.Min(size, (uint)(wav.Length - position - 8));
            var chunk = wav.AsSpan(position + 8, available);

            if (id.SequenceEqual("fmt "u8))
            {
                if (chunk.Length < 16
                    || BinaryPrimitives.ReadUInt16LittleEndian(chunk) != 1
                    || BinaryPrimitives.ReadUInt16LittleEndian(chunk[2..]) != 1
                    || BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]) != GigaAmV4Features.SampleRate
                    || BinaryPrimitives.ReadUInt16LittleEndian(chunk[14..]) != 16)
                    throw new ArgumentException("Expected PCM16 mono audio sampled at 16 kHz.", nameof(wav));
                formatFound = true;
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (!formatFound) break;
                var samples = new float[chunk.Length / 2];
                for (var i = 0; i < samples.Length; i++)
                    samples[i] = BinaryPrimitives.ReadInt16LittleEndian(chunk[(2 * i)..]) / 32768f;
                return samples;
            }

            position += 8 + available + (int)(size % 2);
        }

        throw new ArgumentException("Missing or invalid WAV chunks.", nameof(wav));
    }

    public void Dispose()
    {
        _gate.Wait();
        try
        {
            if (_disposed) return;
            _disposed = true;
            Release();
            _host = null;
            _http.Dispose();
        }
        finally
        {
            _gate.Release();
        }
    }
}
