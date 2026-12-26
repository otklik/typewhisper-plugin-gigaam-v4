using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics.Tensors;
using System.Text;
using System.Text.RegularExpressions;

namespace TypeWhisper.Plugin.GigaAmV4;

/// <summary>
/// Pure C# log-mel feature extractor matching gigaam.preprocess.FeatureExtractor
/// (sample_rate=16000, n_fft=320, win_length=320, hop_length=160, center=false, 64 HTK mel bins).
/// Loads window and filterbank directly from v4_rnnt_mel.npz.
/// </summary>
internal sealed partial class GigaAmV4Features
{
    internal const int SampleRate = 16000;
    internal const int WinLength = 320;
    internal const int HopLength = 160;
    internal const int NFft = 320;
    internal const int FreqBins = NFft / 2 + 1; // 161
    internal const int MelBins = 64;
    private const float LogFloor = 1e-9f;
    private const float LogCeiling = 1e9f;

    private readonly float[] _window;           // [320]
    private readonly float[][] _filterbankCols; // [64][161] (transposed for SIMD dot product)
    private readonly float[][] _cosTable;       // [161][320]
    private readonly float[][] _sinTable;       // [161][320]

    private GigaAmV4Features(float[] window, float[][] filterbankCols)
    {
        _window = window;
        _filterbankCols = filterbankCols;
        _cosTable = new float[FreqBins][];
        _sinTable = new float[FreqBins][];

        const double TwoPiOverN = 2.0 * Math.PI / NFft;
        for (var k = 0; k < FreqBins; k++)
        {
            var cosRow = new float[WinLength];
            var sinRow = new float[WinLength];
            for (var n = 0; n < WinLength; n++)
            {
                var angle = TwoPiOverN * k * n;
                cosRow[n] = (float)Math.Cos(angle);
                sinRow[n] = (float)(-Math.Sin(angle));
            }
            _cosTable[k] = cosRow;
            _sinTable[k] = sinRow;
        }
    }

    public static GigaAmV4Features LoadFromNpz(string npzPath)
    {
        using var zip = ZipFile.OpenRead(npzPath);
        var (windowData, windowShape) = ReadNpyFloat32(zip, "window.npy");
        if (windowShape.Length != 1 || windowShape[0] != WinLength)
            throw new InvalidDataException($"Unexpected window.npy shape: [{string.Join(", ", windowShape)}].");

        var (fbData, fbShape) = ReadNpyFloat32(zip, "filterbank.npy");
        if (fbShape.Length != 2 || fbShape[0] != FreqBins || fbShape[1] != MelBins)
            throw new InvalidDataException($"Unexpected filterbank.npy shape: [{string.Join(", ", fbShape)}].");

        // Transpose [161, 64] -> [64][161] so each mel bin is contiguous for SIMD TensorPrimitives.Dot.
        var cols = new float[MelBins][];
        for (var m = 0; m < MelBins; m++)
        {
            var col = new float[FreqBins];
            for (var k = 0; k < FreqBins; k++)
                col[k] = fbData[k * MelBins + m];
            cols[m] = col;
        }

        return new GigaAmV4Features(windowData, cols);
    }

    /// <summary>
    /// Computes [1, 64, numFrames] row-major log-mel features matching numpy rnnt_transcribe.py.
    /// </summary>
    public (float[] Features, int Frames) Extract(ReadOnlySpan<float> samples)
    {
        // Pad very short audio to at least 1 window (actually 1 s matches GigaAM v3 safe minimum).
        float[]? padded = null;
        if (samples.Length < SampleRate)
        {
            padded = new float[SampleRate];
            samples.CopyTo(padded);
            samples = padded;
        }

        var numFrames = 1 + (samples.Length - WinLength) / HopLength;
        var output = new float[MelBins * numFrames];
        var windowed = new float[WinLength];
        var power = new float[FreqBins];

        for (var t = 0; t < numFrames; t++)
        {
            var start = t * HopLength;
            TensorPrimitives.Multiply(samples.Slice(start, WinLength), _window, windowed);

            for (var k = 0; k < FreqBins; k++)
            {
                var re = TensorPrimitives.Dot(windowed, _cosTable[k]);
                var im = TensorPrimitives.Dot(windowed, _sinTable[k]);
                power[k] = re * re + im * im;
            }

            for (var m = 0; m < MelBins; m++)
            {
                var energy = TensorPrimitives.Dot(power, _filterbankCols[m]);
                output[m * numFrames + t] = MathF.Log(Math.Clamp(energy, LogFloor, LogCeiling));
            }
        }

        return (output, numFrames);
    }

    private static (float[] Data, int[] Shape) ReadNpyFloat32(ZipArchive zip, string entryName)
    {
        var entry = zip.GetEntry(entryName)
            ?? throw new InvalidDataException($"Missing '{entryName}' in mel NPZ archive.");
        using var stream = entry.Open();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var bytes = ms.ToArray();

        if (bytes.Length < 10 || bytes[0] != 0x93 || Encoding.ASCII.GetString(bytes, 1, 5) != "NUMPY")
            throw new InvalidDataException($"Invalid NPY header in '{entryName}'.");

        var major = bytes[6];
        int headerLen;
        int dataOffset;
        if (major == 1)
        {
            headerLen = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8, 2));
            dataOffset = 10 + headerLen;
        }
        else if (major == 2)
        {
            headerLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8, 4));
            dataOffset = 12 + headerLen;
        }
        else
        {
            throw new InvalidDataException($"Unsupported NPY version {major} in '{entryName}'.");
        }

        var header = Encoding.Latin1.GetString(bytes, major == 1 ? 10 : 12, headerLen);
        if (!header.Contains("'<f4'", StringComparison.Ordinal))
            throw new InvalidDataException($"Expected little-endian float32 NPY array in '{entryName}', got: {header}");
        if (header.Contains("'fortran_order': True", StringComparison.Ordinal))
            throw new InvalidDataException($"Fortran-order NPY arrays are not supported ('{entryName}').");

        var match = ShapeRegex().Match(header);
        if (!match.Success)
            throw new InvalidDataException($"Could not parse NPY shape from header: {header}");

        var shape = match.Groups[1].Value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(int.Parse)
            .ToArray();

        var elementCount = (bytes.Length - dataOffset) / sizeof(float);
        var result = new float[elementCount];
        Buffer.BlockCopy(bytes, dataOffset, result, 0, elementCount * sizeof(float));
        return (result, shape);
    }

    [GeneratedRegex(@"'shape':\s*\(([^)]*)\)")]
    private static partial Regex ShapeRegex();
}
