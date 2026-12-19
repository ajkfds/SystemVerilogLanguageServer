using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;

namespace SystemVerilogLanguageServer.Server;

/// <summary>
/// <c>rtl/theme</c> — the semantic-token colour palette, derived from the
/// plugin's <c>CodeDrawStyle</c> so the editor and the VS Code extension share
/// one source of truth.
///
/// <para>
/// This is a non-standard request (vendor prefix <c>rtl/</c>): the standard
/// <c>semanticTokens</c> result carries token types, never colours, so the
/// palette has to travel on its own channel. The client writes the returned
/// rules into <c>editor.semanticTokenColorCustomizations</c>.
/// </para>
///
/// <para>
/// The colours are the plugin's own RGB values, adjusted for a dark VS Code
/// theme where the original (tuned for the editor's light background) would
/// read as white. The mapping from <c>ColorType</c> to LSP token type lives
/// here, next to the palette, so adding a token type only touches this file.
/// </para>
/// </summary>
public sealed partial class LspHandler
{
    /// <summary>
    /// LSP semantic token type → plugin <c>CodeDrawStyle.ColorType</c>. The
    /// order of the token types must match the legend advertised in
    /// <c>initialize</c> (see <see cref="SemanticTokenTypes"/>).
    /// </summary>
    private static readonly (string TokenType, SystemVerilogCore.Documents.VerilogColorType ColorType)[] TokenColorMap =
    {
        ("keyword", SystemVerilogCore.Documents.VerilogColorType.Keyword),
        ("comment", SystemVerilogCore.Documents.VerilogColorType.Comment),
        ("string", SystemVerilogCore.Documents.VerilogColorType.Number),
        ("number", SystemVerilogCore.Documents.VerilogColorType.Number),
        ("macro", SystemVerilogCore.Documents.VerilogColorType.Parameter),
        ("function", SystemVerilogCore.Documents.VerilogColorType.Identifier),
        ("type", SystemVerilogCore.Documents.VerilogColorType.Identifier),
        ("variable", SystemVerilogCore.Documents.VerilogColorType.Variable),
        ("property", SystemVerilogCore.Documents.VerilogColorType.Net),
        ("parameter", SystemVerilogCore.Documents.VerilogColorType.Parameter),
        ("register", SystemVerilogCore.Documents.VerilogColorType.Register),
        // "identifier" is the token type for a *declaration* name: the module
        // name of an instantiation, the instance name, a named port label
        // (`.clk`), a function / task name. The editor paints all of those
        // with ColorType.Identifier (teal), so the mapping has to be
        // Identifier - mapping it to Normal made the instance name and the
        // port labels grey in VS Code while the editor shows them coloured.
        //
        // Plain *references* (a signal read in an expression) are emitted as
        // their data-object type (property / variable / register / parameter),
        // so they are unaffected by this rule.
        ("identifier", SystemVerilogCore.Documents.VerilogColorType.Identifier),
        // "reference" is the generic fallback token the lightweight scanner
        // emits for a word it could not classify (it has no symbol table). It
        // must stay the default foreground, otherwise every unresolved word in
        // a file the real parser could not handle would turn teal.
        ("reference", SystemVerilogCore.Documents.VerilogColorType.Normal),
        // "inactive" is the parser's ColorType.Inactivated (#969696): a block
        // that is NOT the one the document is currently being shown as. When an
        // instance node is clicked the file is parsed AS that instance, and every
        // OTHER module in the same file is greyed out - the editor's "invalid
        // colour". Without its own token type this fell through to "reference"
        // (the normal foreground), so the other blocks looked exactly like the
        // selected one.
        ("inactive", SystemVerilogCore.Documents.VerilogColorType.Inactivated),
        // Comment annotations inside a comment: the editor paints the whole
        // comment with ColorType.Comment and then re-paints the annotation
        // tokens (`@sync`, `:`, the clock name, `@clock`, `@scope ...`) with
        // HighLightedComment / CommentAnnotation. Both of those palette entries
        // hold the same value, so one token type covers them.
        ("annotation", SystemVerilogCore.Documents.VerilogColorType.CommentAnnotation),
    };

