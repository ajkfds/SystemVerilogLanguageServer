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
    /// Whether clicking a hierarchy node also fills in everything BELOW it in
    /// the background (phase 2 of the two-phase walk).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Phase 1 is not optional</b>: it is the level the user clicked, and it
    /// always runs on the request thread so the reply already carries it. This
    /// switch only controls the speculative part - the levels the user has not
    /// asked for yet.
    /// </para>
    /// <para>
    /// Default on, because that is what makes the SECOND click cheap: expanding
    /// a grandchild then costs nothing. Turning it off leaves every level to be
    /// parsed when it is expanded (which still works - it is just slower), and
    /// makes the background work stop competing with the foreground entirely.
    /// </para>
    /// </remarks>
    public bool BackgroundHierarchyWalk { get; set; } = true;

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
    /// Builds a form the server does not define, or null when the form name is
    /// not the host's.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why this exists.</b> <c>rtl/ui/open</c> used to be a fixed switch:
    /// <c>autoConnect</c>, <c>messages</c>, <c>snippetForm</c>,
    /// <c>nodeProperty</c>. Those are the forms the PARSER can describe. A host
    /// that wants to show a form of its own (a settings dialog, a wizard, a
    /// command builder) had no way in - it would have had to patch the server.
    /// </para>
    /// <para>
    /// <b>Fallback is the rule, exactly like <see cref="IMenuContribution"/>.</b>
    /// The hook is asked only after the built-in switch, and it returns null for
    /// a name it does not own. So a host can only ever ADD a form; it can never
    /// shadow <c>autoConnect</c> or any other built-in one.
    /// </para>
    /// <para>
    /// <b>The controller is the host's own <c>IUiController</c>.</b> The server
    /// does not wrap it: it registers it in the open-form session and routes
    /// <c>rtl/ui/event</c> to it exactly as it routes its own controllers, so a
    /// host form gets the same session lifetime, event delivery and close
    /// handling for free. That is the whole point of returning the interface
    /// rather than a tree.
    /// </para>
    /// </remarks>
    public Func<UiFormRequest, SystemVerilogCore.Ui.IUiController?>? FormFactory { get; set; }

    /// <summary>
    /// Analyses the instance hierarchy the host names and reports what it did,
    /// or null when the host does not want the analysis.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why this exists.</b> The built-in "Simulation Setup (files)" row walks
    /// the design down to its leaves before it collects the compile list, because
    /// a node nobody expanded has no parse result and everything below it would
    /// be missing. A host that adds its OWN row (a wrapper's "Run Simulation",
    /// a file-list writer, a lint pass) needs the same thing - and the walk is
    /// the part it cannot do: the rules that make it terminate (path-local cycle
    /// detection, the depth cap, the re-parse flags, the foreground yield) live
    /// in the server, and a second implementation would drift.
    /// </para>
    /// <para>
    /// <b>So the host does not walk.</b> It asks here, and the server runs the
    /// very same walk the standard row runs. That is what keeps the two from
    /// scanning the design twice: there is only one walk, and it is not
    /// reachable from the host any other way.
    /// </para>
    /// <para>
    /// <b>Fallback is the rule</b>, exactly like <see cref="FormFactory"/>: the
    /// hook returns null for a request it does not own, and the server then does
    /// nothing (no row changes behaviour, no walk runs).
    /// </para>
    /// </remarks>
    public Func<
        SystemVerilogCore.Data.HierarchyAnalysisRequest,
        SystemVerilogCore.Data.HierarchyAnalysisResult?>? HierarchyAnalysis { get; set; }

    /// <summary>
    /// Configures a project's parser settings right after they are created, or
    /// null to leave every default in place.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why an <see cref="Action{T1,T2}"/> and not a factory.</b> The settings
    /// type (<c>VerilogProjectSettings</c>) already carries working defaults -
    /// the whole system task / system function catalogue, the standard annotation
    /// words. A factory would let a host replace the object, and a host that
    /// forgot one table would produce a server where <c>$display</c> is "an
    /// unsupported system task" with no indication why. An action can only ADD,
    /// which is the same rule <see cref="IMenuContribution"/> follows.
    /// </para>
    /// <para>
    /// <b>Called once per project, before the first parse.</b> The tables are
    /// read while parsing, so the write must happen before that - and it does,
    /// because this runs inside the settings getter, before the instance is
    /// published.
    /// </para>
    /// <para>
    /// <b>Overriding a standard entry is allowed.</b> A host with its own
    /// simulator may want <c>$display</c> to mean something extra; it may replace
    /// the entry. Keep the standard behaviour by adding new keys only.
    /// </para>
    /// </remarks>
    public Action<
        SystemVerilogCore.Verilog.VerilogProjectSettings,
        SystemVerilogCore.Data.ProjectSettingsContext>? ConfigureProjectSettings { get; set; }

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

