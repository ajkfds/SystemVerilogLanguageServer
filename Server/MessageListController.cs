using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SystemVerilogCore.Ui;

namespace SystemVerilogLanguageServer.Server;

/// <summary>
/// The Messages pane (the editor's MessageView equivalent) as a
/// server-described UI.
///
/// <para>
/// The pane lists the parse messages of the current file (or of the whole
/// workspace) with a severity glyph, the line number and the message text, and
/// clicking an entry jumps to it. The data already exists on both sides: the
/// server parses the files, and the client receives the same messages through
/// <c>textDocument/publishDiagnostics</c>.
/// </para>
///
/// <para>
/// <b>Why the server builds the tree.</b> Deciding which severity gets which
/// glyph, how entries are ordered, what "current file" means and which
/// severities are counted are domain decisions. The extension used to hold them
/// in <c>messageView.js</c>, which is exactly the duplication the architecture
/// note forbids. With this controller the webview only paints nodes, and the
/// desktop editor can render the same tree.
/// </para>
/// </summary>
internal sealed class MessageListController : IUiController
{
    /// <summary>Node id of the scope switch (its value carries the new scope).</summary>
    public const string ScopeNodeId = "scope";

    /// <summary>Prefix of a row's node id; the rest is the entry index.</summary>
    public const string RowPrefix = "msg:";

    private readonly Func<string, IReadOnlyList<MessageListEntry>> collect;
    private string scope;

    /// <summary>
    /// The form: built from items once per render, with the scope buttons and the
    /// rows carrying their own handlers.
    /// </summary>
    /// <remarks>
    /// The rows change with the diagnostics and the scope, so the form is rebuilt
    /// per render (see <see cref="BuildForm"/>). That is the point of the item
    /// layer: a row's click handler closes over its OWN entry, so nothing has to
    /// encode an index into an id and parse it back.
    /// </remarks>
    /// <summary>
    /// The form the client is currently showing.
    /// </summary>
    /// <remarks>
    /// Kept between requests so a click is dispatched against the items the user
    /// actually clicked, without collecting the diagnostics a second time just to
    /// find them. <see cref="Build"/> refreshes it; <see cref="Handle"/> reuses it
    /// and then refreshes, which is the same order a real UI framework uses
    /// (dispatch against the live tree, then re-render from the new state).
    /// </remarks>
    private UiForm? rendered;

    private UiForm BuildForm()
    {
        IReadOnlyList<MessageListEntry> ordered = Collect(scope);

        UiForm form = new() { Title = "Messages" };

        UiPanel scopeRow = form.Add(new UiPanel { Id = "scopeRow", Horizontal = true, Gap = 8 });
        scopeRow.Items.Add(new UiLabel { Id = "scopeLabel", Text = "Scope:", Kind = UiTextKind.Muted });
        scopeRow.Items.Add(ScopeButton("active", "Current file"));
        scopeRow.Items.Add(ScopeButton("workspace", "Whole workspace"));

        if (ordered.Count == 0)
        {
            form.Add(new UiLabel
            {
                Id = "empty",
                Text = scope == "active"
                    ? "no messages for the current file"
                    : "no messages in the workspace",
                Kind = UiTextKind.Muted,
            });
            return form;
        }

        form.Add(new UiLabel { Id = "counts", Text = BuildCounts(ordered), Kind = UiTextKind.Muted });

        // The file name is only worth the width when the list spans files.
        bool showFileName = scope != "active";
        UiPanel rows = form.Add(new UiPanel { Id = "rows", Gap = 1 });
        for (int i = 0; i < ordered.Count; i++)
        {
            rows.Items.Add(BuildRow(ordered[i], i, showFileName));
        }
        return form;
    }

    /// <summary>
    /// One scope button. Its handler closes over the scope it switches to, so the
    /// id no longer has to carry the value.
    /// </summary>
    private UiButtonItem ScopeButton(string target, string label)
    {
        UiButtonItem button = new()
        {
            Id = ScopeNodeId + ":" + target,
            Label = label,
            Style = scope == target ? UiStyle.Primary : UiStyle.Secondary,
        };
        button.Clicked = _ => scope = target;
        return button;
    }

