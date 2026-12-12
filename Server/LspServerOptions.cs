using System;
using System.Collections.Generic;
using SystemVerilogCore.Menus;
using SystemVerilogCore.Snippets;

namespace SystemVerilogLanguageServer.Server;

/// <summary>
/// Everything a host may configure about a language-server session, without
/// editing the server.
///
/// <para>
/// <b>Why this exists.</b> The server used to be a self-contained executable:
/// its CLI, its message loop and its tunables were all private to
/// <c>Program.cs</c>, so the only way to change anything was to edit the server
/// itself. <c>SystemVerilogLanguageServerWrapper</c> sits in front of it and
/// needs to (a) start the same LSP loop with a different tuning, (b) add menu
/// rows the server has never heard of. Both are configuration, so they belong
/// in one plain object rather than in a second server implementation.
/// </para>
///
/// <para>
/// <b>Defaults are the current behaviour.</b> Every property initialises to
/// exactly what the server hard-coded before this type existed, so a host that
/// passes nothing gets a byte-identical server. The standalone executable
/// (<c>Program.cs</c>) still runs that way.
/// </para>
/// </summary>
public sealed class LspServerOptions
{
    /// <summary>
    /// How many files the workspace scan parses eagerly at <c>initialize</c>
    /// before it moves the rest to the background.
    ///
    /// <para>
    /// The default (200) is the value the server used as a
    /// <c>private const</c>. A workspace with more files than this answers
    /// <c>initialize</c> immediately and finishes parsing in the background -
    /// which is what keeps the RTL Hierarchy responsive on a large checkout.
    /// Raising it makes the first tree render complete but delays
    /// <c>initialize</c>; lowering it makes the server start faster.
    /// </para>
    /// </summary>
    public int MaxEagerParseFiles { get; set; } = 200;

    /// <summary>
    /// Render hovers as inline-coloured HTML instead of a fenced code block.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Off by default, and it does not currently colour anything.</b> VS
    /// Code's markdown sanitizer strips <c>style</c> / <c>class</c> even when the
    /// markdown is trusted, so the spans lose their colour and the label renders
    /// as flat text - strictly worse than the fence, which a TextMate grammar
    /// does colour.
    /// </para>
    /// <para>
    /// The form is kept because it is the only shape that could carry the
    /// parser's exact palette (the grammar has to re-derive colours from the
    /// text), so it is the thing to revisit if VS Code ever allows inline
    /// styling in a hover. Its rendering is exercised by tests so the server side
    /// stays correct in the meantime.
    /// </para>
    /// </remarks>
    public bool HoverHtml { get; set; }

    /// <summary>
    /// Name reported in the <c>initialize</c> result's <c>serverInfo</c>. A
    /// wrapper reports its own name so the client log says which binary is
    /// actually answering.
    /// </summary>
    public string ServerName { get; set; } = "SystemVerilogLanguageServer";

    /// <summary>Version reported alongside <see cref="ServerName"/>.</summary>
    public string ServerVersion { get; set; } = "0.1.0";

    /// <summary>
    /// Where diagnostics-style log lines go (the server's stderr). Null sends
    /// them to <see cref="Console.Error"/>; a wrapper can capture them so its
    /// own log stays in one stream.
    /// </summary>
    public Action<string>? Log { get; set; }

    /// <summary>
    /// The host's contribution to the menus, or null when the host adds nothing
    /// (the standalone server). See <see cref="IMenuContribution"/>.
    /// </summary>
    public IMenuContribution? MenuContribution { get; set; }

    /// <summary>
    /// Writes one log line to <see cref="Log"/>, or to stderr when no sink was
    /// configured.
    /// </summary>
    internal void WriteLog(string line)
    {
        Action<string>? sink = Log;
        if (sink != null)
        {
            sink(line);
            return;
        }
        Console.Error.WriteLine(line);
    }
}

