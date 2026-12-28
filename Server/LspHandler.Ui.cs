using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using SystemVerilogCore;
using SystemVerilogCore.Snippets.AutoConnect;
using SystemVerilogCore.Diagnostics;
using SystemVerilogCore.Documents;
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
        public UiSession(string panelId, IUiController controller, InMemoryFile? file = null)
        {
            PanelId = panelId;
            Controller = controller;
            File = file;
        }

        public string PanelId { get; }

        public IUiController Controller { get; set; }

        /// <summary>
        /// The file the form edits. Needed to turn the controller's document
        /// offsets into LSP line/character ranges: the controller is UI free and
        /// only knows offsets, the client only knows positions.
        /// </summary>
        public InMemoryFile? File { get; }

        /// <summary>
        /// Serialises this form's events so they are applied in arrival order.
        /// </summary>
        /// <remarks>
        /// <b>Per session, not global.</b> The controller keeps state that an
        /// event mutates (the caret, the pending input, the selection), so two
        /// events of the same form must not be dispatched concurrently - and
        /// requests are handled concurrently, so without this the earlier event
        /// can be applied last and rewind the state. Two OPEN forms are
        /// independent, so a global lock would only make one form's slow handler
        /// delay another's.
        /// </remarks>
        public object EventLock { get; } = new();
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

        // The built-in forms come first, so a host can never shadow one (the same
        // rule IMenuContribution follows for menu rows). Only a name none of them
        // claims reaches the host's factory.
        object? result = kind switch
        {
            "autoConnect" => OpenAutoConnect(parameters),
            "messages" => OpenMessages(parameters),
            "snippetForm" => OpenSnippetForm(parameters),
            SystemVerilogCore.Menus.NodePropertyFormBuilder.FormKind =>
                OpenNodeProperty(parameters),
            _ => OpenContributedForm(kind, parameters),
        };

        // The palette a coloured run needs, attached ONCE here rather than in
        // every Open* method: a form is a tree of UiText nodes and any of them
        // may carry a Tone, so the table is a property of the response, not of
        // one form kind. The webview bakes it into the page while painting.
        if (result is UiOpenResultDto dto)
        {
            dto.Tones = BuildToneTable();
        }
        return result;
    }

    /// <summary>
    /// Opens a form the HOST defines, through
    /// <see cref="LspServerOptions.FormFactory"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Same session, same event path, same close handling.</b> The controller
    /// the host returns is registered exactly like the server's own, so
    /// <c>rtl/ui/event</c> and <c>rtl/ui/close</c> need no knowledge of it. That
    /// is why the factory returns an <see cref="SystemVerilogCore.Ui.IUiController"/>
    /// and not a tree: the host owns the interaction model, the server owns the
    /// plumbing.
    /// </para>
    /// <para>
    /// <b>No document is required.</b> A settings form opens on a folder or a
    /// project root, where there is nothing to parse - see
    /// <see cref="UiFormRequest"/> for what is passed instead.
    /// </para>
    /// </remarks>
    private object? OpenContributedForm(string kind, JsonElement parameters)
    {
        Func<UiFormRequest, SystemVerilogCore.Ui.IUiController?>? factory = Options.FormFactory;
        if (factory == null)
        {
            return new UiOpenResultDto
            {
                Message = string.IsNullOrEmpty(kind)
                    ? "no form kind given"
                    : "unknown form kind: " + kind,
            };
        }

        UiFormRequest request = BuildFormRequest(kind, parameters);

        SystemVerilogCore.Ui.IUiController? controller;
        try
        {
            controller = factory(request);
        }
        catch (Exception ex)
        {
            // A host's factory must not be able to take the server down: the
            // client shows the reason and the session stays usable.
            Options.WriteLog($"rtl/ui/open: form '{kind}' failed: {ex.Message}");
            return new UiOpenResultDto { Message = "the form could not be built: " + ex.Message };
        }

        if (controller == null)
        {
            // Not the host's form either: report it rather than opening an empty
            // panel the user cannot act on.
            return new UiOpenResultDto
            {
                Message = string.IsNullOrEmpty(kind)
                    ? "no form kind given"
                    : "unknown form kind: " + kind,
            };
        }

        string panelId = kind + ":" + Guid.NewGuid().ToString("N");
        // No file: a contributed form is not tied to a document, so host actions
        // that need document offsets are its own business (it reports them as
        // line/character, or asks for nothing).
        _uiSessions[panelId] = new UiSession(panelId, controller);

        return new UiOpenResultDto
        {
            PanelId = panelId,
            Title = StringOrNull(parameters, "title") ?? kind,
            Tree = controller.Build(),
        };
    }

    /// <summary>
    /// Turns the request parameters into the public <see cref="UiFormRequest"/> a
    /// host factory receives.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why the server builds it.</b> Resolving a node's file, its directory and
    /// its project root is the server's job (it owns the projects and the path
    /// rules). A host that re-derived them would be a second implementation of
    /// <c>ResolveMenuDirPath</c> and of the workspace-root lookup, and the two
    /// would disagree the first time a multi-root workspace was opened.
    /// </para>
    /// <para>
    /// Nothing here is required: a form opened from a command palette entry has
    /// no node, and every location comes back null. The host decides what it can
    /// do with that.
    /// </para>
    /// </remarks>
    private UiFormRequest BuildFormRequest(string kind, JsonElement parameters)
    {
        string? nodeKind = StringOrNull(parameters, "nodeKind");
        string? fsPath = StringOrNull(parameters, "fsPath");
        string? relativePath = StringOrNull(parameters, "relativePath");

        // The file the node opens (the instantiated module's own source for an
        // instance), resolved through the same helper the node menu uses, so a
        // form and a menu row can never describe a different file.
        SystemVerilogCore.Documents.IVerilogSourceFile? file = null;
        string? uri = StringOrNull(parameters, "uri");
        if (!string.IsNullOrEmpty(uri))
        {
            string normalized = NormalizeUri(uri);
            InMemoryProject project = GetOrCreateProjectForUri(normalized);
            file = TryLoadFileFromDisk(project, normalized);
        }

        // A folder node acts on ITSELF; a file / instance acts on its directory.
        // That is the same rule the node menu's Add rows use, so a form's "where"
        // matches what the user right-clicked.
        string? directoryPath = ResolveMenuDirPath(nodeKind, fsPath);

        // The workspace folder the target belongs to: the place a project-wide
        // setting lives. Derived from the resolved path, so a form does not have
        // to guess which root it is in - and the LONGEST matching root wins, which
        // is what makes a nested folder attribute to the more specific project.
        string? projectRoot = null;
        string? anchor = directoryPath ?? fsPath;
        if (!string.IsNullOrEmpty(anchor))
        {
            projectRoot = _core.FindProjectForPath(anchor)?.RootPath;
        }

        return new UiFormRequest
        {
            FormName = kind,
            NodeKind = nodeKind,
            NodeLabel = StringOrNull(parameters, "label"),
            File = file,
            DirectoryPath = directoryPath,
            ProjectRoot = projectRoot,
            RelativePath = relativePath,
            FsPath = fsPath,
            InstancePath = StringOrNull(parameters, "instancePath"),
            Arguments = ReadArguments(parameters),
        };
    }

    /// <summary>
    /// Reads the free-form <c>arguments</c> object a client may send with a form
    /// request.
    /// </summary>
    /// <remarks>
    /// Only string values are carried: a form argument is a name or a path, and
    /// anything else would have to be serialised anyway. A non-string value is
    /// skipped rather than stringified, so a client bug does not silently become
    /// the literal text <c>"True"</c> in a form field.
    /// </remarks>
    private static Dictionary<string, string> ReadArguments(JsonElement parameters)
    {
        Dictionary<string, string> arguments = new(StringComparer.Ordinal);
        if (!parameters.TryGetProperty("arguments", out JsonElement element)) return arguments;
        if (element.ValueKind != JsonValueKind.Object) return arguments;

        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String) continue;
            arguments[property.Name] = property.Value.GetString() ?? string.Empty;
        }
        return arguments;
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
            });

        string panelId = "autoConnect:" + Guid.NewGuid().ToString("N");
        _uiSessions[panelId] = new UiSession(panelId, controller, file);

        return new UiOpenResultDto
        {
            PanelId = panelId,
            Title = Title(controller.ModuleName, controller.InstanceName, "Auto Connect"),
            Tree = controller.Build(),
            Message = controller.Message,
        };
    }

    /// <summary>
    /// Opens a snippet's row form (currently "Fill Port Connections").
    ///
    /// <para>
    /// Params: <c>{ "kind": "snippetForm", "snippet": "portConnectionCreate",
    /// "textDocument": { "uri": ... }, "position": { line, character } }</c>.
    /// </para>
    ///
    /// <para>
    /// The form is described by <c>SnippetFormBuilder</c> in the UI-free core, so
    /// the desktop editor and this host offer the same rows from one
    /// implementation. Nothing about the interaction is decided here: the generic
    /// <c>UiSelectionFormController</c> owns the keyboard model, exactly as it
    /// does for auto-connect.
    /// </para>
    /// </summary>
    private object? OpenSnippetForm(JsonElement parameters)
    {
        string snippet = StringOrNull(parameters, "snippet") ?? string.Empty;
        if (string.IsNullOrEmpty(snippet))
        {
            return new UiOpenResultDto { Message = "no snippet given" };
        }

        if (!SystemVerilogCore.Snippets.SnippetFormBuilder.HasForm(snippet))
        {
            return new UiOpenResultDto { Message = "this snippet has no form: " + snippet };
        }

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

        SystemVerilogCore.Verilog.ParsedDocument? parsed = file.ParsedDocument;
        if (parsed?.Root == null)
        {
            return new UiOpenResultDto { Message = "the file has not been parsed yet" };
        }

        SystemVerilogCore.Ui.UiSelectionForm? form =
            SystemVerilogCore.Snippets.SnippetFormBuilder.Describe(parsed, anchor, snippet);
        if (form == null)
        {
            return new UiOpenResultDto { Message = "the form could not be built" };
        }

        // The document can be edited while the panel is open, so the target is
        // re-resolved on every apply: an offset that no longer lands on the same
        // instantiation must not rewrite a different one.
        SystemVerilogCore.Ui.UiSelectionFormController controller = new(
            form,
            () =>
            {
                InMemoryFile? current = project.FindFile(uri) as InMemoryFile;
                SystemVerilogCore.Verilog.ParsedDocument? reparsed = current?.ParsedDocument;
                if (reparsed == null) return -1;
                if (!SystemVerilogCore.Snippets.SnippetBuilder.HasModuleInstantiationAt(reparsed, anchor)) return -1;
                return anchor;
            });

        string panelId = "snippetForm:" + Guid.NewGuid().ToString("N");
        _uiSessions[panelId] = new UiSession(panelId, controller, file);

        return new UiOpenResultDto
        {
            PanelId = panelId,
            Title = form.Title.Length == 0 ? "Snippet Form" : "Snippet Form: " + form.Title,
            Tree = controller.Build(),
            Message = form.EmptyMessage,
        };
    }

    /// <summary>
    /// Opens the <b>Property</b> form for a hierarchy node.
    ///
    /// <para>
    /// Params: <c>{ "kind": "nodeProperty", "nodeKind": "file" | "instance" | ...,
    /// "uri": ..., "label": ..., "instancePath": ..., "relativePath": ...,
    /// "fsPath": ... }</c> - the same node description the node menu itself was
    /// built from, so the form describes exactly the node the user right-clicked.
    /// </para>
    ///
    /// <para>
    /// <b>Same mechanism as auto-connect.</b> The rows come from
    /// <see cref="SystemVerilogCore.Menus.NodePropertyFormBuilder"/> (UI free), the
    /// keyboard model and the wire shape come from
    /// <see cref="UiSelectionFormController"/>, and the client renders the tree it
    /// already knows how to render. Nothing about the interaction is decided here.
    /// </para>
    /// </summary>
    private object? OpenNodeProperty(JsonElement parameters)
    {
        SystemVerilogCore.Menus.NavigateNodeMenuContext context =
            BuildNodeMenuContext(parameters);
        if (context.Kind == SystemVerilogCore.Menus.HierarchyMenuCatalog.AppliesTo.None)
        {
            return new UiOpenResultDto { Message = "no node kind given" };
        }

        SystemVerilogCore.Ui.UiSelectionForm form =
            SystemVerilogCore.Menus.NodePropertyFormBuilder.Describe(
                context, context.SimulationSetupText?.Invoke(context));

        SystemVerilogCore.Ui.UiSelectionFormController controller = new(form);

        string panelId = "nodeProperty:" + Guid.NewGuid().ToString("N");
        _uiSessions[panelId] = new UiSession(panelId, controller);

        return new UiOpenResultDto
        {
            PanelId = panelId,
            Title = form.Title,
            Tree = controller.Build(),
            Message = form.EmptyMessage,
        };
    }

    /// <summary>
    /// Builds the node description both the node menu and the property form are
    /// made from, so the two can never describe a different node.
    /// </summary>
    /// <remarks>
    /// The file is resolved through the same <c>uri</c> the menu uses (the file the
    /// node opens), which is what lets the form report the parse facts without the
    /// client having to send them.
    /// </remarks>
    private SystemVerilogCore.Menus.NavigateNodeMenuContext BuildNodeMenuContext(
        JsonElement parameters)
    {
        string? kind = StringOrNull(parameters, "nodeKind") ?? StringOrNull(parameters, "kind");
        string? fsPath = StringOrNull(parameters, "fsPath");
        string? relativePath = StringOrNull(parameters, "relativePath");

        return new SystemVerilogCore.Menus.NavigateNodeMenuContext
        {
            Kind = SystemVerilogCore.Menus.NavigateNodeMenuContext.KindFromName(kind),
            File = ResolveHierarchyMenuFile(parameters),
            NodeLabel = StringOrNull(parameters, "label"),
            InstancePath = StringOrNull(parameters, "instancePath"),
            WorkspaceRelativePath = relativePath,
            FsPath = fsPath,
            DirPath = ResolveMenuDirPath(kind, fsPath),
            SimulationSetupText = BuildSimulationSetupText,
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

        // <b>The "active" scope answers from ONE file.</b> It used to walk every
        // project's every file and skip the ones that did not match, which is a
        // full table scan per keystroke-driven refresh for a question about a
        // single document. The URI is the document's identity, so the lookup is
        // a dictionary hit.
        if (scope == "active")
        {
            if (activeUri == null) return entries;

            InMemoryFile? only = _core.FindFileByUri(activeUri);
            if (only == null) return entries;

            AppendMessageEntries(only, entries);
            return entries;
        }

        foreach (InMemoryProject project in _core.Projects)
        {
            foreach (InMemoryFile file in project.Files)
            {
                AppendMessageEntries(file, entries);
            }
        }

        return entries;
    }

    /// <summary>
    /// Appends one file's diagnostics as message rows.
    /// </summary>
    /// <remarks>
    /// Shared by both scopes so the two cannot produce differently shaped rows -
    /// the pane lists "the current file" and "the whole workspace" from the same
    /// data, and a difference in one would look like a bug in the other.
    /// </remarks>
    private static void AppendMessageEntries(
        InMemoryFile file, List<MessageListController.MessageListEntry> entries)
    {
        SystemVerilogCore.Documents.EditableTextDocument doc = file.CodeDocument;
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
            });
        }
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
            stale.HostActions.Add(new UiWireAction { Kind = "closePanel" });
            stale.HostActions.Add(new UiWireAction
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

        // <b>Events of ONE form are handled in arrival order.</b>
        //
        // Requests run concurrently (see LspServerHost), so two events of the
        // same form - a keystroke and the click that followed it - could be
        // dispatched in either order. The controller keeps state (the caret, the
        // pending input, the selection), so the EARLIER event applied last
        // rewinds it: the reported "typing fast makes the form jump back". The
        // per-session lock serialises one form's events and leaves other forms
        // and every other request running in parallel.
        //
        // It is per SESSION, not global: two open forms are independent, and a
        // global lock would make one form's slow handler delay another's.
        UiActionResult result;
        lock (session.EventLock)
        {
            result = session.Controller.Handle(uiEvent);
        }

        // A closed panel is dropped so its state cannot be reached again.
        if (HasAction(result, "closePanel")) _uiSessions.Remove(panelId);

        return new UiEventResultDto
        {
            Tree = result.Tree,
            HostActions = ToWireActions(result.HostActions, session.File),
            Tones = BuildToneTable(),
        };
    }

    /// <summary>
    /// Converts the controller's host actions into the wire form the client
    /// applies.
    ///
    /// <para>
    /// The controller is UI free, so an edit is a document offset pair
    /// (<c>start</c> / <c>end</c>). The client applies edits through
    /// <c>vscode.WorkspaceEdit</c>, which needs line/character positions. Passing
    /// the offsets straight through left <c>edit.range</c> undefined, so the
    /// replacement landed on an empty range at the top of the file and nothing
    /// visible changed - the form looked like it ignored "accept".
    /// </para>
    /// </summary>
    private static List<UiWireAction> ToWireActions(IReadOnlyList<HostAction> actions, InMemoryFile? file)
    {
        List<UiWireAction> wire = new(actions.Count);
        foreach (HostAction action in actions)
        {
            UiWireAction converted = new()
            {
                Kind = action.Kind,
                Message = action.Message,
                Severity = action.Severity,
                Uri = action.Uri,
                Line = action.Line,
                Character = action.Character,
                Length = action.Length,
            };

            if (action.Kind == "applyTextEdits" && action.Edits != null && file != null)
            {
                foreach (HostTextEdit edit in action.Edits)
                {
                    converted.Edits ??= new List<TextEdit>();
                    converted.Edits.Add(new TextEdit
                    {
                        Range = ToLspRange(file, new SystemVerilogRange(edit.Start, edit.End - edit.Start)),
                        NewText = edit.NewText,
                    });
                }
            }

            // A hierarchy selection is addressed by (base file, instance path
            // chain) - the tree's own scheme - so it is passed through as-is.
            // The server never sends a node index: a sibling inserted between
            // two requests would point at a different node.
            if (action.Kind == "selectHierarchyNode")
            {
                converted.InstancePathSegments = action.InstancePathSegments;
            }

            wire.Add(converted);
        }
        return wire;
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

/// <summary>
/// One block the editor should fold: a line range, 0-based and inclusive.
/// </summary>
/// <remarks>
/// Sent with the <c>rtl/reparse</c> reply. The client folds exactly these and
/// leaves every other fold alone - <b>which</b> block is secondary is parse
/// knowledge, so the server decides it and the host only performs it.
/// </remarks>
public sealed class FoldRangeDto
{
    [JsonPropertyName("startLine")] public int StartLine { get; set; }
    [JsonPropertyName("endLine")] public int EndLine { get; set; }
}

/// <summary>The result of <c>rtl/ui/open</c>.</summary>
public sealed class UiOpenResultDto
{
    [JsonPropertyName("panelId")] public string? PanelId { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("tree")] public UiNode? Tree { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }

    /// <summary>
    /// Tone name → <c>#RRGGBB</c>, for the <see cref="UiText.Tone"/> values in
    /// <see cref="Tree"/>.
    /// </summary>
    /// <remarks>
    /// The webview cannot read <c>editor.semanticTokenColorCustomizations</c>, so
    /// the palette a coloured run needs has to travel with the form. It is baked
    /// into the page at load time (the renderer resolves tones while painting),
    /// so sending it here costs nothing extra - the alternative is a second
    /// request per form for a dozen constant strings.
    /// </remarks>
    [JsonPropertyName("tones")] public Dictionary<string, string> Tones { get; set; } = new();
}

/// <summary>The result of <c>rtl/ui/event</c>.</summary>
public sealed class UiEventResultDto
{
    [JsonPropertyName("tree")] public UiNode? Tree { get; set; }

    /// <summary>
    /// Tone name → <c>#RRGGBB</c>, for the <see cref="UiText.Tone"/> values in
    /// <see cref="Tree"/>.
    /// </summary>
    /// <remarks>
    /// The pane re-renders from this result (the Messages view posts a new tree
    /// to the webview without reloading the page), so the palette has to travel
    /// with every event result too - not only with the initial
    /// <c>rtl/ui/open</c>.
    /// </remarks>
    [JsonPropertyName("tones")] public Dictionary<string, string> Tones { get; set; } = new();

    [JsonPropertyName("hostActions")]
    public List<UiWireAction> HostActions { get; set; } = new();
}

/// <summary>
/// One host action as the client receives it.
///
/// <para>
/// This mirrors <see cref="HostAction"/> but carries LSP <see cref="TextEdit"/>s
/// (line/character ranges) instead of document offsets, because that is what the
/// client can apply. Keeping the two apart is what stops the UI-free contract
/// from depending on LSP types.
/// </para>
/// </summary>
public sealed class UiWireAction
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";

    /// <summary>Edits for <c>applyTextEdits</c>.</summary>
    [JsonPropertyName("edits")] public List<TextEdit>? Edits { get; set; }

    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("severity")] public string? Severity { get; set; }

    /// <summary>Document URI for <c>reveal</c>.</summary>
    [JsonPropertyName("uri")] public string? Uri { get; set; }

    /// <summary>Zero-based line for <c>reveal</c>.</summary>
    [JsonPropertyName("line")] public int? Line { get; set; }

    /// <summary>Zero-based character for <c>reveal</c>.</summary>
    [JsonPropertyName("character")] public int? Character { get; set; }

    /// <summary>
    /// Length in characters of the word to SELECT for <c>reveal</c>, or null / 0
    /// to only place the caret. Sent through from
    /// <see cref="HostAction.Length"/> so the client can select the identifier a
    /// row points at instead of leaving a bare caret in front of it.
    /// </summary>
    [JsonPropertyName("length")] public int? Length { get; set; }

    /// <summary>
    /// Instance path chain for <c>selectHierarchyNode</c>, relative to
    /// <see cref="Uri"/>: the same pair <c>rtl/hierarchy</c> reports as
    /// <c>parentUri</c> / <c>instancePathSegments</c>.
    /// </summary>
    [JsonPropertyName("instancePathSegments")]
    public List<string>? InstancePathSegments { get; set; }
}
