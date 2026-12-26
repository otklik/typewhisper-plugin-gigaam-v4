namespace TypeWhisper.Plugin.GigaAmV4;

/// <summary>
/// Cuts recordings longer than 25 seconds (comfortably under GigaAM-v4's 30 s limit)
/// at the quietest 200 ms stretch near an even split point.
/// </summary>
internal static class GigaAmV4Chunking
{
    internal const int MaximumChunkSeconds = 25;
    private const int SearchWindowSamples = 5 * GigaAmV4Features.SampleRate;
    private const int FrameLength = GigaAmV4Features.SampleRate / 100; // 10 ms
    private const int QuietStretchFrames = 20;                          // 200 ms
    private static readonly char[] SentenceEnds = ['.', '!', '?', '…'];

    internal static IReadOnlyList<(int Offset, int Count)> ChunkRanges(ReadOnlySpan<float> samples, int maxChunkSamples)
    {
        if (samples.Length <= maxChunkSamples)
            return samples.IsEmpty ? [] : [(0, samples.Length)];

        var chunkCount = (samples.Length + maxChunkSamples - 1) / maxChunkSamples;
        var targetLength = samples.Length / chunkCount;
        var ranges = new List<(int, int)>(chunkCount);
        var start = 0;

        while (samples.Length - start > maxChunkSamples)
        {
            var ideal = start + targetLength;
            var searchStart = Math.Max(start + FrameLength, ideal - SearchWindowSamples / 2);
            var searchEnd = Math.Min(start + maxChunkSamples, ideal + SearchWindowSamples / 2);
            var split = FindQuietestPoint(samples, searchStart, searchEnd);
            if (split <= start) split = Math.Min(samples.Length, start + maxChunkSamples);
            ranges.Add((start, split - start));
            start = split;
        }

        if (start < samples.Length)
            ranges.Add((start, samples.Length - start));
        return ranges;
    }

    private static int FindQuietestPoint(ReadOnlySpan<float> samples, int start, int end)
    {
        var frameCount = (end - start) / FrameLength;
        if (frameCount <= 0) return (start + end) / 2;

        var energies = new double[frameCount];
        for (var f = 0; f < frameCount; f++)
        {
            var slice = samples.Slice(start + f * FrameLength, FrameLength);
            double sum = 0;
            for (var i = 0; i < slice.Length; i++)
                sum += slice[i] * slice[i];
            energies[f] = sum;
        }

        var stretch = Math.Min(QuietStretchFrames, frameCount);
        double window = 0;
        for (var f = 0; f < stretch; f++) window += energies[f];
        var bestEnergy = window;
        var bestStart = 0;

        for (var f = stretch; f < frameCount; f++)
        {
            window += energies[f] - energies[f - stretch];
            if (window < bestEnergy)
            {
                bestEnergy = window;
                bestStart = f - stretch + 1;
            }
        }

        return start + bestStart * FrameLength + stretch * FrameLength / 2;
    }

    internal static string Continuing(string transcript, string text)
    {
        if (transcript.Length == 0 || SentenceEnds.Contains(transcript[^1]) || text.Length < 2
            || !char.IsUpper(text[0]) || !char.IsLower(text[1]))
            return text;
        return char.ToLowerInvariant(text[0]) + text[1..];
    }

    internal static string Append(string transcript, string text)
    {
        text = text.Trim();
        if (text.Length == 0) return transcript;
        return transcript.Length == 0 ? text : transcript + " " + text;
    }
}
