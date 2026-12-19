namespace SystemVerilogLanguageServer.Server;

/// <summary>
/// The semantic-token vocabulary the LSP client is told about.
///
/// <para>
/// This file used to hold <c>LightweightParser</c>: a 640-line hand-written
/// scanner that extracted declarations, references and colouring tokens on its
/// own. It existed because the real parser lived in the editor plugin, which the
/// language server could not reference. The parser is in
/// <c>SystemVerilogCore</c> now, so the scanner was a second, weaker parse of
/// the same text: its symbol build was unreachable (the real parse always
/// produced a root) and its token fallback only disagreed with the colours the
/// parse had already assigned. It is deleted; the tokens come from the parser's
/// own colour spans (<c>ColorSegmentReader</c>).
/// </para>
///
/// <para>
/// Only the vocabulary survives, because it is the wire format of
/// <c>textDocument/semanticTokens</c> - the legend in <c>rtl/theme</c> and the
/// token stream are both expressed in it.
/// </para>
/// </summary>
public enum TokenTypes
{
    Keyword = 0,
    Comment = 1,
    String = 2,
    Number = 3,
    Macro = 4,
    Function = 5,
    Type = 6,
    Variable = 7,
    Property = 8,   // net
    Parameter = 9,
    Register = 10,
    /// <summary>
    /// A declaration name (module name of an instantiation, instance name,
    /// named port label, function / task name). The editor paints these with
    /// <c>ColorType.Identifier</c> (teal).
    /// </summary>
    Identifier = 11,
    /// <summary>
    /// A plain reference: the default foreground, never teal. Kept distinct from
    /// <see cref="Identifier"/> so a use site and a declaration cannot be
    /// painted the same way.
    /// </summary>
    Reference = 12,
    /// <summary>
    /// A comment annotation inside a comment (<c>// @sync:clk</c>,
    /// <c>// @clock</c>, <c>// @scope ...</c>). The editor paints the whole
    /// comment with <c>ColorType.Comment</c> and re-paints the annotation with
    /// <c>HighLightedComment</c> / <c>CommentAnnotation</c>, so it needs a
    /// token type of its own to keep that second colour.
    /// </summary>
    Annotation = 13,
    /// <summary>
    /// A building block that is not the one the document is currently shown as
    /// (<c>ColorType.Inactivated</c>, grey). Clicking an instance node parses
    /// the file AS that instance, and every other module in the same file is
    /// greyed out.
    /// </summary>
    Inactive = 14,
}

/// <summary>
/// One colouring span: a token type over a half-open document range.
/// </summary>
public sealed class TokenInfo
{
    public TokenTypes Type;
    public int Start;
    public int End;
}