/// <summary>
/// The extension point that lets a host add menu rows the server itself does
/// not define, <b>without editing the server</b>.
///
/// <para>
/// <b>Why an interface and not a data file.</b> A row needs two things the
/// catalog cannot express on its own: the label/icon/ordering (plain data,
/// which a settings file can carry) and <b>what running it does</b> (code). The
/// server can answer the first for its own rows; for a host's rows it must ask
/// the host. This interface is that question.
/// </para>
///
/// <para>
/// <b>Fallback is the rule.</b> Both methods return null when the id is not the
/// host's, and the server then runs its own logic. So a host can only ever
/// <i>add</i> behaviour - it can never change what an existing row does, and a
/// server that knows nothing about a wrapper still works.
/// </para>
///
/// <para>
/// The rows themselves are registered into
/// <see cref="HierarchyMenuCatalog"/> / <see cref="ToolMenuCatalog"/> by the
/// host at startup, so <c>rtl/hierarchyMenu</c>, <c>rtl/toolMenu</c> and the
/// generated <c>package.json</c> all see them with no further plumbing.
/// </para>
/// </summary>
public interface IMenuContribution
{
    /// <summary>
    /// Runs a hierarchy-node menu row that the host contributed, or null when
    /// <paramref name="id"/> is not the host's row.
    /// </summary>
    /// <param name="id">The row id the client sent back.</param>
    /// <param name="context">
    /// The node the menu was built for. The host reads it the same way the
    /// server does - it carries the parse result, the instance path and the
    /// paths, so a contributed row can make the same decisions the built-in
    /// rows make.
    /// </param>
    /// <param name="argument">
    /// The value the user typed after a <c>Prompt</c>, or null.
    /// </param>
    NavigateNodeMenuBuilder.InvokeResult? Invoke(
        string id,
        NavigateNodeMenuContext context,
        string? argument);

    /// <summary>
    /// Answers availability for a hierarchy-node menu row the host contributed,
    /// or null when <paramref name="id"/> is not the host's row.
    ///
    /// <para>
    /// This is separate from <see cref="Invoke"/> because the menu is built
    /// before anything runs: a row that cannot work here must be greyed out
    /// (with a reason) rather than fail when clicked.
    /// </para>
    /// </summary>
    string? GetDisabledReason(string id, NavigateNodeMenuContext context);

    /// <summary>
    /// Runs a tool-menu row that the host contributed, or null when
    /// <paramref name="id"/> is not the host's row.
    /// </summary>
    /// <remarks>
    /// A contributed tool is executed by the host, so it can do something the
    /// server cannot (start a process, open a dialog). The server only reports
    /// the row and asks whether it applies.
    /// </remarks>
    ToolMenuContributionResult? InvokeTool(
        string id,
        SystemVerilogCore.Documents.IVerilogSourceFile file,
        int index,
        int selectionStart,
        int selectionEnd);

    /// <summary>
    /// Answers availability for a tool-menu row the host contributed, or null
    /// when <paramref name="id"/> is not the host's row.
    /// </summary>
    string? GetToolDisabledReason(
        string id,
        SystemVerilogCore.Documents.IVerilogSourceFile file,
        int index,
        int selectionStart,
        int selectionEnd);

    /// <summary>
    /// Builds a snippet the server does not define, or null when
    /// <paramref name="name"/> is not the host's snippet.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is how a host adds a snippet of its own: the server's
    /// <c>rtl/snippet</c> asks here only after its built-in switch, so a host can
    /// add a name but never redefine one of the editor's tools (the same rule
    /// <see cref="Invoke"/> follows for menu rows).
    /// </para>
    /// <para>
    /// A default implementation returning null keeps every existing
    /// <see cref="IMenuContribution"/> implementation source-compatible, so a
    /// host that adds no snippet needs no change.
    /// </para>
    /// </remarks>
    SystemVerilogCore.Snippets.SnippetProvider.SnippetResult? BuildSnippet(
        SystemVerilogCore.Documents.IVerilogSourceFile file,
        SystemVerilogCore.Verilog.ParsedDocument parsedDocument,
        int index,
        string name,
        string? argument,
        int selectionStart,
        int selectionEnd)
        => null;
}

/// <summary>
/// What a host's tool row produced: text to show, or a message saying why it
/// could not run.
/// </summary>
public sealed class ToolMenuContributionResult
{
    /// <summary>Body text to display (may be multi-line).</summary>
    public string? Text { get; init; }

    /// <summary>Why the tool could not run.</summary>
    public string? Message { get; init; }
}
