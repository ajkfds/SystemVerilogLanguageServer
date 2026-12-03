using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using SystemVerilogCore;
using SystemVerilogCore.AutoConnect;
using SystemVerilogCore.Documents;
using SystemVerilogCore.Diagnostics;
using SystemVerilogCore.Ui;

namespace SystemVerilogLanguageServer.Server;

/// <summary>
/// <c>rtl/ui/open</c> / <c>rtl/ui/event</c> / <c>rtl/ui/close</c> — server
/// described forms.
///
/// <para>
/// The auto-connect form used to be written twice: an Avalonia window in the
/// editor and a DOM builder plus a state machine in the VS Code webview. Both
/// re-derived the same rules ("is this row kept?", "what does accept mean?"),
/// which is exactly the duplication
/// <c>memory/vscode_extension_architecture.md</c> forbids. This handler lets the
/// server own the form: the client receives a <see cref="UiNode"/> tree, renders
/// it with a fixed vocabulary, and sends interactions back as
/// <see cref="UiEvent"/>s.
/// </para>
///
/// <para>
/// These are non-standard requests (vendor prefix <c>rtl/</c>), added next to
/// the existing <c>rtl/hierarchy</c> / <c>rtl/reparse</c> / <c>rtl/theme</c>
/// extensions. The standard LSP surface is untouched.
/// </para>
/// </summary>
public sealed partial class LspHandler
{
    /// <summary>
    /// Open forms, keyed by panel id. A controller holds the form's state (the
    /// selection, the pending choices), so the handler stays a thin dispatcher.
    /// </summary>
    private readonly Dictionary<string, UiSession> _uiSessions = new(StringComparer.Ordinal);

    /// <summary>One open form.</summary>
    private sealed class UiSession
    {
        public UiSession(string panelId, IUiController controller)
        {
            PanelId = panelId;
            Controller = controller;
        }

        public string PanelId { get; }

        public IUiController Controller { get; set; }
    }

    /// <summary>
    /// Opens a form. Params:
    /// <c>{ "kind": "autoConnect" | "messages", "textDocument": { "uri": ... },
    /// "position": { line, character }, "scope": "active" | "workspace" }</c>.
    /// </summary>
    private object? HandleUiOpen(JsonElement parameters, CancellationToken cancellationToken)
    {
        string kind = parameters.TryGetProperty("kind", out JsonElement kindProp)
            && kindProp.ValueKind == JsonValueKind.String
            ? kindProp.GetString() ?? string.Empty
            : string.Empty;

        switch (kind)
        {
            case "autoConnect":
                return OpenAutoConnect(parameters);
            case "messages":
                return OpenMessages(parameters);
            default:
                return new UiOpenResultDto
                {
                    Message = string.IsNullOrEmpty(kind)
                        ? "no form kind given"
                        : "unknown form kind: " + kind,
                };
        }
    }

    private object? OpenAutoConnect(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("textDocument", out JsonElement td)
            || !td.TryGetProperty("uri", out JsonElement uriProp))
        {
            return new UiOpenResultDto { Message = "no document given" };
        }
        string uri = NormalizeUri(uriProp.GetString() ?? string.Empty);

        InMemoryProject project = GetOrCreateProjectForUri(uri);
        InMemoryFile? file = TryLoadFileFromDisk(project, uri);
        if (file == null)
        {
            return new UiOpenResultDto { Message = "the file is not known to the server" };
        }

        int index = ResolveIndex(file, parameters, "position");
        int anchor = index;

        // The form is rebuilt on every event, so it must re-resolve the
        // instantiation each time: the user can edit the document while the
        // panel is open, and a stale offset must not rewrite a different
        // instantiation.
        AutoConnectFormController controller = new(
            parsedDocument: file.ParsedDocument!,
            index: index,
            resolveIndex: () =>
            {
                InMemoryFile? current = project.FindFile(uri) as InMemoryFile;
                SystemVerilogCore.Verilog.ParsedDocument? parsed = current?.ParsedDocument;
                if (parsed == null) return -1;
                if (!AutoConnectBuilder.TryGetInstantiationRange(parsed, anchor, out _, out _)) return -1;
                return anchor;
            },
            getIndent: _ => GetLineIndent(file, anchor));

        string panelId = "autoConnect:" + Guid.NewGuid().ToString("N");
        _uiSessions[panelId] = new UiSession(panelId, controller);