/// <summary>
/// The target a host-contributed form was asked to open on.
/// </summary>
/// <remarks>
/// <para>
/// <b>Everything here is a public type, on purpose.</b> The hook exists so a
/// host can build a form without referencing the server's internals, so it
/// cannot hand over <c>InMemoryFile</c> or <c>JsonElement</c>: those are the
/// server's own types, and a host that names them is coupled to this
/// implementation rather than to a contract.
/// </para>
/// <para>
/// <b>A form is not always about a source file.</b> The built-in forms all are -
/// they describe a row of code - but a settings form has to open on a FOLDER (a
/// project root, or the directory a hierarchy node lives in) where there is no
/// document to parse and no caret. <see cref="File"/> is therefore nullable and
/// <see cref="DirectoryPath"/> / <see cref="ProjectRoot"/> carry the location.
/// </para>
/// <para>
/// <b>The three locations answer different questions</b> and a form may need any
/// of them: <see cref="DirectoryPath"/> is "the directory this row acts on" (a
/// folder node IS its own directory, a file node uses its parent), while
/// <see cref="ProjectRoot"/> is the workspace folder the file belongs to - the
/// place a project-wide setting would live.
/// </para>
/// </remarks>
public sealed class UiFormRequest
{
    /// <summary>The form name the client asked for.</summary>
    public string FormName { get; init; } = "";

    /// <summary>
    /// The hierarchy node kind the form was opened on (<c>"file"</c>,
    /// <c>"instance"</c>, <c>"folder"</c>, <c>"project"</c>), or null when the
    /// form was opened without a node (a command).
    /// </summary>
    /// <remarks>
    /// Kept as the wire's own spelling rather than an enum: the host registered
    /// the menu rows that send it, so it already knows these names, and an enum
    /// here would be a second copy of the catalog's vocabulary.
    /// </remarks>
    public string? NodeKind { get; init; }

    /// <summary>The node's display label, or null.</summary>
    public string? NodeLabel { get; init; }

    /// <summary>
    /// The source file the form is about, or null for a folder / project target
    /// or a form opened without a node.
    /// </summary>
    /// <remarks>
    /// A host reads the parse result and the buffer through this contract, which
    /// is the same one the server uses - so a contributed form sees exactly what
    /// a built-in form would, with no host-side copy of the tree.
    /// </remarks>
    public SystemVerilogCore.Documents.IVerilogSourceFile? File { get; init; }

    /// <summary>
    /// The directory the node acts on: a folder node's own path, or the parent
    /// directory of a file / instance. Null when there is no node.
    /// </summary>
    public string? DirectoryPath { get; init; }

    /// <summary>The workspace folder the target belongs to, or null.</summary>
    public string? ProjectRoot { get; init; }

    /// <summary>Workspace-relative path of the node's file, or null.</summary>
    public string? RelativePath { get; init; }

    /// <summary>Absolute path of the node's file, or null.</summary>
    public string? FsPath { get; init; }

    /// <summary>Readable instance path (<c>u_mid.u_leaf</c>), or null.</summary>
    public string? InstancePath { get; init; }

    /// <summary>
    /// Free-form arguments the client sent with the request, so one form name can
    /// serve several entry points without a name per entry point.
    /// </summary>
    /// <remarks>
    /// A settings form wants to know WHICH setting was clicked; a wizard wants to
    /// know which step. Both are data the host defined, so the server passes them
    /// through untouched rather than growing a property per case.
    /// </remarks>
    public IReadOnlyDictionary<string, string> Arguments { get; init; } =
        new Dictionary<string, string>();
}
