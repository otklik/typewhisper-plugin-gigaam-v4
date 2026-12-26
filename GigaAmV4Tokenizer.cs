using System.Text;
using System.Text.RegularExpressions;

namespace TypeWhisper.Plugin.GigaAmV4;

/// <summary>
/// Minimal pure C# SentencePiece ModelProto reader and decoder for v4_rnnt_e2e_tokenizer.model.
/// Extracts top-level repeated field 1 (SentencePiece), nested field 1 (UTF-8 piece string).
/// </summary>
internal sealed partial class GigaAmV4Tokenizer
{
    private const char WordStart = '▁';
    private readonly string[] _pieces;

    private GigaAmV4Tokenizer(string[] pieces) => _pieces = pieces;

    public int VocabSize => _pieces.Length;

    public static GigaAmV4Tokenizer Load(string modelPath)
    {
        var buffer = File.ReadAllBytes(modelPath);
        var pieces = new List<string>(1024);

        var offset = 0;
        while (offset < buffer.Length)
        {
            var tag = ReadVarint(buffer, ref offset);
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);

            if (fieldNumber == 1 && wireType == 2)
            {
                var length = (int)ReadVarint(buffer, ref offset);
                var end = offset + length;
                var piece = ReadPieceText(buffer, offset, end);
                pieces.Add(piece ?? "");
                offset = end;
            }
            else
            {
                SkipField(buffer, wireType, ref offset);
            }
        }

        if (pieces.Count == 0)
            throw new InvalidDataException("No SentencePiece entries found in tokenizer model.");

        return new GigaAmV4Tokenizer(pieces.ToArray());
    }

    public string Decode(ReadOnlySpan<int> tokenIds)
    {
        var sb = new StringBuilder(tokenIds.Length * 3);
        foreach (var id in tokenIds)
        {
            if (id < 0 || id >= _pieces.Length) continue;
            var piece = _pieces[id];
            if (piece is "<unk>" or "<s>" or "</s>" or "<blk>" or "<pad>") continue;
            sb.Append(piece);
        }

        return NormalizeSpacing(sb.Replace(WordStart, ' ').ToString());
    }

    internal static string NormalizeSpacing(string text)
    {
        var result = Whitespace().Replace(text, " ");
        result = SpaceBeforeClosing().Replace(result, "$1");
        result = SpaceAfterOpening().Replace(result, "$1");
        return result.Trim(' ');
    }

    private static string? ReadPieceText(byte[] buffer, int start, int end)
    {
        var offset = start;
        while (offset < end)
        {
            var tag = ReadVarint(buffer, ref offset);
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (fieldNumber == 1 && wireType == 2)
            {
                var length = (int)ReadVarint(buffer, ref offset);
                var text = Encoding.UTF8.GetString(buffer, offset, length);
                return text;
            }
            SkipField(buffer, wireType, ref offset);
        }
        return null;
    }

    private static ulong ReadVarint(byte[] buffer, ref int offset)
    {
        ulong result = 0;
        var shift = 0;
        while (offset < buffer.Length)
        {
            var b = buffer[offset++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
            shift += 7;
            if (shift >= 70) throw new InvalidDataException("Invalid protobuf varint in tokenizer model.");
        }
        throw new InvalidDataException("Unexpected end of protobuf stream in tokenizer model.");
    }

    private static void SkipField(byte[] buffer, int wireType, ref int offset)
    {
        switch (wireType)
        {
            case 0:
                ReadVarint(buffer, ref offset);
                break;
            case 1:
                offset += 8;
                break;
            case 2:
                var length = (int)ReadVarint(buffer, ref offset);
                offset += length;
                break;
            case 5:
                offset += 4;
                break;
            default:
                throw new InvalidDataException($"Unsupported protobuf wire type {wireType} in tokenizer model.");
        }
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@" +([.,!?:;…»)\]])")]
    private static partial Regex SpaceBeforeClosing();

    [GeneratedRegex(@"([«(\[]) +")]
    private static partial Regex SpaceAfterOpening();
}