    /// <summary>
    /// The entries for <paramref name="scope"/>, in the order the pane lists them:
    /// errors first, then by file, then by line.
    /// </summary>
    private List<MessageListEntry> Collect(string scope)
    {
        IReadOnlyList<MessageListEntry> entries = collect(scope) ?? Array.Empty<MessageListEntry>();
        return entries
            .OrderBy(e => SeverityOrder(e.Severity))
            .ThenBy(e => e.FileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Line)
            .ThenBy(e => e.Character)
            .ToList();
    }

    /// <summary>One entry of the list, already resolved by the host.</summary>
    internal sealed class MessageListEntry
    {
        public string Uri { get; init; } = "";
        public string FileName { get; init; } = "";
        public int Line { get; init; }
        public int Character { get; init; }
        public string Severity { get; init; } = "info";
        public string Message { get; init; } = "";
    }

    /// <param name="collect">
    /// Returns the entries for a scope (<c>"active"</c> or <c>"workspace"</c>).
    /// The host owns the diagnostics, so it supplies them; ordering and
    /// presentation are this controller's.
    /// </param>
    /// <param name="initialScope">Starting scope.</param>
    public MessageListController(
        Func<string, IReadOnlyList<MessageListEntry>> collect,
        string initialScope = "active")
    {
        this.collect = collect ?? throw new ArgumentNullException(nameof(collect));
        scope = NormalizeScope(initialScope);
    }

    /// <summary>The scope currently shown.</summary>
    public string Scope => scope;

    private static string NormalizeScope(string? value)
        => string.Equals(value, "workspace", StringComparison.OrdinalIgnoreCase) ? "workspace" : "active";

    /// <inheritdoc/>
    public UiNode Build()
    {
        rendered = BuildForm();
        return rendered.Build();
    }

    /// <summary>
    /// One message, as a <b>single</b> line of text:
    /// <c>&lt;mark&gt;[&lt;line&gt;] &lt;message&gt;</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The pane used to lay the mark, the location and the text out as three
    /// columns (a horizontal row), which in the narrow Messages sidebar pushed
    /// the message itself out of view and wrapped the location in the middle of
    /// it. One line per message is what the desktop editor's MessageView shows,
    /// and it stays readable at any pane width.
    /// </para>
    /// <para>
    /// The text is <see cref="UiText.NoWrap"/>: the line keeps its full width
    /// and the pane scrolls sideways. Wrapping it instead split a message
    /// mid-word, so the next entry's glyph landed inside the previous message.
    /// </para>
    /// <para>
    /// The line number is bracketed so it is distinguishable from the message
    /// text at a glance; the file name is only added when the pane is showing the
    /// whole workspace (in the "current file" scope every line has the same
    /// file, so repeating it only costs width).
    /// </para>
    /// </remarks>
    private UiItem BuildRow(MessageListEntry entry, int index, bool showFileName)
    {
        // A single column: the parts are one line of text, not columns.
        UiPanel row = new()
        {
            Id = RowPrefix + index,
            Horizontal = false,
            Tooltip = entry.Uri,
        };

        // NoWrap, not a wrapping paragraph: the pane scrolls sideways instead.
        // A wrapped message splits mid-word and the next entry's glyph lands
        // somewhere in the middle of it, so the list stops being scannable.
        // It is a flag rather than a Kind so the severity colour survives.
        row.Items.Add(new UiLabel
        {
            Id = "sev:" + index,
            Text = BuildLine(entry, showFileName),
            Kind = SeverityTextKind(entry.Severity),
            NoWrap = true,
        });

        // The click handler closes over ITS OWN entry, so "which message is this"
        // needs no index in the id and no lookup at click time.
        row.Clicked = _ => LastActions = new HostAction[]
        {
            // The client opens the file and scrolls to the entry; the decision of
            // "where" is ours, the call is its.
            new HostAction
            {
                Kind = "reveal",
                Uri = entry.Uri,
                Line = entry.Line,
                Character = entry.Character,
            },
        };
        return row;
    }

