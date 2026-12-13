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
        IReadOnlyList<MessageListEntry> entries = collect(scope) ?? Array.Empty<MessageListEntry>();

        // Errors first, then by file, then by line: the editor's list order.
        List<MessageListEntry> ordered = entries
            .OrderBy(e => SeverityOrder(e.Severity))
            .ThenBy(e => e.FileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Line)
            .ThenBy(e => e.Character)
            .ToList();

        UiStack root = new() { Id = "messages", Gap = 6 };

        root.Children.Add(BuildScopeRow());

        if (ordered.Count == 0)
        {
            root.Children.Add(new UiText
            {
                Id = "empty",
                Text = scope == "active"
                    ? "no messages for the current file"
                    : "no messages in the workspace",
                Kind = UiTextKind.Muted,
            });
            return root;
        }

        root.Children.Add(new UiText
        {
            Id = "counts",
            Text = BuildCounts(ordered),
            Kind = UiTextKind.Muted,
        });

        // The file name is only worth the width when the list spans files.
        bool showFileName = scope != "active";
        UiStack rows = new() { Id = "rows", Gap = 1 };
        for (int i = 0; i < ordered.Count; i++)
        {
            rows.Children.Add(BuildRow(i, ordered[i], showFileName));
        }
        root.Children.Add(rows);
        return root;
    }

    private UiNode BuildScopeRow()
    {
        UiStack row = new() { Id = "scopeRow", Horizontal = true, Gap = 8 };
        row.Children.Add(new UiText
        {
            Id = "scopeLabel",
            Text = "Scope:",
            Kind = UiTextKind.Muted,
        });
        row.Children.Add(new UiButton
        {
            Id = ScopeNodeId + ":active",
            Label = "Current file",
            OnClick = ScopeNodeId + ":active",
            Style = scope == "active" ? UiStyle.Primary : UiStyle.Secondary,
        });
        row.Children.Add(new UiButton
        {
            Id = ScopeNodeId + ":workspace",
            Label = "Whole workspace",
            OnClick = ScopeNodeId + ":workspace",
            Style = scope == "workspace" ? UiStyle.Primary : UiStyle.Secondary,
        });
        return row;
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
    private static UiNode BuildRow(int index, MessageListEntry entry, bool showFileName)
    {
        UiStack row = new()
        {
            Id = RowPrefix + index,
            // A single column: the parts are one line of text, not columns.
            Horizontal = false,
            OnClick = RowPrefix + index,
            Tooltip = entry.Uri,
        };

        // NoWrap, not a wrapping paragraph: the pane scrolls sideways instead.
        // A wrapped message splits mid-word and the next entry's glyph lands
        // somewhere in the middle of it, so the list stops being scannable.
        // It is a flag rather than a Kind so the severity colour survives.
        row.Children.Add(new UiText
        {
            Id = "sev:" + index,
            Text = BuildLine(entry, showFileName),
            Kind = SeverityTextKind(entry.Severity),
            NoWrap = true,
        });
        return row;
    }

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

    private static string BuildCounts(List<MessageListEntry> entries)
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
    public UiActionResult Handle(UiEvent uiEvent)
    {
        if (uiEvent == null) return UiActionResult.WithTree(Build());

        try
        {
            if (uiEvent.Kind == "click" && uiEvent.NodeId != null)
            {
                if (uiEvent.NodeId.StartsWith(ScopeNodeId + ":", StringComparison.Ordinal))
                {
                    scope = NormalizeScope(uiEvent.NodeId.Substring(ScopeNodeId.Length + 1));
                    return UiActionResult.WithTree(Build());
                }

                if (uiEvent.NodeId.StartsWith(RowPrefix, StringComparison.Ordinal)
                    && int.TryParse(uiEvent.NodeId.AsSpan(RowPrefix.Length), out int index))
                {
                    IReadOnlyList<MessageListEntry> ordered = collect(scope) ?? Array.Empty<MessageListEntry>();
                    List<MessageListEntry> sorted = ordered
                        .OrderBy(e => SeverityOrder(e.Severity))
                        .ThenBy(e => e.FileName, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(e => e.Line)
                        .ThenBy(e => e.Character)
                        .ToList();
                    if (index >= 0 && index < sorted.Count)
                    {
                        MessageListEntry entry = sorted[index];
                        // The client opens the file and scrolls to the entry; the
                        // decision of "where" is ours, the call is its.
                        return UiActionResult.WithActions(new HostAction
                        {
                            Kind = "reveal",
                            Uri = entry.Uri,
                            Line = entry.Line,
                            Character = entry.Character,
                        });
                    }
                }
            }
        }
        catch (Exception)
        {
            // A form must never take the server down.
        }

        return UiActionResult.WithTree(Build());
    }
}
