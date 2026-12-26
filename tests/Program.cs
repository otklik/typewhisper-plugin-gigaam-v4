using System.Diagnostics;
using TypeWhisper.Plugin.GigaAmV4;

var modelDir = args.Length > 0
    ? args[0]
    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TypeWhisper-WinUI", "PluginData", "com.local.gigaam-v4", "Models", "gigaam-v4-e2e-rnnt");
var wavPath = args.Length > 1 ? args[1] : null;
var threads = args.Length > 2 && int.TryParse(args[2], out var t) ? t : 3;

Console.WriteLine($"Model dir: {modelDir}");
Console.WriteLine($"CPU threads: {threads}");

var loadSw = Stopwatch.StartNew();
using var runtime = new GigaAmV4Runtime(modelDir, threads);
loadSw.Stop();
Console.WriteLine($"Loaded in {loadSw.ElapsedMilliseconds} ms (WorkingSet={Environment.WorkingSet / 1024 / 1024} MB)");
Console.WriteLine(runtime.DebugMetadataSummary());

if (wavPath is null || !File.Exists(wavPath))
{
    Console.WriteLine("No wav provided; running synthetic 2s silence sanity check...");
    var silence = new float[32000];
    var sw0 = Stopwatch.StartNew();
    var text0 = runtime.Transcribe(silence, CancellationToken.None);
    sw0.Stop();
    Console.WriteLine($"Silence test ({sw0.ElapsedMilliseconds} ms): '{text0}'");
    return;
}

var wavBytes = File.ReadAllBytes(wavPath);
var samples = GigaAmV4Plugin.DecodeWav(wavBytes);
var audioSec = samples.Length / 16000.0;
Console.WriteLine($"Audio: {wavPath} ({audioSec:F2} s)");

// Warmup run + timed run
var swWarm = Stopwatch.StartNew();
var textWarm = runtime.Transcribe(samples, CancellationToken.None);
swWarm.Stop();
Console.WriteLine($"Run 1 (cold): {swWarm.ElapsedMilliseconds} ms (RTF={swWarm.Elapsed.TotalSeconds / audioSec:F4}, {audioSec / swWarm.Elapsed.TotalSeconds:F1}x RT)");
Console.WriteLine($"Text: {textWarm}");
Console.WriteLine($"LastTokenDims: [{string.Join(", ", runtime.LastTokenDims ?? [])}]");

var swRun = Stopwatch.StartNew();
var textRun = runtime.Transcribe(samples, CancellationToken.None);
swRun.Stop();
Console.WriteLine($"Run 2 (warm): {swRun.ElapsedMilliseconds} ms (RTF={swRun.Elapsed.TotalSeconds / audioSec:F4}, {audioSec / swRun.Elapsed.TotalSeconds:F1}x RT)");
Console.WriteLine($"WorkingSet after run: {Environment.WorkingSet / 1024 / 1024} MB");
