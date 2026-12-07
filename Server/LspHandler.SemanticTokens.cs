
using System.Collections.Generic;
using SystemVerilogCore.Documents;

namespace SystemVerilogLanguageServer.Server;

/// <summary>
/// Builds the LSP relative-encoded <c>data</c> array for semantic tokens.
/// </summary>
/// <remarks>
/// <para>
/// LSP semantic tokens cannot span lines: a token carries a start position and
/// a LENGTH, and a length that crosses a line terminator is not expressible.
/// A <c>/* ... */</c> block comment is ONE span in the parser (the editor
/// paints it in one call to <c>SetColorAt</c>), so emitting it as a single
/// token meant everything after the first line lost its colour - which is
/// exactly how a multi-line block comment looked: only its first line was
/// highlighted.
/// </para>
/// <para>
/// The fix is to SPLIT such a token into one token per line it covers. The
/// pieces abut (the first starts at the token, the last ends at it, the middle
/// ones cover whole lines), so the colour is continuous and the stream stays
/// sorted and non-overlapping - the two rules VS Code enforces
/// (<c>NormalizeTokens</c> guarantees the same for the input).
/// </para>
/// </remarks>
public sealed partial class LspHandler
{
    /// <summary>
    /// Encodes <paramref name="tokens"/> as the LSP semantic-token
    /// <c>data</c> array, keeping only the lines in
    /// [<paramref name="rangeStartLine"/>, <paramref name="rangeEndLine"/>].
    /// </summary>
    /// <param name="tokens">
    /// The document's colour tokens (document-absolute offsets). Sorted here, so
    /// the caller does not have to.
    /// </param>
    /// <param name="document">The document the offsets belong to.</param>
    /// <param name="rangeStartLine">First line to emit (0-based, inclusive).</param>
    /// <param name="rangeEndLine">Last line to emit (0-based, inclusive).</param>
    private static List<int> BuildSemanticTokenData(
        List<TokenInfo> tokens,
        SystemVerilogCore.Documents.EditableTextDocument document,
        int rangeStartLine,
        int rangeEndLine)
    {
        List<int> data = new();
        if (tokens.Count == 0) return data;

        List<TokenInfo> sorted = new(tokens);
        sorted.Sort((a, b) => a.Start.CompareTo(b.Start));

        int prevLine = 0;
        int prevChar = 0;
        foreach (TokenInfo token in sorted)
        {
            int firstLine = document.GetLineAt(token.Start);
            int lastLine = document.GetLineAt(token.End);

            for (int line = firstLine; line <= lastLine; line++)
            {
                if (line < rangeStartLine || line > rangeEndLine) continue;

                int lineStart = document.GetLineStartIndex(line);
                int lineEnd = lineStart + document.GetLineLength(line);

                // The piece of the token that falls on this line. Clamping to
                // the line (rather than to the token) is what turns one
                // multi-line span into one token per line.
                int pieceStart = token.Start > lineStart ? token.Start : lineStart;
                int pieceEnd = token.End < lineEnd ? token.End : lineEnd;

                // An empty piece means the token only touches this line's line
                // terminator (e.g. a span ending exactly at a '\n'), or the line
                // is empty. Either way there is nothing to colour.
                if (pieceEnd <= pieceStart) continue;

                int startChar = pieceStart - lineStart;
                int deltaLine = line - prevLine;
                int deltaChar = (line == prevLine) ? startChar - prevChar : startChar;

                data.Add(deltaLine);
                data.Add(deltaChar);
                data.Add(pieceEnd - pieceStart);
                data.Add((int)token.Type);
                data.Add(0); // no modifiers

                prevLine = line;
                prevChar = startChar;
            }
        }
        return data;
    }
}