        return new UiOpenResultDto
        {
            PanelId = panelId,
            Title = Title(controller.ModuleName, controller.InstanceName, "Auto Connect"),
            Tree = controller.Build(),
            Message = controller.Message,
        };
    }

    /// <summary>
    /// Opens the Messages pane. The entries come from the server's own
    /// diagnostics, so the pane shows exactly what the editor marks and what
    /// <c>publishDiagnostics</c> sent: one source, several renderers.
    /// </summary>
    private object? OpenMessages(JsonElement parameters)
    {
        string? activeUri = parameters.TryGetProperty("textDocument", out JsonElement td)
            && td.TryGetProperty("uri", out JsonElement uriProp)
            && uriProp.ValueKind == JsonValueKind.String
            ? NormalizeUri(uriProp.GetString() ?? string.Empty)
            : null;

        string scope = StringOrNull(parameters, "scope") ?? "active";

        MessageListController controller = new(
            requestedScope => CollectMessageEntries(activeUri, requestedScope),
            scope);

        string panelId = "messages:" + Guid.NewGuid().ToString("N");
        _uiSessions[panelId] = new UiSession(panelId, controller);

        return new UiOpenResultDto
        {
            PanelId = panelId,
            Title = "Messages",
            Tree = controller.Build(),
        };
    }

    /// <summary>
    /// Gathers the diagnostics for the requested scope. Ordering and
    /// presentation belong to the controller; this only answers "which
    /// messages".
    /// </summary>
    private List<MessageListController.MessageListEntry> CollectMessageEntries(string? activeUri, string scope)
    {
        List<MessageListController.MessageListEntry> entries = new();

        foreach (InMemoryProject project in _core.Projects)
        {
            foreach (InMemoryFile file in project.Files)
            {
                if (scope == "active")
                {
                    if (activeUri == null) continue;
                    if (!string.Equals(file.Id, activeUri, StringComparison.Ordinal)) continue;
                }

                ISystemVerilogCodeDocument doc = file.CodeDocument;
                foreach (ISystemVerilogDiagnostic diagnostic in file.Diagnostics)
                {
                    int line = doc.GetLineAt(diagnostic.Range.StartIndex);
                    int character = diagnostic.Range.StartIndex - doc.GetLineStartIndex(line);

                    entries.Add(new MessageListController.MessageListEntry
                    {
                        Uri = file.Id,
                        FileName = Path.GetFileName(file.Id),
                        Line = line,
                        Character = character,
                        Severity = SeverityName(diagnostic.Severity),
                        Message = diagnostic.Message,
                        Code = diagnostic.Code,
                    });
                }
            }
        }

        return entries;
    }

    private static string SeverityName(SystemVerilogSeverity severity) => severity switch
    {
        SystemVerilogSeverity.Error => "error",
        SystemVerilogSeverity.Warning => "warning",
        SystemVerilogSeverity.Information => "info",
        SystemVerilogSeverity.Hint => "hint",
        _ => "info",
    };

    /// <summary>
    /// Handles one interaction with an open form. Params:
    /// <c>{ "panelId": ..., "nodeId": ..., "kind": "click" | "key" | "close",
    /// "key": "ArrowDown", "value": ... }</c>.
    /// </summary>
    private object? HandleUiEvent(JsonElement parameters, CancellationToken cancellationToken)
    {
        string panelId = parameters.TryGetProperty("panelId", out JsonElement panelProp)
            && panelProp.ValueKind == JsonValueKind.String
            ? panelProp.GetString() ?? string.Empty
            : string.Empty;

        if (!_uiSessions.TryGetValue(panelId, out UiSession? session))
        {
            // The panel outlived the session (server restart, or a second window
            // reusing the id). Tell the client to close it rather than leaving a
            // dead form on screen.
            UiEventResultDto stale = new();
            stale.HostActions.Add(new HostAction { Kind = "closePanel" });
            stale.HostActions.Add(new HostAction
            {
                Kind = "showMessage",
                Message = "the form is no longer valid; reopen it",
                Severity = "warning",
            });
            return stale;
        }

        UiEvent uiEvent = new()
        {
            PanelId = panelId,
            NodeId = StringOrNull(parameters, "nodeId"),
            Kind = StringOrNull(parameters, "kind") ?? "click",
            Key = StringOrNull(parameters, "key"),
            Value = StringOrNull(parameters, "value"),
        };

        UiActionResult result = session.Controller.Handle(uiEvent);

        // A closed panel is dropped so its state cannot be reached again.
        if (HasAction(result, "closePanel")) _uiSessions.Remove(panelId);

        return new UiEventResultDto
        {
            Tree = result.Tree,
            HostActions = result.HostActions,
        };
    }

    /// <summary>
    /// Drops an open form (the client disposed the panel). Params:
    /// <c>{ "panelId": ... }</c>.
    /// </summary>
    private object? HandleUiClose(JsonElement parameters, CancellationToken cancellationToken)
    {
        string panelId = parameters.TryGetProperty("panelId", out JsonElement panelProp)
            && panelProp.ValueKind == JsonValueKind.String
            ? panelProp.GetString() ?? string.Empty
            : string.Empty;
        if (!string.IsNullOrEmpty(panelId)) _uiSessions.Remove(panelId);
        return new { closed = true };
    }

    // ------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------

    private static bool HasAction(UiActionResult result, string kind)
    {
        foreach (HostAction action in result.HostActions)
        {
            if (string.Equals(action.Kind, kind, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static string? StringOrNull(JsonElement parameters, string property)
    {
        if (!parameters.TryGetProperty(property, out JsonElement element)) return null;
        return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    }

    private static string Title(string moduleName, string instanceName, string fallback)
    {
        string text = (moduleName + " " + instanceName).Trim();
        return text.Length == 0 ? fallback : fallback + ": " + text;
    }
}

// ---------------------- DTOs ----------------------

/// <summary>The result of <c>rtl/ui/open</c>.</summary>
public sealed class UiOpenResultDto
{
    [JsonPropertyName("panelId")] public string? PanelId { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("tree")] public UiNode? Tree { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
}

/// <summary>The result of <c>rtl/ui/event</c>.</summary>
public sealed class UiEventResultDto
{
    [JsonPropertyName("tree")] public UiNode? Tree { get; set; }

    [JsonPropertyName("hostActions")]
    public List<HostAction> HostActions { get; set; } = new();
}