    /// <summary>
    /// The semantic token types, in legend order. Shared by the capability
    /// advertisement and the theme so the two can never drift apart.
    /// </summary>
    internal static readonly string[] SemanticTokenTypes =
    {
        "keyword", "comment", "string", "number", "macro",
        "function", "type", "variable", "property", "parameter", "register", "identifier",
        // Generic fallback for a word the lightweight scanner could not
        // classify. It must stay the default foreground; see the note on the
        // "reference" rule in TokenColorMap.
        "reference",
        // Comment annotations (`// @sync:clk`, `// @clock`, `// @scope ...`)
        // are painted inside the comment with the editor's
        // ColorType.HighLightedComment / ColorType.CommentAnnotation, which is
        // a different colour from a plain comment. They need their own token
        // type: mapping them onto "comment" made them indistinguishable from
        // the surrounding comment text in VS Code.
        "annotation",
        // A block that is not the one the document is being shown as (see the
        // "inactive" rule in TokenColorMap). It is a real token type rather than
        // a reuse of "reference", because the two mean opposite things: a
        // reference is a use site in the code being read, an inactive block is
        // code that is deliberately greyed out.
        //
        // <b>LAST, and it must stay last.</b> This array is indexed by the
        // `TokenTypes` enum value, so its order IS the wire encoding. Appending
        // "inactive" before "annotation" (a natural place to put it) shifted
        // every later index by one and the tokens were decoded as the wrong
        // type - the grey-out silently vanished and `annotation` colours moved.
        "inactive",
    };

    /// <summary>
    /// Returns the colour rules for <c>editor.semanticTokenColorCustomizations</c>.
    /// </summary>
    private object? HandleTheme(JsonElement parameters, CancellationToken cancellationToken)
    {
        Dictionary<string, string> rules = new();

        // The palette is UI-free, so the server reads it without Avalonia.
        foreach ((string tokenType, SystemVerilogCore.Documents.VerilogColorType colorType) in TokenColorMap)
        {
            rules[tokenType] = SystemVerilogCore.Documents.VerilogColorPalette.ToHex(colorType);
        }

        return new ThemeResult
        {
            Rules = rules,
            // the legend the client must use for the semantic tokens provider
            TokenTypes = new List<string>(SemanticTokenTypes),
            Tones = BuildToneTable(),
        };
    }

    /// <summary>
    /// The palette keyed by TONE (<c>UiText.Tone</c>), for the server-described
    /// UI: tone name → <c>#RRGGBB</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The key is the <c>VerilogColorType</c> member name in camelCase - the
    /// exact spelling <see cref="SystemVerilogCore.Ui.UiText.Tone"/> serialises
    /// to - so a renderer looks a run's colour up with no mapping table of its
    /// own.
    /// </para>
    /// <para>
    /// Built by iterating <c>VerilogColorPalette.All</c>, so a new palette slot
    /// appears here without anyone remembering to add it, and the values come
    /// from the same table the semantic-token rules use. One source, two
    /// consumers.
    /// </para>
    /// <para>
    /// Sent with BOTH <c>rtl/theme</c> (which the extension writes into the
    /// editor's settings) and <c>rtl/ui/open</c> (which the webview needs, since
    /// it cannot read <c>editor.semanticTokenColorCustomizations</c>). The form
    /// path has to carry it because the webview bakes it into the page at load
    /// time; asking for it separately would be a second round trip per form.
    /// </para>
    /// </remarks>
    private static Dictionary<string, string> BuildToneTable()
    {
        Dictionary<string, string> tones = new();
        foreach (SystemVerilogCore.Documents.VerilogColorType colorType
                 in SystemVerilogCore.Documents.VerilogColorPalette.All)
        {
            string name = colorType.ToString();
            string key = char.ToLowerInvariant(name[0]) + name.Substring(1);
            tones[key] = SystemVerilogCore.Documents.VerilogColorPalette.ToHex(colorType);
        }
        return tones;
    }

    // NOTE: a ToHex(Avalonia.Media.Color) helper used to live here. The palette
    // is read through VerilogColorPalette (plain #RRGGBB strings) now, so it had
    // no caller - and it was the only Avalonia type this assembly named.
}