    /// <summary>
    /// Host actions produced by the most recent <see cref="Handle"/>.
    /// </summary>
    /// <remarks>
    /// A form handler cannot return anything (it is an <c>Action</c>), so what it
    /// wants the host to DO is collected here and turned into the result. One
    /// field rather than a queue: a click performs one thing, and <see cref="Handle"/>
    /// clears it before dispatching.
    /// </remarks>
    private HostAction[]? LastActions;

    /// <summary>
    /// The row's text: <c>●[12] message</c>, or
    /// <c>●[top.sv:12] message</c> when the file has to be named.
    /// </summary>
    /// <remarks>
    /// The diagnostic's <c>code</c> (<c>[verilog/floating-input]</c>) is
    /// deliberately not shown: it is a rule id for tooling, and on a narrow pane
    /// it is the longest part of the line while being the least useful to a
    /// reader. The id still travels in <c>publishDiagnostics</c>, so a client
    /// that wants it has it.
    /// </remarks>
    internal static string BuildLine(MessageListEntry entry, bool showFileName)
    {
        string line = (entry.Line + 1).ToString(CultureInfo.InvariantCulture);
        string location = showFileName && entry.FileName.Length > 0
            ? entry.FileName + ":" + line
            : line;

        return SeverityGlyph(entry.Severity) + "[" + location + "] " + entry.Message;
    }

    private static string BuildCounts(IReadOnlyList<MessageListEntry> entries)
    {
        int errors = entries.Count(e => e.Severity == "error");
        int warnings = entries.Count(e => e.Severity == "warning");
        int infos = entries.Count(e => e.Severity == "info");
        int hints = entries.Count(e => e.Severity == "hint");
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0} error(s) · {1} warning(s) · {2} info · {3} hint",
            errors, warnings, infos, hints);
    }

    /// <summary>
    /// Severity glyph. Purely presentational, but kept with the severity itself
    /// so both hosts show the same thing.
    /// </summary>
    public static string SeverityGlyph(string severity) => severity switch
    {
        "error" => "\u25cf",     // filled circle
        "warning" => "\u25b2",   // triangle
        "info" => "\u25a0",      // square
        "hint" => "\u25cb",      // hollow circle
        _ => "\u00b7",
    };

    private static UiTextKind SeverityTextKind(string severity) => severity switch
    {
        "error" => UiTextKind.Error,
        "warning" => UiTextKind.Warning,
        _ => UiTextKind.Muted,
    };

    private static int SeverityOrder(string severity) => severity switch
    {
        "error" => 0,
        "warning" => 1,
        "info" => 2,
        "hint" => 3,
        _ => 4,
    };

    /// <inheritdoc/>
    /// <remarks>
    /// The form owns the routing (which item was clicked, which has the focus), so
    /// this only has to rebuild the items, let the form dispatch, and collect what
    /// the handlers asked the host to do. The id parsing the old version did here -
    /// <c>StartsWith("scope:")</c>, <c>int.TryParse</c> on a row index - is gone:
    /// each handler already closes over the data it needs.
    /// </remarks>
    public UiActionResult Handle(UiEvent uiEvent)
    {
        if (uiEvent == null) return UiActionResult.WithTree(Build());

        LastActions = null;
        try
        {
            // Dispatch against the form the user is looking at (the one the last
            // Build() produced), not a fresh one: building a second form would
            // collect the diagnostics again, and a handler would be looked up in
            // items nobody ever saw.
            rendered ??= BuildForm();
            rendered.Handle(uiEvent);

            // ALWAYS re-render after dispatching, never reuse the tree the form
            // produced: a handler mutates the controller (the scope switch does), so
            // the tree the form built while dispatching describes the state from
            // BEFORE the click. Re-rendering is cheap by design - the wire carries
            // the whole tree anyway.
            UiNode tree = Build();

            if (LastActions is { Length: > 0 } actions)
            {
                UiActionResult result = new() { Tree = tree };
                result.HostActions.AddRange(actions);
                return result;
            }
            return UiActionResult.WithTree(tree);
        }
        catch (Exception)
        {
            // A form must never take the server down.
            return UiActionResult.WithTree(Build());
        }
    }
}
