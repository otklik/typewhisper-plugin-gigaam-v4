using System.Security.Cryptography;

namespace TypeWhisper.Plugin.GigaAmV4;

internal sealed record GigaAmV4ModelFile(string Name, long Size, string Sha256);

internal static class GigaAmV4ModelFiles
{
    public const string Encoder = "v4_rnnt_encoder.int8.onnx";
    public const string Advance = "v4_rnnt_advance.onnx";
    public const string Mel = "v4_rnnt_mel.npz";
    public const string E2eTokenizer = "v4_rnnt_e2e_tokenizer.model";
}

/// <summary>
/// Downloads pinned GigaAM-v4 RNN-T int8 ONNX files from ai-babai/gigaam-v4-onnx
/// and publishes each file only after exact size and SHA-256 verification.
/// </summary>
internal sealed class GigaAmV4ModelAssets(HttpClient http)
{
    internal const string Revision = "b383b237364db47ff2e0682cde51be5396c97b7b";
    internal const string BaseUrl = "https://huggingface.co/ai-babai/gigaam-v4-onnx/resolve/" + Revision + "/rnnt";
    private const string UnverifiedSuffix = ".unverified";
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    internal static readonly IReadOnlyList<GigaAmV4ModelFile> Files =
    [
        new(GigaAmV4ModelFiles.Encoder, 242_532_777, "4cc7dd3e2a5f1503239df920976d419287f67df87f1849fff0c34ce4b3d58e20"),
        new(GigaAmV4ModelFiles.Advance, 12_753_376, "d992302d83f03367202d4200cbdf2f74e65cb36d1e553f5ce330e73f26949b45"),
        new(GigaAmV4ModelFiles.Mel, 43_014, "8c6fe983296b38324dc41bff809d65dd9199d064f7873936d0b9e71f2e53784d"),
        new(GigaAmV4ModelFiles.E2eTokenizer, 14_686, "f547bcb38e071694ef1ddb25d9d40c86b4ab88cd0b16ab9fd52f27dd52c48e39")
    ];

    internal long TotalBytes { get; } = Files.Sum(f => f.Size);

    internal bool IsReady(string directory) =>
        Directory.Exists(directory) && Files.All(f => IsPresent(directory, f));

    internal async Task DownloadAsync(string directory, IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var missing = Files.Where(f => !IsPresent(directory, f)).ToList();
        double total = TotalBytes;
        double completed = Files.Except(missing).Sum(f => f.Size);
        progress?.Report(total > 0 ? completed / total : 1.0);

        foreach (var file in missing)
        {
            ct.ThrowIfCancellationRequested();
            var destination = Path.Join(directory, file.Name);
            var temp = destination + UnverifiedSuffix;
            TryDelete(temp);

            var url = $"{BaseUrl}/{file.Name}";
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var target = File.Create(temp))
            {
                var buffer = new byte[128 * 1024];
                long received = 0;
                while (true)
                {
                    using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    stallCts.CancelAfter(StallTimeout);
                    int read;
                    try
                    {
                        read = await source.ReadAsync(buffer, stallCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new TimeoutException($"Download stalled while fetching {file.Name} (no data for {StallTimeout.TotalSeconds:0} seconds).");
                    }
                    if (read == 0) break;
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    progress?.Report((completed + received) / total);
                }
            }

            await VerifyAsync(file, temp, ct).ConfigureAwait(false);
            File.Move(temp, destination, overwrite: true);
            completed += file.Size;
            progress?.Report(completed / total);
        }
    }

    private static bool IsPresent(string directory, GigaAmV4ModelFile file) =>
        new FileInfo(Path.Join(directory, file.Name)) is { Exists: true } info && info.Length == file.Size;

    private static async Task VerifyAsync(GigaAmV4ModelFile file, string path, CancellationToken ct)
    {
        string actual;
        long length;
        await using (var stream = File.OpenRead(path))
        {
            length = stream.Length;
            actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
        }
        if (length == file.Size && string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
            return;
        TryDelete(path);
        throw new InvalidDataException($"Downloaded {file.Name} failed checksum verification (expected {file.Sha256}, got {actual.ToLowerInvariant()}).");
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
