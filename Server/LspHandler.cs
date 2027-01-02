using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SystemVerilogCore;
using SystemVerilogCore.Documents;
using SystemVerilogCore.Diagnostics;

namespace SystemVerilogLanguageServer.Server;

/// <summary>
/// Dispatcher from LSP <c>method</c> names to handlers. Handlers are
/// synchronous for now; the project-level adapters used by the language
/// server cache everything in memory and the round-trip to the parser
/// (if any) is the responsibility of the adapter, not the dispatcher.
/// </summary>
public sealed partial class LspHandler
{
    private readonly InMemorySystemVerilogCore _core;
    private readonly Dictionary<string, Func<JsonElement, CancellationToken, object?>> _requestHandlers = new();
    private readonly Dictionary<string, Action<JsonElement, CancellationToken>> _notificationHandlers = new();

    /// <summary>
    /// Injected by the host (Program.cs) so the handler can push server-initiated
    /// notifications such as <c>textDocument/publishDiagnostics</c>. Null until
    /// the host wires it; pushing is skipped while null.
    /// </summary>
    public Action<LspMessage>? NotificationSender { get; set; }

    /// <summary>
    /// What the host configured about this session (see
    /// <see cref="LspServerOptions"/>).
    ///
    /// <para>
    /// Settable rather than a constructor argument so the existing
    /// <c>new LspHandler(core)</c> call sites (the tests, the selftest) keep
    /// working and get the defaults - which are the values the server
    /// hard-coded before this property existed.
    /// </para>
    /// </summary>
    public LspServerOptions Options { get; set; } = new LspServerOptions();

    /// <summary>
    /// Workspace root folders reported by the client in <c>initialize</c>
    /// (absolute paths). Files with .sv/.svh/.v/.vh extensions under these
    /// roots are loaded from disk so that cross-file references resolve even
    /// for documents that were never opened in the editor.
    /// </summary>
    private readonly List<string> _workspaceRoots = new();
    private bool _workspaceLoaded;

    /// <summary>
    /// How far the workspace preparation has got, and what a request can wait on.
    /// </summary>
    /// <remarks>
    /// <b>Why the preparation is a state and not just a task.</b> Some requests
    /// are correct with a partial workspace (the tree, hover, tokens - all of
    /// them answer from what is registered and get a push later) and one is not
    /// (the whole-design analysis, where a partial answer is a WRONG answer).
    /// Carrying the state is what lets each of them choose, instead of the
    /// server deciding once for all of them.
    /// </remarks>
    private readonly WorkspacePreparation _preparation = new();

    /// <summary>
    /// The preparation state, for the tests and for
    /// <see cref="WaitForWorkspaceReady"/>.
    /// </summary>
    internal WorkspacePreparationState PreparationState => _preparation.State;

    /// <summary>
    /// Waits until the workspace preparation has settled, or gives up.
    /// </summary>
    /// <returns>
    /// True when it settled; false on timeout or cancellation.
    /// </returns>
    /// <remarks>
    /// <b>Only the whole-design analysis calls this.</b> Everything else answers
    /// from what is registered, which is what keeps a big checkout's first minute
    /// usable instead of blank. A caller that gets false must report the result as
    /// incomplete (<c>HierarchyAnalysisResult.WasCancelled</c>) rather than
    /// pretend it covered the design.
    /// </remarks>
    internal bool WaitForWorkspaceReady(TimeSpan timeout, CancellationToken cancellationToken)
        => _preparation.WaitForSettled(timeout, cancellationToken);

    /// <summary>
    /// Pushes the preparation state to the client, so "the tree is still filling
    /// in" is visible instead of looking like a broken session.
    /// </summary>
    /// <remarks>
    /// A vendor notification like <c>rtl/log</c>, and deliberately optional for
    /// the client: a client that ignores it behaves exactly as before (it redraws
    /// on <c>rtl/hierarchyInvalidated</c>, which is pushed at every transition
    /// that changes what the tree shows).
    /// </remarks>
    private void PushWorkspaceState()
    {
        Action<LspMessage>? sender = NotificationSender;
        if (sender == null) return;

        try
        {
            sender(new LspMessage
            {
                Method = "rtl/workspaceState",
                Params = new WorkspaceStateNotification
                {
                    State = DescribePreparationState(_preparation.State),
                    Files = _preparation.FileCount,
                    Indexed = _preparation.IndexedCount,
                    Parsed = _preparation.ParsedCount,
                },
            });
        }
        catch (Exception ex)
        {
            // A push failure must not stop the preparation: the state is also
            // readable through the hierarchy's own invalidations.
            Console.Error.WriteLine($"rtl/workspaceState push failed: {ex.Message}");
        }
    }

    /// <summary>The wire spelling of a preparation state.</summary>
    private static string DescribePreparationState(WorkspacePreparationState state) => state switch
    {
        WorkspacePreparationState.Scanning => "scanning",
        WorkspacePreparationState.Indexing => "indexing",
        WorkspacePreparationState.Parsing => "parsing",
        WorkspacePreparationState.Ready => "ready",
        WorkspacePreparationState.Failed => "failed",
        _ => "notStarted",
    };

    /// <summary>
    /// URIs the client currently has open (didOpen .. didClose). Used by the
    /// workspace rescan so a file that is being edited is never dropped from
    /// the project just because it disappeared from disk temporarily.
    /// </summary>
    /// <remarks>
    /// <b>Always touched under <see cref="_openUrisLock"/>, together with the
    /// project registration it decides.</b> See
    /// <see cref="WithOpenUriRegistration"/> for why the two must be one
    /// operation.
    /// </remarks>
    private readonly HashSet<string> _openUris = new();

    /// <summary>
    /// Guards <see cref="_openUris"/> AND the project registration that the
    /// open / not-open answer decides.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The race this closes.</b> The scan runs on its own thread while the
    /// client keeps sending <c>didOpen</c>, so this interleaving was possible:
    /// </para>
    /// <list type="number">
    /// <item>the scan checks "is this URI open?" - no;</item>
    /// <item><c>didOpen</c> registers the user's (possibly unsaved) buffer;</item>
    /// <item>the scan registers the text it read from DISK over it.</item>
    /// </list>
    /// <para>
    /// The buffer then held the on-disk text, and because a buffer is only
    /// re-read from disk on <c>didClose</c>, the user's own text was gone - the
    /// reported "editing while the server is still initialising loses the
    /// edit". Re-checking just before the read (what this used to do) narrows
    /// the window but does not close it: the check and the registration were
    /// still two separate steps.
    /// </para>
    /// <para>
    /// <b>The lock decides the order, so the buffer always wins.</b> Whoever
    /// takes it first registers first; the other then sees the result. A
    /// <c>didOpen</c> that arrives before the scan's critical section makes the
    /// scan skip the file, and one that arrives after it overwrites the disk
    /// text with the buffer. The disk text is never the last writer for an open
    /// document.
    /// </para>
    /// <para>
    /// Only the check + registration are inside the lock, never the file read:
    /// holding it across I/O would serialise the whole scan behind one slow
    /// disk.
    /// </para>
    /// </remarks>
    private readonly object _openUrisLock = new();

    /// <summary>
    /// Runs <paramref name="register"/> with <paramref name="uri"/> marked open,
    /// unless it is already open - in which case nothing runs.
    /// </summary>
    /// <returns>
    /// True when <paramref name="register"/> ran; false when the URI was
    /// already open and the caller must leave the buffer alone.
    /// </returns>
    /// <remarks>
    /// The scan's "is it open?" and its registration are ONE critical section
    /// here, which is what makes a concurrent <c>didOpen</c> unable to lose its
    /// text. See <see cref="_openUrisLock"/>.
    /// </remarks>
    private bool RegisterUnlessOpen(string uri, Action register)
    {
        lock (_openUrisLock)
        {
            if (_openUris.Contains(uri)) return false;
            register();
            return true;
        }
    }

    /// <summary>
    /// Marks <paramref name="uri"/> open and registers the client's buffer, as
    /// one critical section against the workspace scan.
    /// </summary>
    /// <remarks>
    /// The registration is a callback so the buffer text is applied INSIDE the
    /// lock: adding the URI and then registering (two steps) would reopen the
    /// window this exists to close.
    /// </remarks>
    private void WithOpenUriRegistration(string uri, Action register)
    {
        lock (_openUrisLock)
        {
            _openUris.Add(uri);
            register();
        }
    }

    /// <summary>Marks <paramref name="uri"/> closed. Safe against the scan.</summary>
    private void RemoveOpenUri(string uri)
    {
        lock (_openUrisLock) { _openUris.Remove(uri); }
    }

    /// <summary>True when <paramref name="uri"/> is open (safe against the scan).</summary>
    private bool IsOpenUri(string uri)
    {
        lock (_openUrisLock) { return _openUris.Contains(uri); }
    }

    /// <summary>
    /// Removes the files the scan decided are gone, skipping any that became
    /// OPEN in the meantime - as one critical section with the open-URI test.
    /// </summary>
    /// <param name="candidates">Absolute paths (or URIs) the scan found missing on disk.</param>
    /// <param name="remove">Called with a candidate's URI when it may be dropped.</param>
    /// <returns>How many were removed.</returns>
    /// <remarks>
    /// <para>
    /// <b>The race this closes.</b> The scan enumerated the missing files on its
    /// own thread and then removed them, testing <see cref="IsOpenUri"/> first -
    /// but that test released the lock immediately, so this interleaving was
    /// possible:
    /// </para>
    /// <list type="number">
    /// <item>the scan collects <c>a.sv</c> as "missing on disk";</item>
    /// <item>the user opens <c>a.sv</c>, and <c>didOpen</c> registers the buffer;</item>
    /// <item>the scan removes <c>a.sv</c> - <b>the file the user is editing</b>.</item>
    /// </list>
    /// <para>
    /// The removal then wins over the buffer: the tree loses the file, the
    /// parse result is discarded, and the open document is a document the
    /// project no longer has. Re-checking "is it open?" just before removing
    /// (what this used to do) narrows the window but cannot close it, because
    /// the check and the removal were still two separate steps.
    /// </para>
    /// <para>
    /// Taking the same lock <c>didOpen</c> takes makes the two orders the only
    /// possibilities, and <b>both keep the buffer</b>: a <c>didOpen</c> that
    /// arrives first makes this skip the file, and one that arrives after the
    /// removal re-registers it.
    /// </para>
    /// </remarks>
    private int RemoveUnlessOpen(
        IReadOnlyList<string> candidates, Action<string> remove)
    {
        int removed = 0;
        lock (_openUrisLock)
        {
            foreach (string uri in candidates)
            {
                // Inside the same critical section as the removal: an open
                // document is never dropped, however the two threads interleave.
                if (_openUris.Contains(uri)) continue;
                remove(uri);
                removed++;
            }
        }
        return removed;
    }

    /// <summary>
    /// The open URIs as a snapshot, so a caller can iterate them while the
    /// client keeps opening / closing documents.
    /// </summary>
    private string[] OpenUrisSnapshot()
    {
        lock (_openUrisLock) { return System.Linq.Enumerable.ToArray(_openUris); }
    }

    public LspHandler(InMemorySystemVerilogCore core)
    {
        _core = core;
        // Forward data-layer change notifications (Item.PresentationChanged)
        // to the client as rtl/hierarchyInvalidated. This is the language
        // server's counterpart of the editor's NavigatePanelNode repaint: the
        // data layer only says "this item changed", and each host decides how
        // to surface it. Without this, a background parse would leave the
        // VS Code tree stale until the user pressed refresh.
        _core.PresentationChangedNotification = (reason, expandToken, parentExpandToken) =>
            PushHierarchyInvalidated(reason, expandToken, parentExpandToken);
        RegisterDefaultHandlers();
    }

    /// <summary>
    /// Installs the host's menu contribution (a wrapper's own rows) into the
    /// UI-free builders.
    ///
    /// <para>
    /// <b>Why hooks instead of passing the contribution down.</b> The builders
    /// live in SystemVerilogCore, which must not know the language server's
    /// types. They expose delegates
    /// (<c>NavigateNodeMenuBuilder.ContributedRowReason</c> /
    /// <c>ContributedRowInvoker</c>, <c>ToolMenuBuilder.ContributedToolReason</c>)
    /// for exactly this, and the host installs them once per session - the same
    /// shape as <c>HoverContent.RegisterProvider</c>.
    /// </para>
    ///
    /// <para>
    /// Called from <c>LspServerHost.RunLoopAsync</c> once <see cref="Options"/>
    /// is set. A handler used directly (the tests, the selftest) never calls it,
    /// so the builders keep their default "no host can run contributed rows"
    /// behaviour.
    /// </para>
    /// </summary>
    internal void InstallMenuContribution()
    {
        IMenuContribution? contribution = Options.MenuContribution;
        if (contribution == null) return;

        SystemVerilogCore.Menus.NavigateNodeMenuBuilder.ContributedRowReason =
            contribution.GetDisabledReason;

        SystemVerilogCore.Menus.NavigateNodeMenuBuilder.ContributedRowInvoker =
            (id, context, argument) =>
            {
                SystemVerilogCore.Menus.NavigateNodeMenuBuilder.InvokeResult? result =
                    contribution.Invoke(id, context, argument);
                if (result == null) return null;
                // The interface returns the core's own result type, so no
                // conversion is needed here; the null check is what keeps the
                // built-in handling reachable for ids the host does not own.
                return result;
            };

        SystemVerilogCore.Snippets.ToolMenuBuilder.ContributedToolReason =
            (id, file, index, selectionStart, selectionEnd) =>
                contribution.GetToolDisabledReason(id, file, index, selectionStart, selectionEnd);

        // A host may also add a SNIPPET. It is asked only after the core's own
        // switch, so a contributed name can never redefine a built-in tool.
        SystemVerilogCore.Snippets.SnippetProvider.ContributedSnippetFactory =
            (file, parsedDocument, index, name, argument, selectionStart, selectionEnd) =>
                contribution.BuildSnippet(
                    file, parsedDocument, index, name, argument, selectionStart, selectionEnd);
    }

    /// <summary>
    /// Installs the host's hierarchy-analysis hook into the UI-free menu
    /// builders.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why a builder delegate and not a direct call.</b> A contributed menu
    /// row is invoked by <c>NavigateNodeMenuBuilder</c>, which lives in
    /// SystemVerilogCore and must not know the language server. It exposes
    /// <c>HierarchyAnalysisRequested</c> for exactly this, the same shape as
    /// <c>ContributedRowInvoker</c>.
    /// </para>
    /// <para>
    /// <b>The hook runs the server's own walk.</b> It is implemented by
    /// <see cref="AnalyzeHierarchyFor"/>, i.e. the same method the standard
    /// Simulation Setup row calls - so a host's row and the built-in row cannot
    /// scan the design twice, and the host cannot implement the walk itself
    /// (every type it would need is internal).
    /// </para>
    /// </remarks>
    internal void InstallHierarchyAnalysis()
    {
        Func<
            SystemVerilogCore.Data.HierarchyAnalysisRequest,
            SystemVerilogCore.Data.HierarchyAnalysisResult?>? hook = Options.HierarchyAnalysis;
        if (hook == null) return;

        SystemVerilogCore.Menus.NavigateNodeMenuBuilder.HierarchyAnalysisRequested =
            request =>
            {
                // The host's return value is only the signal that it wants an
                // analysis (it cannot run one itself - every type it would need
                // is internal). The SERVER then performs the walk and reports the
                // counts the host reads.
                if (hook(request) == null) return null;

                InMemoryFile? file = ResolveHierarchyAnalysisFile(request);
                InMemorySystemVerilogCore.HierarchyAnalysisReport report =
                    AnalyzeHierarchyFor(file, request, request.ParseAllItems);

                return new SystemVerilogCore.Data.HierarchyAnalysisResult
                {
                    ParsedInstanceCount = report.ParsedInstanceCount,
                    VisitedFileCount = report.VisitedFileCount,
                    WasCancelled = report.WasCancelled,
                    WasTruncated = report.WasTruncated,
                    // A selection that did not resolve analysed NOTHING, so it is
                    // reported as cancelled-with-a-reason: the host must not read
                    // the (empty) counts as "the design has no files".
                    SelectionUnresolved = report.SelectionUnresolved,
                    Message = report.Message,
                    UnresolvedNames = report.UnresolvedNames,
                };
            };
    }

    /// <summary>
    /// The file a host's analysis request starts from, or null for "every
    /// project".
    /// </summary>
    /// <remarks>
    /// Resolved through the URI the request carries, which for an instance is
    /// the file the instance chain's ROOT lives in - the same addressing the
    /// tree uses, so the walk lands on the node the user clicked.
    /// </remarks>
    private InMemoryFile? ResolveHierarchyAnalysisFile(
        SystemVerilogCore.Data.HierarchyAnalysisRequest request)
    {
        if (string.IsNullOrEmpty(request.Uri)) return null;

        string normalized = NormalizeUri(request.Uri);
        InMemoryProject project = GetOrCreateProjectForUri(normalized);
        InMemoryFile? file = TryLoadFileFromDisk(project, normalized);

        // The instance chain has to be walked as that instance, so the file is
        // parsed with the chain's overrides before the walk reads it. The walk
        // itself parses each level it needs; this only makes the ROOT available.
        file?.EnsureBuiltForResolve();
        return file;
    }

    private void RegisterDefaultHandlers()
    {
        _requestHandlers["initialize"] = HandleInitialize;
        _requestHandlers["shutdown"] = HandleShutdown;
        _requestHandlers["textDocument/definition"] = HandleDefinition;
        _requestHandlers["textDocument/references"] = HandleReferences;
        _requestHandlers["textDocument/documentSymbol"] = HandleDocumentSymbol;
        _requestHandlers["textDocument/hover"] = HandleHover;
        _requestHandlers["textDocument/completion"] = HandleCompletion;
        _requestHandlers["textDocument/semanticTokens/full"] = HandleSemanticTokens;

        // ---- standard LSP features wired but not implemented yet ----
        // The handlers exist so the client can call them and the capability is
        // advertised; each returns an empty result until the C# implementation
        // lands (see LspHandler.Unimplemented.cs).
        _requestHandlers["textDocument/formatting"] = HandleFormatting;
        _requestHandlers["textDocument/rangeFormatting"] = HandleRangeFormatting;
        _requestHandlers["textDocument/onTypeFormatting"] = HandleOnTypeFormatting;
        _requestHandlers["textDocument/rename"] = HandleRename;
        _requestHandlers["textDocument/prepareRename"] = HandlePrepareRename;
        _requestHandlers["textDocument/codeAction"] = HandleCodeAction;
        _requestHandlers["textDocument/codeLens"] = HandleCodeLens;
        _requestHandlers["textDocument/signatureHelp"] = HandleSignatureHelp;
        _requestHandlers["textDocument/completionItem/resolve"] = HandleCompletionResolve;
        _requestHandlers["textDocument/inlayHint"] = HandleInlayHint;
        _requestHandlers["textDocument/declaration"] = HandleDeclaration;
        _requestHandlers["textDocument/typeDefinition"] = HandleTypeDefinition;
        _requestHandlers["textDocument/implementation"] = HandleImplementation;
        _requestHandlers["textDocument/documentHighlight"] = HandleDocumentHighlight;
        _requestHandlers["textDocument/foldingRange"] = HandleFoldingRange;
        _requestHandlers["textDocument/selectionRange"] = HandleSelectionRange;
        _requestHandlers["textDocument/documentLink"] = HandleDocumentLink;
        _requestHandlers["textDocument/semanticTokens/range"] = HandleSemanticTokensRange;
        _requestHandlers["workspace/symbol"] = HandleWorkspaceSymbol;
        _requestHandlers["workspace/executeCommand"] = HandleExecuteCommand;

        // custom (non-standard) requests used by the VS Code tree view.
        // LSP allows implementation-defined methods as long as they use the
        // "$/" free-for-all namespace or a vendor prefix; "rtl/" is ours.
        _requestHandlers["rtl/hierarchy"] = HandleHierarchy;
        _requestHandlers["rtl/reparse"] = HandleReparse;
        _requestHandlers["rtl/theme"] = HandleTheme;
        _requestHandlers["rtl/snippet"] = HandleSnippet;
        _requestHandlers["rtl/toolMenu"] = HandleToolMenu;
        _requestHandlers["rtl/autoConnect"] = HandleAutoConnect;
        _requestHandlers["rtl/autoConnectApply"] = HandleAutoConnectApply;
        // Server-described forms: the server owns the UI tree and the
        // interaction model, the client only renders it (see LspHandler.Ui.cs).
        _requestHandlers["rtl/ui/open"] = HandleUiOpen;
        _requestHandlers["rtl/ui/event"] = HandleUiEvent;
        _requestHandlers["rtl/ui/close"] = HandleUiClose;
        // RTL Hierarchy node menu. The rows live in the plugin's
        // CoreBridge.HierarchyMenuCatalog, so a new entry (or one registered by
        // another plugin) reaches VS Code without any client change: the
        // extension only registers one static "Show Menu..." command.
        _requestHandlers["rtl/hierarchyMenu"] = HandleHierarchyMenu;
        _requestHandlers["rtl/hierarchyMenuInvoke"] = HandleHierarchyMenuInvoke;
        // The ids the client must register a command for. A request rather than
        // a build step because the catalog is a RUNTIME value: the wrapper adds
        // rows from its settings file, which no build of the client can see.
        _requestHandlers["rtl/hierarchyMenuCommandIds"] = HandleHierarchyMenuCommandIds;
        // Live log tail (see LspHandler.Log.cs). A request, not a notification,
        // because the client needs the answer ("on, and N dropped") to decide
        // whether to open its own Output channel.
        _requestHandlers["rtl/log/enable"] = HandleLogEnable;

        _notificationHandlers["initialized"] = HandleInitialized;
        _notificationHandlers["exit"] = HandleExit;
        _notificationHandlers["workspace/didChangeWorkspaceFolders"] = HandleDidChangeWorkspaceFolders;
        _notificationHandlers["textDocument/didOpen"] = HandleDidOpen;
        _notificationHandlers["textDocument/didChange"] = HandleDidChange;
        _notificationHandlers["textDocument/didClose"] = HandleDidClose;
        _notificationHandlers["textDocument/didSave"] = HandleDidSave;

        // ---- standard LSP notifications wired but not implemented yet ----
        _notificationHandlers["workspace/didChangeWatchedFiles"] = HandleDidChangeWatchedFiles;
        _notificationHandlers["workspace/didChangeConfiguration"] = HandleDidChangeConfiguration;
        _notificationHandlers["textDocument/willSave"] = HandleWillSave;
    }

    public bool TryHandleRequest(string method, JsonElement parameters, CancellationToken cancellationToken, out object? result)
    {
        if (_requestHandlers.TryGetValue(method, out var handler))
        {
            result = handler(parameters, cancellationToken);
            return true;
        }
        result = null;
        return false;
    }

    public bool TryHandleNotification(string method, JsonElement parameters, CancellationToken cancellationToken)
    {
        if (_notificationHandlers.TryGetValue(method, out var handler))
        {
            handler(parameters, cancellationToken);
            return true;
        }
        return false;
    }

    // ---------------------- initialize / lifecycle ----------------------

    /// <summary>
    /// Answers the initialize handshake and prepares the workspace roots.
    /// </summary>
    private object? HandleInitialize(JsonElement parameters, CancellationToken cancellationToken)
    {
        CollectWorkspaceRoots(parameters);

        // <b>The scan and the parse are NOT done here.</b> They used to be, and a
        // large checkout then blocked this response for minutes - the client gives
        // the handshake 120 seconds and drops the session after that, which is why
        // the RTL Hierarchy stayed empty with nothing in the log.
        //
        // What stays synchronous is only what a later request needs to FIND its
        // project: registering the roots and building the (empty) item tree reads
        // no files.
        try
        {
            RegisterWorkspaceProjects();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"workspace registration failed: {ex}");
        }

        // The work itself runs after the answer is on its way (see
        // StartWorkspacePreparation).
        StartWorkspacePreparation(cancellationToken);

        return new InitializeResult
        {
            Capabilities = new ServerCapabilities
            {
                TextDocumentSync = new TextDocumentSyncOptions
                {
                    OpenClose = true,
                    Change = TextDocumentSyncKind.Full,
                },
                HoverProvider = true,
                DefinitionProvider = true,
                ReferencesProvider = true,
                DocumentSymbolProvider = true,
                CompletionProvider = new CompletionCapability
                {
                    TriggerCharacters = new List<string> { ".", "`", "$" },
                },
                SemanticTokensProvider = new SemanticTokensCapability
                {
                    Legend = new SemanticTokensLegend
                    {
                        // shared with rtl/theme so the legend and the colour
                        // rules can never drift apart
                        TokenTypes = new List<string>(SemanticTokenTypes),
                        TokenModifiers = new List<string>(),
                    },
                    Full = true,
                    Range = true,
                },

                // ---- standard LSP features wired but not implemented yet ----
                // Advertised so the client registers the providers; the handlers
                // return empty results until the C# implementation lands.
                DocumentFormattingProvider = true,
                DocumentRangeFormattingProvider = true,
                RenameProvider = true,
                CodeActionProvider = true,
                CodeLensProvider = new CodeLensCapability(),
                SignatureHelpProvider = new SignatureHelpCapability
                {
                    TriggerCharacters = new List<string> { "(", "," },
                },
                InlayHintProvider = true,
                DeclarationProvider = true,
                TypeDefinitionProvider = true,
                ImplementationProvider = true,
                DocumentHighlightProvider = true,
                FoldingRangeProvider = true,
                SelectionRangeProvider = true,
                DocumentLinkProvider = new DocumentLinkCapability(),
                WorkspaceSymbolProvider = true,
                ExecuteCommandProvider = new ExecuteCommandCapability(),
            },
            // A wrapper reports its own name/version so the client log says
            // which binary actually answered; the standalone server keeps the
            // defaults, which are the values that used to be literals here.
            ServerInfo = new ServerInfo
            {
                Name = Options.ServerName,
                Version = Options.ServerVersion,
            },
        };
    }

    /// <summary>
    /// Reads rootUri / workspaceFolders from the initialize params and
    /// stores their absolute paths for the workspace scan.
    /// </summary>
    private void CollectWorkspaceRoots(JsonElement parameters)
    {
        // rootUri, rootPath and workspaceFolders usually carry the same folder;
        // adding it three times would list every root three times in the tree.
        if (parameters.TryGetProperty("rootUri", out var rootUri) && rootUri.ValueKind == JsonValueKind.String)
        {
            AddWorkspaceRoot(rootUri.GetString());
        }
        if (parameters.TryGetProperty("rootPath", out var rootPath) && rootPath.ValueKind == JsonValueKind.String)
        {
            AddWorkspaceRoot(rootPath.GetString());
        }
        if (parameters.TryGetProperty("workspaceFolders", out var folders) && folders.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement folder in folders.EnumerateArray())
            {
                if (folder.TryGetProperty("uri", out var uri) && uri.ValueKind == JsonValueKind.String)
                {
                    AddWorkspaceRoot(uri.GetString());
                }
            }
        }
    }

    /// <summary>
    /// Registers a workspace root once. Duplicates are ignored so a client that
    /// reports the same folder via <c>rootUri</c> and <c>workspaceFolders</c>
    /// does not produce a repeated entry in the tree.
    /// </summary>
    private void AddWorkspaceRoot(string? uriOrPath)
    {
        string? path = UriToAbsolutePath(uriOrPath);
        if (string.IsNullOrEmpty(path)) return;

        string normalized = InMemorySystemVerilogCore.TrimRootPath(path);
        if (string.IsNullOrEmpty(normalized)) return;

        foreach (string existing in _workspaceRoots)
        {
            string trimmed = existing.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(trimmed, normalized, StringComparison.OrdinalIgnoreCase)) return;
        }
        _workspaceRoots.Add(normalized);
    }

    /// <summary>
    /// Registers one project per workspace root, WITHOUT reading any file.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is the part of the old workspace load that has to happen inside
    /// <c>initialize</c>.</b> A later <c>didOpen</c> (or a hierarchy request)
    /// resolves its project from the path, so the project has to exist and know
    /// its root before the first request arrives. None of that touches the disk:
    /// it creates an empty item tree whose root is the workspace folder.
    /// </para>
    /// <para>
    /// The project is keyed by ROOT, not by folder name: the name space of a
    /// project holds exactly the declarations of the files below its root, so two
    /// folders may declare the same module name without colliding, and a module of
    /// another folder is invisible here unless the instantiation names it with
    /// <c>// @project &lt;folder name&gt;</c>.
    /// </para>
    /// </remarks>
    private void RegisterWorkspaceProjects()
    {
        SystemVerilogCore.Global.AppendLog("LSP : RegisterWorkspaceProjects", LogColor.Success);
        foreach (string root in _workspaceRoots)
        {
            InMemoryProject project = _core.GetOrCreateProjectForRoot(root);
            // The plugin project resolves relative paths against RootPath, which
            // it could not know when it was created (before initialize). Without
            // this the hierarchy file operations and the node menu's simulation
            // setup produced paths under the placeholder temp directory.
            project.SetPluginRootPath(root);
            // The item tree is keyed by the workspace-relative path, so it can
            // only be built once the root is known. `include resolution goes
            // through that tree (WordScanner.parseInclude).
            project.RebuildItemTree();
        }
    }

    /// <summary>
    /// Starts the workspace preparation (scan, index, parse) and returns
    /// immediately.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why a thread and not the message loop.</b> The preparation is long and
    /// must not delay the next request: the client asks for the tree as soon as
    /// <c>initialize</c> answers, and a client that gets no answer for two minutes
    /// drops the session. Running it on a dedicated background thread also keeps
    /// the log pump (which has its own thread for the same reason) able to report
    /// progress while the parse saturates the pool.
    /// </para>
    /// <para>
    /// The state it publishes is what <see cref="WaitForWorkspaceReady"/> waits
    /// for, and what the client sees through <c>rtl/workspaceState</c>.
    /// </para>
    /// </remarks>
    private void StartWorkspacePreparation(CancellationToken cancellationToken)
    {
        if (_workspaceLoaded) return;
        _workspaceLoaded = true;

        _preparation.SetState(WorkspacePreparationState.Scanning);

        Thread thread = new(() => RunWorkspacePreparation(cancellationToken))
        {
            IsBackground = true,
            Name = "SystemVerilog workspace preparation",
        };
        thread.Start();
    }

    /// <summary>
    /// The body of the preparation thread.
    /// </summary>
    /// <remarks>
    /// <b>Every stage reports before it runs</b>, so a client watching
    /// <c>rtl/workspaceState</c> sees "scanning" while the scan is still going
    /// rather than after it finished. A failure is a <c>Failed</c> state and not
    /// an exception: the files registered before it are still usable, and a
    /// session that answers from a partial workspace is better than one that
    /// claims to be ready and is not.
    /// </remarks>
    private void RunWorkspacePreparation(CancellationToken cancellationToken)
    {
        try
        {
            LoadWorkspaceFiles(cancellationToken);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"workspace preparation failed: {ex}");
            _preparation.SetState(WorkspacePreparationState.Failed);
            PushWorkspaceState();
            return;
        }
    }

    /// <summary>
    /// Scans, indexes and parses the workspace roots.
    /// </summary>
    private void LoadWorkspaceFiles(CancellationToken cancellationToken)
    {

        // initialize must answer immediately: reading and parsing every source
        // file of a large workspace (this repository has >1000 .sv files under
        // verilog_sample/sv_tests) blocked the initialize response for minutes,
        // so the client never got a session and the RTL hierarchy view stayed
        // empty. The scan + parse therefore runs in the background; the
        // hierarchy tree itself is built from the directory listing and a
        // source file is parsed lazily when it is expanded.
        Console.Error.WriteLine($"workspace roots: {string.Join(", ", _workspaceRoots)}");
        if (_workspaceRoots.Count == 0) return;

        // Scan every project (one per workspace root). A file belongs to the
        // project whose root contains it, so the scan has to run per root.
        List<InMemoryFile> added = new();
        foreach (InMemoryProject project in _core.Projects)
        {
            added.AddRange(ScanWorkspaceFiles(project, CancellationToken.None));
            _preparation.SetCounts(added.Count, 0, 0);
        }

        // The tree is drawn from the directory listing, so the scan alone already
        // makes it show something: tell the client now rather than after the
        // index pass.
        PushHierarchyInvalidated("workspaceScanned");

        // The FIRST load only needs to know which names each file declares: the
        // hierarchy shows building blocks until the user clicks one, and that
        // click is what parses the bodies (see HandleReparse /
        // StartHierarchyWalk). So this pass is an INDEX parse (a header scan per
        // file, bodies skipped) instead of a full one - which is what makes a
        // project with many files/instances show its tree quickly.
        _preparation.SetState(WorkspacePreparationState.Indexing);
        PushWorkspaceState();
        // <b>The index reports while it runs.</b> Each finished file is one more
        // whose building blocks the tree can list, so the view fills in instead
        // of appearing all at once at the end - the reported "the RTL Hierarchy
        // takes a long time to show anything". Batched, so the client's
        // re-requests stay proportional to the workspace rather than to its file
        // count (see ScanPushBatchSize).
        int sinceIndexPush = 0;
        IndexFiles(added, CancellationToken.None, done =>
        {
            if (System.Threading.Interlocked.Increment(ref sinceIndexPush) % ScanPushBatchSize != 0) return;
            _preparation.SetCounts(added.Count, done, 0);
            // progress: the index pass reports while it runs (see
            // PushHierarchyInvalidated). Its completion is the
            // workspaceReady / workspaceParsed push below, which is not throttled.
            PushHierarchyInvalidated("workspaceIndexing", progress: true);
            PushWorkspaceState();
        });
        _preparation.SetIndexedCount(added.Count);

        // The full parse runs next, still off the request path. It is what makes
        // cross-file resolution (references, diagnostics, snippets) see whole
        // files without the user clicking through the design first.
        //
        // The eager threshold keeps its meaning: at or below it the full parse is
        // what "preparation" waits for, above it the workspace is announced as
        // ready once the INDEX is complete and the parse continues in the
        // background (a huge checkout should not keep the analysis waiting for
        // minutes). Either way `initialize` has already answered.
        bool eager = added.Count <= Options.MaxEagerParseFiles;
        if (eager)
        {
            _preparation.SetState(WorkspacePreparationState.Parsing);
            PushWorkspaceState();
            ParseFiles(added, CancellationToken.None);
            _preparation.SetParsedCount(added.Count);
            _preparation.SetState(WorkspacePreparationState.Ready);
            PushWorkspaceState();
            PushHierarchyInvalidated("workspaceReady");
            return;
        }

        Options.WriteLog(
            $"workspace: {added.Count} files, full parse in background (eager threshold {Options.MaxEagerParseFiles})");
        _preparation.SetState(WorkspacePreparationState.Ready);
        PushWorkspaceState();
        PushHierarchyInvalidated("workspaceReady");
        Task.Run(() =>
        {
            try
            {
                _preparation.SetState(WorkspacePreparationState.Parsing);
                PushWorkspaceState();
                ParseFiles(added, CancellationToken.None);
                _preparation.SetParsedCount(added.Count);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"background workspace parse failed: {ex.Message}");
            }
            finally
            {
                // Back to Ready: the session was usable before this parse and
                // still is. The parsed count is what tells the client the design
                // is fully described now.
                _preparation.SetState(WorkspacePreparationState.Ready);
                PushWorkspaceState();
                PushHierarchyInvalidated("workspaceParsed");
            }
        });
    }

    /// <summary>
    /// Builds the building-block index of every file in
    /// <paramref name="files"/>: one entry per module / interface / package,
    /// with the bodies skipped. <b>In parallel.</b>
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the hierarchy view's first load. It answers "which names does
    /// this file declare", which is all the tree shows before a node is
    /// clicked, and costs a header scan per file instead of a full parse - the
    /// difference between a tree that appears and one that does not on a
    /// project with many files and instances.
    /// </para>
    /// <para>
    /// <b>Why this one is safe to parallelise.</b> Each file's index parse
    /// touches only its own state (<see cref="InMemoryFile"/>'s buffer, symbol
    /// tables and <c>_buildLock</c>), and the two things it DOES share are
    /// already thread-safe by construction:
    /// </para>
    /// <list type="bullet">
    /// <item>the project name spaces it registers into
    /// (<c>DefinitionNameSpace</c> / <c>PackageNameSpace</c> /
    /// <c>UnitNameSpace</c>) are <c>RegisterNameSpace</c>, which takes a
    /// <c>ReaderWriterLockSlim</c> around every register / lookup, and its
    /// <c>WeakReferenceDictionary</c> is a <c>ConcurrentDictionary</c>;</item>
    /// <item>the rule-set lookup every parse performs
    /// (<c>VerilogProjectSettings.GetRuleSet</c>) is explicitly written for
    /// "parsing runs on background threads", with a scan lock and a snapshot
    /// table.</item>
    /// </list>
    /// <para>
    /// The <b>full</b> parse (<see cref="ParseFiles"/>) is parallel too, on the
    /// same grounds: its pass 1 may leave a cross-file reference unresolved and
    /// pass 2 re-parses whatever still reports an error once every file has been
    /// registered, so the order within pass 1 does not decide the outcome.
    /// </para>
    /// <para>
    /// <b>The lock-order hazard, and what actually makes this pass safe.</b>
    /// A name-space lookup (<c>DefinitionNameSpace.Get</c>) resolves through
    /// <c>FindRootNamedElement</c>, which reads the declaring file's
    /// <c>ParsedDocument</c> - and that getter BUILDS the file if it has not
    /// been built. Two files that look each other up can therefore each hold
    /// their own <c>_buildLock</c> and wait for the other: a classic ABBA
    /// deadlock.
    /// </para>
    /// <para>
    /// <b>This is not hypothetical - it happened.</b> An earlier version of
    /// this comment argued the hazard could not arise, because a
    /// <see cref="SystemVerilogCore.Parsing.VerilogParseMode.LoadParse"/> parse
    /// stops at each building-block HEADER and never resolves another file.
    /// That reasoning missed a step: the index parse ends in
    /// <see cref="InMemoryFile.BuildSymbols"/>, whose reference walk used to
    /// look its declaration up through <c>FindDeclarationByName</c> - a call
    /// that goes through <c>EnsureBuilt</c> and therefore re-entered the build.
    /// For an index-parsed file <c>EnsureBuilt</c> does not return early (an
    /// index parse is not "built"), so it ran a second, FULL parse from inside
    /// the first one. That full parse does resolve cross-file names, and two
    /// files instantiating each other deadlocked on the spot - the index pass
    /// hung forever with as few as TWO files.
    /// </para>
    /// <para>
    /// Two separate fixes make the pass safe, and both are needed:
    /// </para>
    /// <list type="number">
    /// <item>the build no longer re-enters itself - the reference walk uses the
    /// table-only lookup
    /// (<see cref="InMemoryFile"/>.<c>FindDeclarationInTable</c>);</item>
    /// <item>a build no longer nests a build of ANOTHER file - a name-space
    /// lookup made while one file is building answers from what the declaring
    /// file already holds instead of parsing it
    /// (<c>InMemoryFile._buildingFile</c>). Without this, two files that
    /// instantiate each other deadlock on the very first pass, because the
    /// index pass has already registered every name so the lookups hit.</item>
    /// </list>
    /// <para>
    /// <b>Keep both.</b> Anything added to <c>BuildSymbols</c> must not call a
    /// getter that builds, and the invariant that makes the pass safe is "a
    /// build touches only its own file" - not "the parse mode skips bodies".
    /// </para>
    /// <para>
    /// One worker per core, capped by the file count (see
    /// <see cref="RunPerFile"/>), so a huge workspace cannot start thousands of
    /// tasks: the work is one header scan per file, so the queue is drained fast
    /// and the cap only matters for scheduling overhead.
    /// </para>
    /// </remarks>
    internal static void IndexFilesForTest(IReadOnlyList<InMemoryFile> files, CancellationToken cancellationToken)
        => IndexFiles(files, cancellationToken, onProgress: null);

    /// <summary>
    /// The initial index pass. <see cref="IndexFilesForTest"/> is the same call
    /// for the test suite: this stage runs in parallel, so its contract is
    /// pinned directly rather than through <c>initialize</c>.
    /// </summary>
    private static void IndexFiles(
        IReadOnlyList<InMemoryFile> files,
        CancellationToken cancellationToken,
        Action<int>? onProgress)
    {
        int indexed = RunPerFile(
            files, "index", f => f.EnsureIndexBuilt(), cancellationToken, onProgress);
        if (indexed < 0) return;   // cancelled: RunPerFile already reported it
        Console.Error.WriteLine($"workspace: {files.Count} SystemVerilog/Verilog files indexed");
    }

    /// <summary>
    /// Runs <paramref name="body"/> once per file, on as many workers as there
    /// are cores (capped by the file count).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why a throwing file does not abandon the rest.</b> One unparsable
    /// file must not leave the whole workspace unparsed (the tree would then
    /// show nothing at all), so a per-file failure is collected and reported as
    /// a count instead of escaping. Cancellation is the one exception that does
    /// propagate: the caller asked for it, and the remaining files are parsed
    /// lazily on expansion, which is exactly the state a sequential pass would
    /// have left.
    /// </para>
    /// <para>
    /// <b>One worker per core, but never more workers than files</b> (a 3-file
    /// workspace should not boot 12) and never zero.
    /// </para>
    /// </remarks>
    /// <param name="stage">Name used in the log lines ("index" / "parse").</param>
    /// <returns>
    /// The number of files that ran, or -1 when the pass was cancelled.
    /// </returns>
    private static int RunPerFile(
        IReadOnlyList<InMemoryFile> files,
        string stage,
        Action<InMemoryFile> body,
        CancellationToken cancellationToken,
        Action<int>? onProgress = null)
    {
        if (files.Count == 0) return 0;

        // How many files have finished, so the caller can publish progress while
        // the pass is still running (see LoadWorkspaceFiles: the tree fills in
        // instead of appearing all at once at the end).
        int completed = 0;

        int workerCount = Math.Min(files.Count, Math.Max(1, Environment.ProcessorCount));

        System.Collections.Concurrent.ConcurrentQueue<Exception>? failures = null;

        try
        {
            Parallel.For(
                0,
                files.Count,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = workerCount,
                    CancellationToken = cancellationToken,
                },
                i =>
                {
                    try
                    {
                        body(files[i]);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;   // cancellation is not a per-file failure
                    }
                    catch (Exception ex)
                    {
                        (failures ??= new()).Enqueue(ex);
                    }
                    finally
                    {
                        // Counted even on failure: "how far the pass got" is what
                        // the progress report means, and a file that failed still
                        // got its turn.
                        onProgress?.Invoke(System.Threading.Interlocked.Increment(ref completed));
                    }
                });
        }
        catch (OperationCanceledException)
        {
            // The caller gave up (initialize was cancelled, or a newer request
            // superseded this one). Whatever was done stays done and the rest is
            // parsed lazily on expansion.
            Console.Error.WriteLine(
                $"workspace: {stage} cancelled after {files.Count} file(s) were queued");
            return -1;
        }

        if (failures is { Count: > 0 })
        {
            string first = failures.TryPeek(out Exception? sample)
                ? sample?.Message ?? string.Empty
                : string.Empty;
            Console.Error.WriteLine(
                $"workspace: {failures.Count} of {files.Count} file(s) failed to {stage}: {first}");
        }

        return files.Count;
    }

    // NOTE: the eager-parse threshold used to be a private const here. It is
    // Options.MaxEagerParseFiles now (default 200, i.e. this same value), so a
    // wrapper can tune it without editing the server.

    /// <summary>
    /// Re-reads the workspace roots from disk so the RTL hierarchy tree shows
    /// files created / removed after the initial scan. Files that are open in
    /// the client are left untouched (their text is the authoritative version).
    /// </summary>
    private void RescanWorkspaceFiles(InMemoryProject project)
    {
        // no root reported yet (single file opened, no folder): infer one from
        // the documents the project already knows so a refresh still fills in
        // the rest of the workspace instead of doing nothing
        if (_workspaceRoots.Count == 0) EnsureWorkspaceRootFromKnownFiles(project);
        if (_workspaceRoots.Count == 0) return;

        // Only refresh the list of known files here. The hierarchy tree is
        // built from the directory listing, so a rescan must stay cheap: parsing
        // the whole workspace on a refresh made the request time out on large
        // projects. Newly discovered files are parsed lazily when expanded.
        ScanWorkspaceFiles(project, CancellationToken.None);
    }

    /// <summary>
    /// Rescans every open workspace folder, each into its own project.
    /// </summary>
    /// <remarks>
    /// A rescan used to run against one shared project, which put the files of
    /// every folder into one name space. Each folder is its own project now, so
    /// the scan has to be per folder as well: a file is only ever registered in
    /// the name space of the workspace it lives in.
    /// </remarks>
    private void RescanAllWorkspaceProjects()
    {
        if (_workspaceRoots.Count == 0)
        {
            // single file opened without a folder: adopt one first, then scan it.
            // Any project that already holds a document can name the root, so
            // every project is offered (not just a "default" one).
            foreach (InMemoryProject known in _core.Projects)
            {
                EnsureWorkspaceRootFromKnownFiles(known);
                if (_workspaceRoots.Count != 0) break;
            }
        }

        foreach (string root in _workspaceRoots.ToArray())
        {
            InMemoryProject project = _core.GetOrCreateProjectForRoot(root);
            project.SetPluginRootPath(root);
            project.RebuildItemTree();
            ScanWorkspaceFiles(project, CancellationToken.None);
        }
    }

    /// <summary>
    /// Enumerates every SystemVerilog / Verilog file under the workspace roots
    /// and registers it in the in-memory project. Files that are currently
    /// open in the client are skipped: their buffered text is newer than the
    /// file on disk. Returns the files that were newly added or whose text
    /// changed, so the caller can parse only those.
    /// </summary>
    private List<InMemoryFile> ScanWorkspaceFiles(InMemoryProject project, CancellationToken cancellationToken)
    {
        List<InMemoryFile> changed = new();
        // How many files have been registered since the last push (see
        // ScanPushBatchSize): the tree fills in while the scan is still running.
        int sincePush = 0;
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".sv", ".svh", ".v", ".vh" };

        // directories whose contents are build output / VCS dumps: never scan
        var skippedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "obj", "bin", "publish", "node_modules", ".git", ".svn", ".hg" };

        // Only this project's own roots: each workspace folder is its own
        // project, and a file must be registered in the name space of the
        // workspace it lives in. Scanning every root into every project is what
        // made a module of one workspace visible from another.
        foreach (string root in project.WorkspaceRoots.ToArray())
        {
            if (!Directory.Exists(root)) continue;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                });
            }
            catch (Exception)
            {
                continue;
            }

            foreach (string file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string ext = Path.GetExtension(file);
                if (!extensions.Contains(ext)) continue;

                if (IsInSkippedDirectory(root, file, skippedDirectories)) continue;

                string uri = PathToUri(file);
                // An open document is authoritative: do not overwrite the
                // buffered (possibly unsaved) text with the on-disk copy.
                //
                // <b>The check and the registration are ONE critical section.</b>
                // The scan runs in the background, so a `didOpen` can land between
                // the directory listing and this read. Re-checking just before the
                // read (what this used to do) still left two separate steps, so
                // the buffer could be registered and then overwritten by the disk
                // text - and because a buffer is only re-read from disk on
                // didClose, the user's text was silently lost. Holding the same
                // lock didOpen takes makes the two orders the only possibilities,
                // and both keep the buffer (see _openUrisLock).
                //
                // The read itself stays OUTSIDE the lock: holding it across I/O
                // would serialise the scan behind one slow file.
                string text;
                try
                {
                    if (IsOpenUri(uri)) continue;
                    text = File.ReadAllText(file);
                }
                catch (IOException)
                {
                    // unreadable file: skip
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    // unreadable file: skip
                    continue;
                }

                bool isSystemVerilog = ext is ".sv" or ".svh";
                InMemoryFile? registered = null;
                // The lambda runs INSIDE the lock and re-checks "is it open?"
                // there, so a didOpen that landed while the file was being read
                // wins over the text just read.
                RegisterUnlessOpen(uri, () =>
                {
                    registered = project.AddOrUpdateFileIfChanged(uri, file, text, isSystemVerilog);
                });
                if (registered != null && !registered.IsBuilt) changed.Add(registered);

                // <b>Tell the client as the workspace fills in.</b> The tree is
                // built from the directory listing, so a push now makes the view
                // show the files registered so far instead of nothing. Without
                // this the whole scan had to finish first, and a large checkout
                // showed an empty RTL Hierarchy for its whole duration - the
                // reported "it takes a long time before the tree appears".
                if (++sincePush >= ScanPushBatchSize)
                {
                    sincePush = 0;
                    // progress: the scan reports while it runs, so a big
                    // checkout fills the tree in. Throttled (see
                    // PushHierarchyInvalidated); "workspaceScanned" is the
                    // completion push and is never delayed.
                    PushHierarchyInvalidated("workspaceScanning", progress: true);
                    PushWorkspaceState();
                }
            }
        }

        PruneDeletedWorkspaceFiles(project);
        return changed;
    }

    /// <summary>
    /// How many files the scan registers before telling the client the tree
    /// changed, so a big workspace fills in while it is still being read.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The reported symptom.</b> The RTL Hierarchy stayed empty for a long
    /// time after startup. The scan registered every file of the workspace and
    /// only THEN pushed <c>rtl/hierarchyInvalidated</c>, so on a large checkout
    /// the tree appeared all at once at the end - the user watched an empty view
    /// while the scan was working, with nothing to show that anything was
    /// happening.
    /// </para>
    /// <para>
    /// <b>Why a batch and not every file.</b> The tree is drawn from the
    /// directory listing, so each push makes the client re-ask for the folders it
    /// has expanded. One push per file would flood the client with re-requests
    /// during the scan; a push every few dozen files keeps the view filling in
    /// visibly while keeping the request count proportional to the workspace
    /// size, not to its file count times its depth.
    /// </para>
    /// </remarks>
    private const int ScanPushBatchSize = 25;

    /// <summary>
    /// Drops files that vanished from disk so the workspace tree does not keep
    /// listing stale entries after a rescan. Only files under a workspace root
    /// are considered; open documents are left alone (a document can be open
    /// while its file is temporarily missing, and its buffer is authoritative).
    /// </summary>
    private void PruneDeletedWorkspaceFiles(InMemoryProject project)
    {
        if (project.WorkspaceRoots.Count == 0) return;

        // <b>Collect first, remove second, and let ONE lock decide.</b>
        //
        // Collecting is the slow part (a File.Exists per file, so real I/O), and
        // it must not hold the open-URI lock: that lock is what didOpen takes,
        // and holding it across a directory walk would stall every open. So the
        // list is built without it - but the removal is then done under it (see
        // RemoveUnlessOpen), because between collecting and removing the user can
        // open a file the scan decided was gone.
        //
        // A file that is open RIGHT NOW is still skipped here: that is the cheap
        // filter that keeps the candidate list small, not the guarantee. The
        // guarantee is the lock in RemoveUnlessOpen.
        List<string> stale = new();
        foreach (ISystemVerilogFile f in project.Files)
        {
            if (f is not InMemoryFile file) continue;
            string? path = file.AbsolutePath;
            if (string.IsNullOrEmpty(path)) continue;      // never came from disk
            if (IsOpenUri(file.Id)) continue;              // open: keep the buffer
            if (!IsUnderProjectRoot(project, path)) continue;  // another workspace
            if (File.Exists(path)) continue;

            stale.Add(file.Id);
        }

        if (stale.Count == 0) return;
        RemoveUnlessOpen(stale, project.RemoveFile);
    }

    /// <summary>
    /// True when <paramref name="absolutePath"/> lives under one of
    /// <paramref name="project"/>'s own roots.
    /// </summary>
    /// <remarks>
    /// Asked per project rather than over the whole workspace: a project's name
    /// space only covers the folders it owns, so "is this file mine" has to be
    /// answered with the same boundary.
    /// </remarks>
    private static bool IsUnderProjectRoot(InMemoryProject project, string absolutePath)
    {
        foreach (string root in project.WorkspaceRoots)
        {
            string normalizedRoot = InMemorySystemVerilogCore.TrimRootPath(root)
                                    + Path.DirectorySeparatorChar;
            if (absolutePath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// True when any directory segment of <paramref name="file"/> below the
    /// workspace <paramref name="root"/> is a build output / VCS directory
    /// (matching only the immediate parent would miss nested cases such as
    /// <c>build/obj/x.sv</c>).
    /// </summary>
    private static bool IsInSkippedDirectory(string root, string file, HashSet<string> skipped)
    {
        string? directory = Path.GetDirectoryName(file);
        while (!string.IsNullOrEmpty(directory))
        {
            string name = Path.GetFileName(directory);
            if (skipped.Contains(name)) return true;
            string? parent = Path.GetDirectoryName(directory);
            if (parent == null || string.Equals(parent, directory, StringComparison.Ordinal)) break;
            if (string.Equals(directory, root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) break;
            directory = parent;
        }
        return false;
    }

    /// <summary>
    /// Parses every loaded workspace file so their building blocks are
    /// registered into the project-wide plugin name spaces
    /// (DefinitionNameSpace / PackageNameSpace / UnitNameSpace). Without this,
    /// only documents the client happened to query would be parsed and modules
    /// declared in other files would stay unresolved ("unfound module").
    ///
    /// <para>
    /// Two passes are run: the first registers the building blocks of all
    /// files, the second re-parses the files that still report errors so that
    /// cross-file references (which could not resolve while the dependency was
    /// still unregistered) get resolved. This mirrors the editor's multi-pass
    /// ParseHierarchy.
    /// </para>
    /// </summary>
    private void ParseWorkspaceFiles(InMemoryProject project, CancellationToken cancellationToken)
    {
        List<InMemoryFile> files = new();
        foreach (ISystemVerilogFile f in project.Files)
        {
            if (f is InMemoryFile mem) files.Add(mem);
        }

        ParseFiles(files, cancellationToken);
    }

    /// <summary>
    /// Two-pass parse of <paramref name="files"/>, both passes in parallel: the
    /// first registers every file's building blocks, the second re-parses the
    /// files that still report errors so cross-file references resolve now that
    /// every dependency is registered.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why pass 1 can be parallel.</b> It used to be sequential on the
    /// grounds that "it resolves cross-file references, so the order the files
    /// land in the name spaces changes what each one can resolve". That is true
    /// of the RESULT, but the two passes are what make it harmless: pass 1 is
    /// allowed to leave references unresolved, and pass 2 - which runs only
    /// after pass 1 has registered everything - is what resolves them. Ordering
    /// within pass 1 therefore does not decide the outcome.
    /// </para>
    /// <para>
    /// <b>What made it safe.</b> Not the above, on its own: a name-space lookup
    /// BUILDS the declaring file, so two files instantiating each other used to
    /// start a build of each other and deadlock (see <c>_buildingFile</c> in
    /// <c>InMemoryFile</c>). That nested build is now refused, which is what
    /// this pass relies on. <b>Do not parallelise this without that guard.</b>
    /// </para>
    /// <para>
    /// <b>Pass 2 stays per-file-parallel, not dependency-ordered.</b> It
    /// re-parses whatever still has errors; a file whose dependency was not
    /// registered in time is simply re-parsed again here. The dependency-ordered
    /// "upward" pass the editor used (ParseHierarchy) resolves in one sweep; this
    /// converges in two, which is cheaper than maintaining an order and is what
    /// the sequential version already did.
    /// </para>
    /// </remarks>
    internal static void ParseFilesForTest(
        IReadOnlyList<InMemoryFile> files, CancellationToken cancellationToken)
        => ParseFiles(files, cancellationToken);

    /// <summary>
    /// The two-pass full parse. <see cref="ParseFilesForTest"/> is the same call
    /// for the test suite: the passes run in parallel, so their contract is
    /// pinned directly rather than through <c>initialize</c>.
    /// </summary>
    private static void ParseFiles(IReadOnlyList<InMemoryFile> files, CancellationToken cancellationToken)
    {
        // pass 1: parse every file fully. ForceBuild is a no-op on an
        // already-parsed file, so this promotes the index-only ones (the first
        // load) and leaves the rest alone.
        if (RunPerFile(files, "parse", f => f.EnsureBuiltForResolve(), cancellationToken) < 0) return;

        // pass 2: re-parse the files that still report errors so cross-file
        // references resolve now that every dependency is registered.
        if (RunPerFile(files, "re-parse", f => f.RebuildIfHasErrors(), cancellationToken) < 0) return;

        Console.Error.WriteLine($"workspace: {files.Count} SystemVerilog/Verilog files parsed");
    }

    /// <summary>
    /// Canonicalises a document URI so the client's didOpen / didChange form
    /// and the workspace scan form map to the same key.
    ///
    /// <para>
    /// VS Code sends the drive-letter colon percent-encoded and the drive
    /// letter lower-case (<c>file:///c%3A/Users/x</c>), while
    /// <see cref="PathToUri"/> produces <c>file:///C:/Users/x</c>. Without
    /// normalisation the same file was registered twice (once per form), so an
    /// opened document was parsed under one key while the RTL hierarchy looked
    /// it up under the other - the tree did not reflect the opened file.
    /// </para>
    /// </summary>
    private static string NormalizeUri(string uri)
    {
        if (string.IsNullOrEmpty(uri)) return uri;
        if (!uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return uri;

        // Only rewrite when the URI actually needs it: a Windows drive-letter
        // form (optionally with the colon percent-encoded / lower-case drive,
        // which is what VS Code sends). A synthetic / relative id such as
        // "file:///test.sv" is left untouched so tests and non-file hosts keep
        // stable keys.
        bool hasEscaped = uri.IndexOf('%') >= 0;
        bool isDriveForm =
            uri.Length >= 10
            && uri[7] == '/'
            && char.IsLetter(uri[8])
            && (uri[9] == ':' || (hasEscaped && uri.Length > 12 && uri[9] == '%' && uri[10] == '3' && (uri[11] == 'A' || uri[11] == 'a')));
        if (!isDriveForm && !hasEscaped) return uri;

        string? absolutePath = UriToAbsolutePath(uri);
        if (string.IsNullOrEmpty(absolutePath)) return uri;
        string canonical = PathToUri(absolutePath);
        return string.IsNullOrEmpty(canonical) ? uri : canonical;
    }

    /// <summary>
    /// Converts an LSP document URI to an absolute local path, handling the
    /// Windows drive-letter form (<c>file:///D:/x/y.sv</c>) and percent
    /// escaping.
    /// </summary>
    private static string? UriToAbsolutePath(string? uri)
    {
        if (string.IsNullOrEmpty(uri)) return null;
        if (!uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            // already a plain path (rootPath, a synthetic test id, ...)
            return uri;
        }

        string path;
        try
        {
            Uri u = new Uri(uri);
            path = u.LocalPath;
        }
        catch (UriFormatException)
        {
            return null;
        }

        // VS Code sends the drive-letter colon percent-encoded and the drive
        // letter lower-case (file:///d%3A/Document/x). Uri.LocalPath then keeps
        // the escape / yields a "/d:/Document/x" style path, which does not
        // exist on Windows: the workspace scan found 0 files and the RTL
        // hierarchy tree stayed empty. Decode and normalise to a real path.
        if (path.IndexOf('%') >= 0)
        {
            path = Uri.UnescapeDataString(path);
        }

        if (OperatingSystem.IsWindows())
        {
            // "/d:/Document/x" -> "d:/Document/x"
            if (path.Length >= 3 && path[0] == '/' && char.IsLetter(path[1]) && path[2] == ':')
            {
                path = path.Substring(1);
            }
            if (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':')
            {
                path = char.ToUpperInvariant(path[0]) + path.Substring(1);
                path = path.Replace('/', '\\');
            }
        }

        return path;
    }

    /// <summary>
    /// Converts an absolute local path back into a canonical file:// URI
    /// that round-trips with <see cref="UriToAbsolutePath"/>.
    /// </summary>
    private static string PathToUri(string absolutePath)
    {
        // A relative path (a synthetic test file, or a document the host never
        // materialised on disk) cannot be turned into a file:// URI. Fall back
        // to the raw string instead of throwing: the scan must never fail
        // because of one odd entry.
        try
        {
            return new Uri(absolutePath).AbsoluteUri;
        }
        catch (UriFormatException)
        {
            return absolutePath;
        }
    }

    /// <summary>
    /// Re-parses one file on demand so the RTL hierarchy reflects an edit even
    /// before the client sends a didChange (e.g. the user clicked a hierarchy
    /// node). Params: <c>{ "uri": "file:///..." }</c>. Returns
    /// <c>{ "parsed": true }</c>.
    /// </summary>
    private object? HandleReparse(JsonElement parameters, CancellationToken cancellationToken)
    {
        string? uri = null;
        if (parameters.TryGetProperty("uri", out var uriElement) && uriElement.ValueKind == JsonValueKind.String)
        {
            uri = NormalizeUri(uriElement.GetString() ?? string.Empty);
        }
        if (string.IsNullOrEmpty(uri)) return new { parsed = false };

        InMemoryProject project = GetOrCreateProjectForUri(uri);
        InMemoryFile? file = TryLoadFileFromDisk(project, uri);
        if (file == null) return new { parsed = false };

        // An instance node click parses the document AS that instance so the
        // parameter overrides written at the instantiation are applied (the
        // editor opens the instance, not the file, which is why its diagnostics
        // reflect the override). Falls back to the plain file parse when the
        // path does not resolve to an instance (a file node click).
        List<string>? instancePath = null;
        if (parameters.TryGetProperty("instancePathSegments", out var segmentsElement)
            && segmentsElement.ValueKind == JsonValueKind.Array)
        {
            instancePath = new List<string>();
            foreach (JsonElement segment in segmentsElement.EnumerateArray())
            {
                if (segment.ValueKind == JsonValueKind.String)
                {
                    instancePath.Add(segment.GetString() ?? string.Empty);
                }
            }
        }

        // The instance path is relative to the file the instantiation is
        // written in (the parent), which is not the file being opened when the
        // node is the instantiated module. The client sends it as parentUri.
        string? parentUri = null;
        if (parameters.TryGetProperty("parentUri", out var parentElement)
            && parentElement.ValueKind == JsonValueKind.String)
        {
            parentUri = NormalizeUri(parentElement.GetString() ?? string.Empty);
        }

        // <b>A CLICK ALWAYS PARSES.</b>
        //
        // The user pointed at a node and asked to look at it, so the document is
        // re-parsed as that node - every time, whether or not the previous
        // result still looks current. Skipping it was the earlier design (a
        // selection stamp decided "nothing changed"); it made a click unable to
        // refresh anything the stamp could not see, and "I clicked it and
        // nothing happened" is indistinguishable from a broken tree.
        //
        // What still saves work is the CONTENT cache inside the parse
        // (`ParsedDocument.KeyGenerator`): re-parsing the same (file, module,
        // overrides) triple answers from it, so "always parse" costs a lookup
        // when the content genuinely did not change - not a second parse of
        // identical text.
        //
        // `force` on the request is still accepted (and ignored): it used to be
        // the only way to get this behaviour, so an older client sending it must
        // not be an error.
        // <b>The parse itself runs OFF the request thread.</b>
        //
        // Phase 1 / Phase 2 were already backgrounded, but this - the actual
        // Rebuild / ForceRebuildAsInstance - was still inline, so parsing one
        // large module blocked the message loop for its whole duration and no
        // other request was answered meanwhile. The reported symptom was exactly
        // that: "while a big file is parsing, nothing else responds".
        //
        // The reply therefore describes what the server DECIDED, not a result it
        // already holds: `parsed` says the request was accepted, and the tree,
        // the diagnostics and the colour table are pushed when the parse lands.
        // The client never needed the parse result to answer anything - it asks
        // for the level with its own rtl/hierarchy call.
        InMemoryFile target = file;
        string targetUri = uri;
        InMemoryProject targetProject = project;
        bool hasInstance = instancePath != null && instancePath.Count > 0;
        string? chainParent = parentUri;
        IReadOnlyList<string> chain = instancePath ?? (IReadOnlyList<string>)Array.Empty<string>();
        string? parseKey = null;

        System.Threading.Tasks.Task reparse = System.Threading.Tasks.Task.Run(() =>
        {
            // <b>One parse of a document at a time.</b> Two clicks on the same
            // file now overlap (the reply no longer waits for the parse), and a
            // parse APPENDS its colour spans and fold regions to the document -
            // so two running at once left the previous one's spans in place
            // (measured: a duplicated fold range and one extra colour span per
            // overlapping click). The lock is per DOCUMENT, so clicks on
            // different files still parse in parallel.
            lock (ReparseLockFor(targetUri))
            {
            try
            {
                bool parsedAsInstance = hasInstance
                    && target.ForceRebuildAsInstance(chainParent, chain);
                if (!parsedAsInstance)
                {
                    // A plain FILE node: always parse it.
                    target.Rebuild();
                }

                // Everything that depends on the new parse result is published
                // HERE, after it exists - pushing it from the request thread
                // would describe the previous parse.
                parseKey = target.CurrentParseKey;
                PushDiagnostics(targetProject, targetUri);
                PushSemanticTokensRefresh();
                // The fold ranges exist only now, so they ride the push: the
                // reply went out before this parse even started.
                PushHierarchyInvalidated(
                    "reparse",
                    foldRanges: ToFoldRangeDto(target.GetOtherBlockFoldRanges()));
            }
            catch (Exception ex)
            {
                SystemVerilogCore.Global.AppendLog(
                    "rtl/reparse: parse failed: " + ex.Message,
                    SystemVerilogCore.LogColor.Error);
                ShowUserMessage("the file could not be parsed: " + ex.Message, warning: true);
            }
            }
        });

        // <b>A host with no notification channel has to wait.</b>
        //
        // The parse is backgrounded so the message loop keeps answering while a
        // large file parses - but a headless host (the test suite, a one-shot
        // command) has no `NotificationSender`, so it would never learn that the
        // parse landed and every caller would read the PREVIOUS result. Waiting
        // here is the honest behaviour for such a host: it has no other way to
        // observe the outcome, and it is not a message loop anyone is waiting on.
        //
        // A real session has a sender, so this never blocks it: the pushes carry
        // the level, the diagnostics and the colour table instead.
        if (NotificationSender == null)
        {
            try
            {
                reparse.Wait(TimeSpan.FromSeconds(60));
            }
            catch (AggregateException)
            {
                // Already reported inside the task (see its catch).
            }
        }
        else
        {
            // Recorded so a host that does have a sender can still wait when it
            // wants to (WaitForPendingReparses).
            lock (_pendingReparses)
            {
                _pendingReparses.RemoveAll(t => t.IsCompleted);
                _pendingReparses.Add(reparse);
            }
        }

        // PHASE 1: materialise the one level the user clicked
        // and push it, so the children exist BEFORE the client's rtl/hierarchy
        // request arrives. This is the difference the user sees - the tree used
        // to wait for the background walk below to get round to this level.
        //
        // It runs on the request thread because that is the only place the work
        // is ordered ahead of the walk: the walk and the listing share one
        // process-wide semaphore that is not fair, so a walk already running
        // would win the race for it (see WaitForForegroundHierarchy).
        InMemorySystemVerilogCore.HierarchyWalkRoot walkRoot = new()
        {
            // The chain is based on the file the expansion was requested on,
            // which the client echoes back as parentUri (the same base the
            // expand token uses). Without it the chain cannot be resolved: a
            // depth-2 chain carries its ancestors, which the immediate parent
            // does not declare.
            Uri = parentUri ?? uri,
            InstancePath = instancePath ?? (IReadOnlyList<string>)Array.Empty<string>(),
        };
        // NOTE: the walk's file is the chain's BASE (walkRoot.Uri = parentUri),
        // which is the file the instance path is resolved in - NOT `file`, the
        // instantiated module's own source that was just re-parsed above. The
        // two are different documents, so passing `file` would resolve the
        // chain against the wrong tree and materialise nothing.
        //
        // PHASE 1 and PHASE 2 stay on this thread: they only START work, and
        // starting it here is what orders the clicked level ahead of the walk
        // (the listing and the walk share one unfair semaphore, see
        // WaitForForegroundHierarchy). Neither waits for a parse.
        _core.ReparseLevelInBackgroundFor(walkRoot);

        // PHASE 2, in the background: everything BELOW that level. The first
        // load only built the building-block index (names, bodies skipped), so
        // the tree shows names and nothing deeper until something parses the
        // bodies; this is that something. A newer click cancels it, and it
        // yields to every rtl/hierarchy request, so clicking along a deep tree
        // stays cheap.
        _core.StartHierarchyWalk(walkRoot);

        // <b>The reply reports what was DECIDED, not a parse result.</b>
        //
        // The parse is still running (see above), so `parseKey` and the fold
        // ranges do not exist yet - they are pushed with the diagnostics when it
        // lands. What the client can rely on is that the request was accepted;
        // it never used these fields to decide anything (the decision moved to
        // the server), they were only reported for diagnosis. `parseKey` is
        // therefore null on this reply and the parse log carries the real one.
        return new
        {
            parsed = true,
            instance = hasInstance,
            parseKey,
        };
    }

    /// <summary>The re-parses <c>rtl/reparse</c> started and has not finished.</summary>
    private readonly List<System.Threading.Tasks.Task> _pendingReparses = new();

    /// <summary>One lock per document being re-parsed (see HandleReparse).</summary>
    private readonly Dictionary<string, object> _reparseLocks = new(StringComparer.Ordinal);

    /// <summary>
    /// The lock that serialises re-parses of <paramref name="uri"/>.
    /// </summary>
    /// <remarks>
    /// <b>Per document, not global.</b> Two clicks on the same file overlap now
    /// that the reply no longer waits for the parse, and a parse APPENDS its
    /// colour spans and fold regions to the document - so two at once leave the
    /// first one's spans behind (measured: a duplicated fold range). Clicks on
    /// different files are independent, so a global lock would only serialise
    /// unrelated work.
    /// </remarks>
    private object ReparseLockFor(string uri)
    {
        lock (_reparseLocks)
        {
            if (!_reparseLocks.TryGetValue(uri, out object? found))
            {
                found = new object();
                _reparseLocks[uri] = found;
            }
            return found;
        }
    }

    /// <summary>
    /// Waits until every re-parse started so far has finished (for the tests).
    /// </summary>
    /// <remarks>
    /// <b>The client does not wait for this.</b> A re-parse is backgrounded so the
    /// message loop keeps answering while a large file parses, and the tree /
    /// diagnostics / colour table are pushed when it lands - so the real client
    /// is told. A test has no notification sender, so it waits here instead,
    /// which is the same pattern <c>WaitForPendingLevelParses</c> uses for the
    /// level parses.
    /// </remarks>
    internal void WaitForPendingReparses(TimeSpan? timeout = null)
    {
        TimeSpan limit = timeout ?? TimeSpan.FromSeconds(30);
        while (true)
        {
            System.Threading.Tasks.Task[] pending;
            lock (_pendingReparses)
            {
                _pendingReparses.RemoveAll(t => t.IsCompleted);
                if (_pendingReparses.Count == 0) return;
                pending = _pendingReparses.ToArray();
            }
            System.Threading.Tasks.Task.WaitAll(pending, limit);
        }
    }

    /// <summary>The fold ranges as the client receives them.</summary>
    private static List<FoldRangeDto> ToFoldRangeDto(
        IReadOnlyList<(int StartLine, int EndLine)> ranges)
    {
        List<FoldRangeDto> result = new(ranges.Count);
        foreach ((int startLine, int endLine) in ranges)
        {
            result.Add(new FoldRangeDto { StartLine = startLine, EndLine = endLine });
        }
        return result;
    }

    private object? HandleShutdown(JsonElement parameters, CancellationToken cancellationToken) => null;

    private void HandleInitialized(JsonElement parameters, CancellationToken cancellationToken)
    {
    }

    /// <summary>
    /// The user added / removed a folder from the workspace. The RTL hierarchy
    /// view mirrors the whole workspace, so the added roots are scanned into the
    /// project and the removed ones dropped from it.
    /// </summary>
    private void HandleDidChangeWorkspaceFolders(JsonElement parameters, CancellationToken cancellationToken)
    {
        // Each folder is its own project (one name space per workspace), so an
        // added folder gets its own project and a removed one loses the root
        // from its own project. Adding every folder to one shared project - as
        // this used to - merged the name spaces, which made a module declared in
        // one workspace resolve from another without `// @project`.
        if (parameters.TryGetProperty("event", out var eventElement)
            && eventElement.TryGetProperty("added", out var added)
            && added.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement folder in added.EnumerateArray())
            {
                if (!folder.TryGetProperty("uri", out var uri)) continue;
                string? path = UriToAbsolutePath(uri.GetString());
                if (string.IsNullOrEmpty(path)) continue;

                string root = InMemorySystemVerilogCore.TrimRootPath(path);
                if (!_workspaceRoots.Contains(root)) _workspaceRoots.Add(root);

                InMemoryProject project = _core.GetOrCreateProjectForRoot(root);
                project.SetPluginRootPath(root);
                project.RebuildItemTree();
                RescanWorkspaceFiles(project);
            }
        }

        if (parameters.TryGetProperty("event", out var removedEvent)
            && removedEvent.TryGetProperty("removed", out var removed)
            && removed.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement folder in removed.EnumerateArray())
            {
                if (!folder.TryGetProperty("uri", out var uri)) continue;
                string? path = UriToAbsolutePath(uri.GetString());
                if (string.IsNullOrEmpty(path)) continue;

                string root = InMemorySystemVerilogCore.TrimRootPath(path);
                _workspaceRoots.RemoveAll(
                    existing => string.Equals(
                        InMemorySystemVerilogCore.TrimRootPath(existing), root,
                        StringComparison.OrdinalIgnoreCase));

                // The project goes with its root: its name space must stop
                // answering for a workspace that is no longer open.
                _core.RemoveProjectRoot(root);
            }
        }

        // the workspace layout changed: the tree must redraw
        PushHierarchyInvalidated("didChangeWorkspaceFolders");
    }

    private void HandleExit(JsonElement parameters, CancellationToken cancellationToken)
    {
        Environment.Exit(0);
    }

    // ---------------------- textDocument/* ----------------------

    private void HandleDidOpen(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!parameters.TryGetProperty("textDocument", out var textDocumentProp)) return;
        if (!textDocumentProp.TryGetProperty("uri", out var uriProp)) return;
        if (!textDocumentProp.TryGetProperty("text", out var textProp)) return;

        // Normalise the URI so the didOpen entry is the SAME InMemoryFile the
        // workspace scan created for this file. VS Code sends the drive-letter
        // colon percent-encoded and lower-case (file:///c%3A/...), while the
        // scan builds file:///C:/...; without normalisation the same physical
        // file ended up as two entries, so opening it (didOpen) parsed one entry
        // while the RTL hierarchy expanded the other - the tree never reflected
        // the opened file until an edit happened to touch the scanned entry.
        string uri = NormalizeUri(uriProp.GetString() ?? string.Empty);
        string text = textProp.GetString() ?? string.Empty;
        string languageId = textDocumentProp.TryGetProperty("languageId", out var lang) ? lang.GetString() ?? "systemverilog" : "systemverilog";
        bool isSystemVerilog = languageId.IndexOf("systemverilog", StringComparison.OrdinalIgnoreCase) >= 0;

        InMemoryProject project = GetOrCreateProjectForUri(uri);
        // <b>Register the URI BEFORE touching the project.</b> The background
        // scan skips a file whose URI is in this set, and it re-checks the set
        // immediately before reading the file - so as long as the add happens
        // first, the scan either skips this file or the buffer below wins. Doing
        // it in the other order let the scan's on-disk copy replace the text the
        // user had just opened.
        //
        // <b>Both steps are now one critical section</b> (see _openUrisLock): the
        // scan's "is it open?" and its registration take the same lock, so it is
        // impossible for the disk text to be written after this buffer without
        // the scan having seen the URI as open. This is what makes "edit while
        // the workspace is still being prepared" keep the edit.
        InMemoryFile file = null!;
        WithOpenUriRegistration(uri, () =>
        {
            file = project.AddOrUpdateFile(
                uri, UriToAbsolutePath(uri), text, isSystemVerilog,
                ReadDocumentVersion(textDocumentProp));
        });
        // When the client opened a single file without a workspace folder
        // (no rootUri / workspaceFolders in initialize), adopt the file's
        // directory as a workspace root. Otherwise the RTL hierarchy can only
        // ever show the documents the client happens to have open.
        EnsureWorkspaceRootFromFile(uri, project);
        // parse eagerly so the first semantic-tokens / hover / definition
        // query already sees real-parser results (not the lightweight fallback)
        file.ForceBuild();
        PushDiagnostics(project, uri);
    }

    /// <summary>
    /// Fallback for clients that open a single file without opening a folder:
    /// in that case initialize carries neither <c>rootUri</c> nor
    /// <c>workspaceFolders</c>, so the workspace scan in
    /// <see cref="LoadWorkspaceFiles"/> has no root to walk and the hierarchy
    /// tree ends up listing only the opened document.
    ///
    /// <para>
    /// The directory of the first opened file is adopted as the workspace root,
    /// walking up to the enclosing project directory when one can be recognised
    /// (a <c>.git</c> / <c>.svn</c> / <c>.hg</c> entry, a solution / workspace
    /// file). The user who opened <c>src/rtl/top.sv</c> directly expects the
    /// whole project tree, not just <c>src/rtl</c>. Runs at most once; later
    /// opens already have a root.
    /// </para>
    /// </summary>
    private void EnsureWorkspaceRootFromFile(string uri, InMemoryProject project)
    {
        if (_workspaceRoots.Count > 0) return;

        string? absolutePath = UriToAbsolutePath(uri);
        if (string.IsNullOrEmpty(absolutePath)) return;
        // only a document backed by a real file on disk can tell us where the
        // project lives (an untitled buffer has no directory to scan)
        if (!File.Exists(absolutePath)) return;
        string? directory = Path.GetDirectoryName(absolutePath);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return;

        directory = InMemorySystemVerilogCore.TrimRootPath(FindProjectRoot(directory));
        if (!_workspaceRoots.Contains(directory)) _workspaceRoots.Add(directory);
        if (!project.WorkspaceRoots.Contains(directory)) project.WorkspaceRoots.Add(directory);
        project.SetPluginRootPath(directory);

        // the root was unknown when the file was registered, so its entry (if
        // any) was keyed by the URI; re-key the whole tree now that the
        // workspace-relative paths can be computed
        project.RebuildItemTree();

        // Deliberately no scan / parse here. The hierarchy tree is built from
        // the directory listing, and parsing every source file of a large
        // project synchronously on didOpen would block the rtl/hierarchy
        // request for minutes (the tree would render empty). Files are loaded
        // and parsed lazily when a node is expanded (see TryLoadFileFromDisk).
        Console.Error.WriteLine($"workspace root inferred from opened file: {directory}");

        // the tree could not be built before the root was known: tell the
        // client to redraw now that the workspace is scannable
        PushHierarchyInvalidated("workspaceRootInferred");
    }

    /// <summary>
    /// Self-healing variant of <see cref="EnsureWorkspaceRootFromFile"/> used by
    /// the hierarchy request: when the client never sent a workspace root, take
    /// the directory of any document the project already knows about, walk up to
    /// the enclosing project directory and scan it. This covers the case where
    /// the document was opened before this feature existed (the didOpen hook was
    /// not there yet) and no rescan can be triggered from the client.
    /// </summary>
    private void EnsureWorkspaceRootFromKnownFiles(InMemoryProject project)
    {
        foreach (ISystemVerilogFile f in project.Files)
        {
            if (f is not InMemoryFile file) continue;
            string? path = file.AbsolutePath;
            if (string.IsNullOrEmpty(path)) continue;
            if (!File.Exists(path)) continue;

            string? directory = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) continue;

            directory = InMemorySystemVerilogCore.TrimRootPath(FindProjectRoot(directory));
            if (!_workspaceRoots.Contains(directory)) _workspaceRoots.Add(directory);
            if (!project.WorkspaceRoots.Contains(directory)) project.WorkspaceRoots.Add(directory);
            project.SetPluginRootPath(directory);
            project.RebuildItemTree();

            // no eager scan / parse: the tree is built from the directory
            // listing and files are parsed lazily when expanded
            Console.Error.WriteLine($"workspace root inferred from known file: {directory}");

            // the tree could not be built before the root was known: tell the
            // client to redraw now that the workspace is scannable
            PushHierarchyInvalidated("workspaceRootInferred");
            return;
        }
    }

    /// <summary>
    /// Walks up from <paramref name="startDirectory"/> looking for a directory
    /// that looks like a project root (version control metadata, a solution /
    /// workspace file, or a project file). Returns the nearest such directory,
    /// or <paramref name="startDirectory"/> when none is found. The climb is
    /// bounded so a stray source file at the drive root never scans the whole
    /// disk.
    /// </summary>
    private static string FindProjectRoot(string startDirectory)
    {
        static bool IsProjectRoot(string dir)
        {
            try
            {
                if (Directory.Exists(Path.Combine(dir, ".git"))
                    || Directory.Exists(Path.Combine(dir, ".svn"))
                    || Directory.Exists(Path.Combine(dir, ".hg")))
                {
                    return true;
                }

                foreach (string pattern in new[] { "*.sln", "*.slnx", "*.code-workspace", "*.csproj", "*.f" })
                {
                    if (Directory.EnumerateFiles(dir, pattern).Any()) return true;
                }
            }
            catch (IOException)
            {
                // unreadable directory: treat as "not a project root"
            }
            catch (UnauthorizedAccessException)
            {
                // unreadable directory: treat as "not a project root"
            }
            return false;
        }

        string current = startDirectory;
        // bounded climb: at most 8 levels above the file's directory
        for (int depth = 0; depth < 8; depth++)
        {
            if (IsProjectRoot(current)) return current;

            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal)) break;
            current = parent;
        }
        return startDirectory;
    }

    private void HandleDidChange(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!parameters.TryGetProperty("textDocument", out var td)) return;
        if (!td.TryGetProperty("uri", out var uriProp)) return;
        if (!parameters.TryGetProperty("contentChanges", out var changes)) return;

        string uri = NormalizeUri(uriProp.GetString() ?? string.Empty);
        if (changes.ValueKind != JsonValueKind.Array) return;
        if (changes.GetArrayLength() == 0) return;

        var first = changes[0];
        if (!first.TryGetProperty("text", out var textProp)) return;
        string text = textProp.GetString() ?? string.Empty;

        InMemoryProject project = GetOrCreateProjectForUri(uri);
        ISystemVerilogFile? existing = project.FindFile(uri);
        bool isSystemVerilog = existing?.IsSystemVerilog ?? true;
        // Hand the client's document version to the buffer: cached parse results
        // (an instance parsed with its parameter overrides) are validated against
        // it, so an edit is what makes them stale.
        InMemoryFile file = project.AddOrUpdateFile(
            uri, UriToAbsolutePath(uri), text, isSystemVerilog, ReadDocumentVersion(td));
        // an edit means the buffer no longer matches the file on disk: the
        // hierarchy shows the editor's "unsaved edits" shine badge for it
        file.SetDirty(true);
        // ...and it makes any running hierarchy walk stale: that walk is
        // parsing the PREVIOUS text, so letting it finish would publish nodes
        // for code that no longer exists. The next click starts a fresh one.
        _core.CancelHierarchyWalk();
        // An edit during preparation means "ready" may never arrive (the
        // workspace keeps changing), so anything waiting for it is released and
        // answers from what is registered - see WorkspacePreparation.ReleaseWaiters.
        _preparation.ReleaseWaiters();

        // What the tree showed for this file BEFORE the edit, so the re-parse
        // below can tell a structural edit (an instance added / removed /
        // renamed) from one that only touched a statement. See the push at the
        // end of this method.
        string shapeBefore = file.TreeShape;

        // Re-parse so the first query after an edit sees real-parser results.
        //
        // If the document is open AS AN INSTANCE (the user clicked it in the RTL
        // Hierarchy), it must keep being parsed with that instance's parameter
        // overrides: parsing the plain file would silently drop them, so the
        // editor would show the DECLARED parameter values after the first edit
        // (diagnostics, widths and colours would all jump back to the defaults).
        // RebuildAsSelectedInstance() re-uses the recorded selection; a plain
        // file falls through to the normal parse.
        if (!file.RebuildAsSelectedInstance())
        {
            // plain file (never opened as an instance): a full re-parse is what
            // makes the edited text take effect (ForceBuild alone is a no-op
            // once the file has been built)
            file.Rebuild();
        }
        PushDiagnostics(project, uri);

        // The parse just completed, so the instance list is now known for the
        // edited text. If it differs from what the tree was last drawn from,
        // the RTL Hierarchy is stale - the user added or removed an
        // instantiation and the nodes below this module must follow. Push the
        // invalidation so the client redraws without waiting for a click or a
        // save.
        //
        // Guarded by the shape, not pushed unconditionally: didChange arrives
        // once per keystroke, and a redraw makes the client re-fetch every
        // expanded node. An edit that leaves the instance list alone (a
        // statement, a comment, a port connection) therefore pushes nothing.
        if (!string.Equals(shapeBefore, file.TreeShape, StringComparison.Ordinal))
        {
            // Refresh the instance levels BEFORE telling the client, because the
            // listing answers from the parse result a node ALREADY holds (it
            // never parses - see BuildFileNodes). An instance node's children
            // come from its own parameter-overridden parse, cached on the node
            // under a key that does not include the text, so after an edit those
            // cached levels are stale. Pushing first made the client re-fetch the
            // OLD level and nothing asked again: a newly added instance only
            // appeared after a manual refresh.
            RefreshInstanceLevels(file);
            PushHierarchyInvalidated("didChange");
        }
    }

    /// <summary>
    /// Re-parses the instance nodes that stand for a block declared in
    /// <paramref name="file"/>, so the redraw that follows an edit shows the new
    /// children.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why the edit itself is not enough.</b> <c>didChange</c> re-parses
    /// <paramref name="file"/>, which updates that file's own instantiation list.
    /// But the nodes the user is looking at are the INSTANCE nodes elsewhere in
    /// the tree whose source file is this one, and each of those caches its own
    /// parameter-overridden parse on the node. A new instantiation inside this
    /// file therefore has to reach those nodes, not just the file.
    /// </para>
    /// <para>
    /// <b>It uses the existing re-parse-request machinery.</b>
    /// <c>VerilogItem.ReparseRequested</c> and <c>ParseInstanceItem</c> already
    /// say "this node is stale, parse it again"; this only marks the right nodes
    /// and lets <c>ParseIfNeeded</c> do the work, which keeps the "how to parse
    /// an instance" knowledge in the one place that has it.
    /// </para>
    /// <para>
    /// <b>Bounded.</b> Only the already-materialised item tree is walked (no
    /// discovery), and the instance parse is keyed by (file, module, overrides),
    /// so a fan-out design parses the edited module once per distinct override
    /// set rather than once per node.
    /// </para>
    /// </remarks>
    private void RefreshInstanceLevels(InMemoryFile file)
    {
        // Marking the file's own subtree covers the nodes that live UNDER it.
        // The nodes that live under OTHER files but stand for a block declared
        // here are reached by the walk below.
        file.RequestReparseForItems();

        foreach (InMemoryProject project in _core.Projects)
        {
            foreach (InMemoryFile candidate in project.FilesInternal)
            {
                if (ReferenceEquals(candidate, file)) continue;
                foreach (SystemVerilogCore.Data.VerilogItem item in candidate.Items.GetSnapShot())
                {
                    ReparseInstancesFromFile(item, file);
                }
            }
        }
    }

    /// <summary>
    /// Re-parses every instance at or below <paramref name="item"/> that stands
    /// for a block DECLARED in <paramref name="source"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The test is <c>InstancedBuildingBlock.File</c> - the file that declares
    /// the instantiated module - and <b>not</b> <c>SourceItem</c>. An item's
    /// <c>SourceItem</c> points at the file the INSTANTIATION is written in
    /// (inherited from the parent item), which for the node the user is looking
    /// at is the parent's file, not the edited one. Comparing that would refresh
    /// nothing: measured, the level stayed on its previous contents.
    /// </para>
    /// <para>
    /// A node whose declaring file is something else is left alone - its cached
    /// result is still correct.
    /// </para>
    /// </remarks>
    private static void ReparseInstancesFromFile(
        SystemVerilogCore.Data.VerilogItem item, InMemoryFile source)
    {
        if (item is SystemVerilogCore.Data.VerilogInstanceItem instance
            && ReferenceEquals(instance.InstancedBuildingBlock?.File, source))
        {
            instance.RequestReparse();
            // Parses it now (the redraw follows) and clears the request.
            instance.ParseIfNeeded?.Invoke(instance);
        }

        foreach (SystemVerilogCore.Data.VerilogItem child in item.Items.GetSnapShot())
        {
            ReparseInstancesFromFile(child, source);
        }
    }

    /// <summary>
    /// A closed document stays in the project: the RTL hierarchy view lists the
    /// whole workspace, and dropping the file on didClose made the tree shrink
    /// back to "only the files that happen to be open". The buffered text is
    /// reloaded from disk so later queries see the saved version (the file may
    /// also have been deleted, in which case it is removed).
    /// </summary>
    private void HandleDidClose(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!parameters.TryGetProperty("textDocument", out var td)) return;
        if (!td.TryGetProperty("uri", out var uriProp)) return;
        string uri = NormalizeUri(uriProp.GetString() ?? string.Empty);
        RemoveOpenUri(uri);

        InMemoryProject project = GetOrCreateProjectForUri(uri);
        string? absolutePath = UriToAbsolutePath(uri);
        if (absolutePath == null)
        {
            project.RemoveFile(uri);
            return;
        }

        if (!File.Exists(absolutePath))
        {
            // deleted from disk while open: drop it from the tree
            project.RemoveFile(uri);
            return;
        }

        // re-read the saved content so the workspace view keeps the file with
        // its on-disk text (cross-file resolution must not keep unsaved edits)
        try
        {
            string text = File.ReadAllText(absolutePath);
            string ext = Path.GetExtension(absolutePath);
            bool isSystemVerilog = ext is ".sv" or ".svh";
            InMemoryFile file = project.AddOrUpdateFile(uri, absolutePath, text, isSystemVerilog);
            file.ForceBuild();
        }
        catch (IOException)
        {
            project.RemoveFile(uri);
        }
        catch (UnauthorizedAccessException)
        {
            project.RemoveFile(uri);
        }
    }

    /// <summary>
    /// The client sends the saved text with <c>textDocument/didSave</c>.
    /// Re-parsing here keeps the workspace name spaces in sync with the file on
    /// disk, which matters when a save changes a module signature that other
    /// files instantiate (the didChange handler already re-parses on edit, so
    /// this is mostly about refreshing diagnostics / hierarchy on save).
    /// </summary>
    private void HandleDidSave(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!parameters.TryGetProperty("textDocument", out var td)) return;
        if (!td.TryGetProperty("uri", out var uriProp)) return;
        string uri = NormalizeUri(uriProp.GetString() ?? string.Empty);

        InMemoryProject project = GetOrCreateProjectForUri(uri);
        ISystemVerilogFile? existing = project.FindFile(uri);
        if (existing is not InMemoryFile mem) return;

        string text = parameters.TryGetProperty("text", out var textProp)
            ? textProp.GetString() ?? string.Empty
            : string.Empty;

        if (!string.IsNullOrEmpty(text) && text != mem.CodeDocumentText)
        {
            // text changed outside didChange (e.g. format-on-save): update it
            mem.SetText(text);
        }
        // keep parsing as the instance that was opened (see HandleDidChange)
        if (!mem.RebuildAsSelectedInstance()) mem.Rebuild();
        // the buffer now matches the file on disk: drop the "unsaved edits" badge
        mem.SetDirty(false);
        PushDiagnostics(project, uri);
        // a save can change the instance hierarchy (module signature, new
        // instantiations), so let the client redraw the tree
        PushHierarchyInvalidated("didSave");
    }

    private object? HandleDefinition(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!TryGetFileAndIndex(parameters, out var file, out int index)) return Array.Empty<Location>();
        InMemoryProject project = GetOrCreateProjectForUri(file.Id);

        // manually registered symbols take precedence
        ISystemVerilogNamedElement? manual = (file as InMemoryFile)?.FindManualElementAt(index);
        if (manual?.DefinitionRange is { } mr)
        {
            return new[] { ToLocation(file, mr) };
        }

        // element at the caret (declaration or reference)
        InMemoryElement? at = (file as InMemoryFile)?.FindElementAt(index);
        if (at == null) return Array.Empty<Location>();

        // resolve the declaration (same-file first, then project-wide)
        ISystemVerilogNamedElement? def;
        if (!at.IsReference)
        {
            def = at;
        }
        else
        {
            def = at.ResolveDeclaration() ?? at;
        }
        if (def is InMemoryElement de && de.DefinitionRange is { } r && de.File is { } df)
        {
            return new[] { ToLocation(df, r) };
        }
        return Array.Empty<Location>();
    }

    private object? HandleReferences(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!TryGetFileAndIndex(parameters, out var file, out int index)) return Array.Empty<Location>();
        InMemoryProject project = GetOrCreateProjectForUri(file.Id);
        IReadOnlyList<ISystemVerilogNamedElement> refs = project.FindReferences(file, index);
        List<Location> locations = new();
        foreach (ISystemVerilogNamedElement r in refs)
        {
            if (r.DefinitionRange is { } range && r.File is { } f)
            {
                locations.Add(ToLocation(f, range));
            }
        }
        return locations;
    }

    /// <summary>
    /// Publishes parse diagnostics for a file. Called after didOpen /
    /// didChange so the client Problems panel reflects the lightweight
    /// parser result.
    /// </summary>

    private object? HandleDocumentSymbol(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!parameters.TryGetProperty("textDocument", out var td)) return Array.Empty<DocumentSymbol>();
        if (!td.TryGetProperty("uri", out var uriProp)) return Array.Empty<DocumentSymbol>();
        string uri = NormalizeUri(uriProp.GetString() ?? string.Empty);
        InMemoryProject project = GetOrCreateProjectForUri(uri);
        if (project.FindFile(uri) is not InMemoryFile file) return Array.Empty<DocumentSymbol>();
        ISystemVerilogDocument? doc = project.GetDocument(file);
        if (doc == null) return Array.Empty<DocumentSymbol>();

        // The in-memory core returns the file's synthetic root; the
        // parser-backed adapter returns the same Root populated with the
        // parsed top-level building blocks. We always start with the root
        // and then flatten building blocks and their members as children
        // so editors that know about the LSP hierarchy see a real tree.
        List<DocumentSymbol> symbols = new List<DocumentSymbol>();
        DocumentSymbol root = new DocumentSymbol
        {
            Name = doc.Root.Name,
            Kind = SymbolKind.Namespace,
            Range = ToLspRange(file, new SystemVerilogRange(0, file.CodeDocument.Length)),
            SelectionRange = ToLspRange(file, new SystemVerilogRange(0, 0)),
        };

        List<DocumentSymbol> rootChildren = new List<DocumentSymbol>();
        foreach (ISystemVerilogBuildingBlock block in doc.Root.BuildingBlocks.Values)
        {
            DocumentSymbol blockSymbol = ToDocumentSymbol(file, block, SymbolKind.Module, SymbolKind.Package, SymbolKind.Class, SymbolKind.Interface);
            AppendMembers(file, block, blockSymbol);
            AppendNestedBlocks(file, block, blockSymbol);
            rootChildren.Add(blockSymbol);
        }
        if (rootChildren.Count > 0) root.Children = rootChildren;

        symbols.Add(root);
        return symbols;
    }

    /// <summary>
    /// Walks the building block hierarchy recursively and adds every
    /// sub-block to <paramref name="parent"/>. Children is lazily created
    /// so that leaf blocks do not emit an empty list.
    /// </summary>
    private static void AppendNestedBlocks(
        ISystemVerilogFile file,
        ISystemVerilogBuildingBlock block,
        DocumentSymbol parent)
    {
        if (block.BuildingBlocks.Count == 0) return;
        List<DocumentSymbol> children = parent.Children ?? new List<DocumentSymbol>();
        foreach (ISystemVerilogBuildingBlock child in block.BuildingBlocks.Values)
        {
            DocumentSymbol childSymbol = ToDocumentSymbol(file, child, SymbolKind.Module, SymbolKind.Package, SymbolKind.Class, SymbolKind.Interface);
            AppendMembers(file, child, childSymbol);
            AppendNestedBlocks(file, child, childSymbol);
            children.Add(childSymbol);
        }
        parent.Children = children;
    }

    /// <summary>
    /// Adds every directly-declared named element of the block as a child
    /// symbol. The kind is mapped from the LSP-friendly
    /// <see cref="SystemVerilogNamedElementKind"/>.
    /// </summary>
    private static void AppendMembers(
        ISystemVerilogFile file,
        ISystemVerilogBuildingBlock block,
        DocumentSymbol parent)
    {
        if (block.Members.Count == 0) return;
        List<DocumentSymbol> children = parent.Children ?? new List<DocumentSymbol>();
        foreach (ISystemVerilogNamedElement member in block.Members)
        {
            DocumentSymbol memberSymbol = new DocumentSymbol
            {
                Name = string.IsNullOrEmpty(member.Name) ? "<anonymous>" : member.Name,
                Kind = ToSymbolKind(member.Kind),
                Range = member.DefinitionRange.HasValue
                    ? ToLspRange(file, member.DefinitionRange.Value)
                    : ToLspRange(file, new SystemVerilogRange(0, 0)),
                SelectionRange = member.DefinitionRange.HasValue
                    ? ToLspRange(file, member.DefinitionRange.Value)
                    : ToLspRange(file, new SystemVerilogRange(0, 0)),
            };
            children.Add(memberSymbol);
        }
        parent.Children = children;
    }

    private static DocumentSymbol ToDocumentSymbol(
        ISystemVerilogFile file,
        ISystemVerilogBuildingBlock block,
        SymbolKind moduleKind,
        SymbolKind packageKind,
        SymbolKind classKind,
        SymbolKind interfaceKind)
    {
        SystemVerilogRange range = block.DefinitionRange ?? new SystemVerilogRange(0, 0);
        return new DocumentSymbol
        {
            Name = string.IsNullOrEmpty(block.Name) ? "<anonymous>" : block.Name,
            Kind = block.Kind switch
            {
                SystemVerilogBuildingBlockKind.Module => moduleKind,
                SystemVerilogBuildingBlockKind.Interface => interfaceKind,
                SystemVerilogBuildingBlockKind.Package => packageKind,
                SystemVerilogBuildingBlockKind.Class => classKind,
                SystemVerilogBuildingBlockKind.Primitive => SymbolKind.Namespace,
                SystemVerilogBuildingBlockKind.Program => SymbolKind.Namespace,
                SystemVerilogBuildingBlockKind.Checker => SymbolKind.Namespace,
                SystemVerilogBuildingBlockKind.GenerateBlock => SymbolKind.Namespace,
                _ => SymbolKind.Namespace,
            },
            Range = ToLspRange(file, range),
            SelectionRange = ToLspRange(file, range),
        };
    }

    private static SymbolKind ToSymbolKind(SystemVerilogNamedElementKind kind)
    {
        return kind switch
        {
            SystemVerilogNamedElementKind.Module => SymbolKind.Module,
            SystemVerilogNamedElementKind.Interface => SymbolKind.Interface,
            SystemVerilogNamedElementKind.Package => SymbolKind.Package,
            SystemVerilogNamedElementKind.Class => SymbolKind.Class,
            SystemVerilogNamedElementKind.Program => SymbolKind.Namespace,
            SystemVerilogNamedElementKind.Checker => SymbolKind.Namespace,
            SystemVerilogNamedElementKind.Primitive => SymbolKind.Namespace,
            SystemVerilogNamedElementKind.Function => SymbolKind.Function,
            SystemVerilogNamedElementKind.Task => SymbolKind.Method,
            SystemVerilogNamedElementKind.Variable => SymbolKind.Variable,
            SystemVerilogNamedElementKind.Net => SymbolKind.Variable,
            SystemVerilogNamedElementKind.Port => SymbolKind.Variable,
            SystemVerilogNamedElementKind.Parameter => SymbolKind.Constant,
            SystemVerilogNamedElementKind.LocalParameter => SymbolKind.Constant,
            SystemVerilogNamedElementKind.Typedef => SymbolKind.Class,
            SystemVerilogNamedElementKind.Modport => SymbolKind.Interface,
            SystemVerilogNamedElementKind.Instance => SymbolKind.Variable,
            SystemVerilogNamedElementKind.PackageItem => SymbolKind.Variable,
            SystemVerilogNamedElementKind.Macro => SymbolKind.Constant,
            SystemVerilogNamedElementKind.GenerateBlock => SymbolKind.Namespace,
            _ => SymbolKind.Variable,
        };
    }

    /// <summary>
    /// The mouse-over popup, built from the parser's hint content
    /// (<see cref="SystemVerilogCore.Verilog.ParsedDocument.GetHintContent"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why the hint path and not the symbol table.</b> The parser answers
    /// "what is under this offset" by running a <b>small partial parse</b> of
    /// the line (<c>getPopupTarget</c>), so the answer does not depend on the
    /// file's element table being complete - it is not while an edit is being
    /// applied, or for a file the host has only index-parsed. The hint is also
    /// what the desktop editor's popup shows, so both hosts describe the same
    /// position the same way, and it carries the parser's <b>messages</b> at
    /// that position (a warning under the mouse is reported without opening the
    /// Problems pane).
    /// </para>
    /// <para>
    /// The <c>Detail</c> lines ("value: 8", "ports: ...") are appended from the
    /// element the hint resolved to. They are information the hint does not
    /// carry, and only exist for an element the symbol table knows. A data
    /// object contributes none: the label above already shows its type, its
    /// packed range and its name.
    /// </para>
    /// </remarks>
    private object? HandleHover(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!TryGetFileAndIndex(parameters, out var file, out int index)) return null;
        if (file is not InMemoryFile mem) return null;

        // The popup is built from the parser's hint content: the messages at
        // the position, then the element's own declaration label.
        SystemVerilogCore.Documents.VerilogHintContent? hint = mem.GetHintContentAt(index);

        // The hint's label comes from a one-line probe, so it cannot carry what
        // the enclosing parse recorded about the element (a `// @sync:clk`
        // annotation line). When the file's own parse resolved the same
        // position, its label is the richer one - use it, and keep the hint for
        // the messages and for "is there anything here at all".
        ISystemVerilogNamedElement? def = GetOrCreateProjectForUri(file.Id).FindDefinition(file, index);

        // The label has ONE form: inline HTML spans carrying the palette index
        // the parser recorded, so every run is exact. The fenced alternative
        // needed a generated TextMate grammar to re-derive the colours from the
        // text, and it could not tell a net from a register; it is gone.
        string? labelBlock = def is InMemoryElement sourceElement
            ? SystemVerilogCore.Documents.VerilogLabelHtml.ToHtml(
                SystemVerilogCore.Documents.ElementLabelReader.BuildLabel(sourceElement.Source))
            : null;

        string? content = SystemVerilogCore.Documents.HintContentReader.ToMarkdown(hint, labelBlock);

        // The INPUT ASSISTANCE the editor shows while the caret sits in an
        // argument list ("input [7:0] DATA_I") is merged in here, in colour.
        //
        // It used to be a separate `textDocument/signatureHelp` popup, which is
        // monochrome: the LSP's SignatureInformation.label is plain text, so the
        // palette runs the parser records cannot be drawn. The parser hands the
        // hint over as a VerilogLabel (text runs plus palette indices), so the
        // hover - which renders inline HTML - can show it coloured. Merging also
        // removes the fight the two popups had over one screen area.
        string? hintBlock = BuildSignatureHintBlock(mem, index);
        if (hintBlock != null)
        {
            content = content == null ? hintBlock : content + "\n\n" + hintBlock;
        }

        // A BUILDING BLOCK name has no hint label: the parser's hint path
        // resolves identifiers (data objects, functions, typedefs, macros), and
        // a module / interface name is a declaration, not a reference. Those
        // keep the symbol-table signature the hover has always shown - as one
        // keyword run, so every hover is coloured the same way.
        if (content == null)
        {
            if (def == null) return null;
            content = labelBlock ?? SystemVerilogCore.Documents.VerilogLabelHtml.ToHtml(
                SystemVerilogCore.Documents.ElementLabelReader.BuildSignatureLabel(def));
            if (content == null) return null;
        }

        // The range covers the word under the mouse, so the client highlights
        // what the popup is about.
        SystemVerilogRange? range = null;
        if (file.CodeDocument.TryGetWord(index, out int wordStart, out int wordLength))
        {
            range = new SystemVerilogRange(wordStart, wordLength);
        }

        // Extra detail from the resolved element (type / bit width / ports).
        // The hint carries the label but not this trailer.
        if (def is InMemoryElement { Detail.Length: > 0 } inMemoryElement)
        {
            content += "\n\n" + inMemoryElement.Detail;
        }

        // The label keeps its colours because the host builds the
        // MarkdownString with supportHtml = true, and only `color` /
        // `background-color` (6-digit hex) survive the sanitizer - `class` and
        // other properties are removed by design (microsoft/vscode#121497).
        // (See VerilogLabelHtml for the exact rules.)
        return new Hover
        {
            Contents = new MarkupContent
            {
                Kind = "markdown",
                Value = content,
            },
            Range = range is { } r ? ToLspRange(file, r) : null,
        };
    }

    /// <summary>
    /// The argument hint at <paramref name="index"/> (the port / parameter
    /// label of the argument being typed) as one inline-HTML block, or null
    /// when the caret is not in an argument list.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the SAME data <c>textDocument/signatureHelp</c> answers with, so
    /// the two features cannot describe the position differently: both call
    /// <see cref="SystemVerilogCore.Completion.SignatureHelpProvider"/>. The
    /// difference is only in what a host can draw.
    /// </para>
    /// <para>
    /// <b>Why it is merged into the hover.</b> The standard signature help popup
    /// is monochrome: <c>SignatureInformation.label</c> is plain text, so the
    /// palette runs the parser records cannot survive it. The hover is rendered
    /// from inline HTML, so it keeps them. Merging also means one popup instead
    /// of two competing for the same screen area.
    /// </para>
    /// </remarks>
    private static string? BuildSignatureHintBlock(InMemoryFile file, int index)
    {
        IReadOnlyList<SystemVerilogCore.Documents.VerilogLabel>? labels =
            file.GetSignatureLabels(index);
        if (labels == null) return null;

        List<string> blocks = new();
        foreach (SystemVerilogCore.Documents.VerilogLabel label in labels)
        {
            string? html = SystemVerilogCore.Documents.VerilogLabelHtml.ToHtml(label);
            if (!string.IsNullOrEmpty(html)) blocks.Add(html!);
        }
        if (blocks.Count == 0) return null;

        // One hint per paragraph: a single newline inside a markdown paragraph
        // is rendered as a space, so the hints would run together.
        return string.Join("\n\n", blocks);
    }

    // ---------------------- semantic tokens ----------------------

    private object? HandleCompletion(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!parameters.TryGetProperty("textDocument", out var td)) return null;
        if (!td.TryGetProperty("uri", out var uriProp)) return null;
        string uri = NormalizeUri(uriProp.GetString() ?? string.Empty);
        if (!parameters.TryGetProperty("position", out var pos)) return null;

        InMemoryProject project = GetOrCreateProjectForUri(uri);
        ISystemVerilogFile? found = project.FindFile(uri);
        if (found == null) return null;

        int line = pos.TryGetProperty("line", out var lineProp) ? lineProp.GetInt32() : 0;
        int character = pos.TryGetProperty("character", out var charProp) ? charProp.GetInt32() : 0;
        int lineStart = found.CodeDocument.GetLineStartIndex(line);
        int index = lineStart + character;

        // LSP positions are UTF-16 code-unit based, the same as .NET string
        // indices. Clamp into the document (the caret may sit at the very
        // end of the text, which is a valid completion position).
        if (index > found.CodeDocument.Length) index = found.CodeDocument.Length;

        // <b>A comment is not code.</b> Offering the project's signals in the
        // middle of a sentence would fire on every keystroke (the client requests
        // completion in comments now, see editor.quickSuggestions), so inside a
        // comment only an annotation command produces candidates - `@sync` offers
        // the names it accepts, everything else offers nothing.
        IReadOnlyList<SystemVerilogCore.Completion.CompletionProvider.CompletionEntry>? commentEntries =
            found is InMemoryFile memFile ? memFile.GetCommentCompletionItems(index) : null;
        if (commentEntries != null)
        {
            return new CompletionList
            {
                IsIncomplete = false,
                Items = commentEntries.Select(e => new CompletionItem
                {
                    Label = e.Text,
                    Kind = e.Kind,
                    Detail = e.Detail,
                    InsertText = e.InsertText,
                    InsertTextFormat = e.InsertText == null ? null : e.InsertTextFormat,
                }).ToList(),
            };
        }

        IReadOnlyList<SystemVerilogCore.Completion.CompletionProvider.CompletionEntry>? entries =
            project.GetCompletionItems(found, index);
        if (entries == null) return null;

        List<CompletionItem> items = new();
        foreach (var e in entries)
        {
            items.Add(new CompletionItem
            {
                Label = e.Text,
                Kind = e.Kind,
                Detail = e.Detail,
                InsertText = e.InsertText,
                InsertTextFormat = e.InsertText == null ? null : e.InsertTextFormat,
            });
        }
        return new CompletionList { IsIncomplete = false, Items = items };
    }

    private object? HandleSemanticTokens(JsonElement parameters, CancellationToken cancellationToken)
    {
        Console.Error.WriteLine("HandleSemanticTokens called");
        if (!parameters.TryGetProperty("textDocument", out var td)) return new SemanticTokens { Data = new List<int>() };
        if (!td.TryGetProperty("uri", out var uriProp)) return new SemanticTokens { Data = new List<int>() };
        // Normalise so the request resolves the same entry the workspace scan /
        // didOpen registered (VS Code sends the escaped, lower-case drive form
        // for semantic tokens too; without this the lookup missed and no
        // highlight tokens were returned).
        string uri = NormalizeUri(uriProp.GetString() ?? string.Empty);
        InMemoryProject project = GetOrCreateProjectForUri(uri);
        if (project.FindFile(uri) is not InMemoryFile file) return new SemanticTokens { Data = new List<int>() };

        List<TokenInfo> tokens = file.GetTokens();

        // A multi-line token (a /* ... */ block comment is ONE span in the
        // parser) is split into one token per line: LSP tokens carry a length,
        // not an end position, so a span crossing a line terminator cannot be
        // expressed. Clamping it to its first line - what this used to do -
        // left every following line uncoloured.
        List<int> data = BuildSemanticTokenData(
            tokens, file.CodeDocument, 0, int.MaxValue);
        Console.Error.WriteLine($"semanticTokens: {data.Count / 5} tokens for {uri}");
        return new SemanticTokens { Data = data };
    }

    // ---------------------- rtl/hierarchy (custom request) ----------------------

    /// <summary>
    /// Custom request used by the VS Code "RTL Hierarchy" tree view.
    ///
    /// <para>
    /// The VS Code File Explorer cannot be extended with extra child nodes
    /// (no provider API), so the extension renders the NavigatePanel-equivalent
    /// tree in its own Custom Tree View. This handler returns that tree.
    /// </para>
    ///
    /// <para>
    /// Params: <c>{ "uri": "file:///...", "nodePath": [0,1,0], "folderPath": "src/sub" }</c>.
    /// An empty / missing <c>nodePath</c> asks for the top level (the
    /// workspace folder tree). Each element of <c>nodePath</c> is an
    /// index into the <c>children</c> array returned for its parent node, so
    /// the extension can expand the tree lazily: one request per expanded
    /// node, no need to serialise the whole hierarchy at once.
    /// </para>
    ///
    /// <para>
    /// The top level is the whole workspace (every .sv/.svh/.v/.vh file found
    /// under the workspace roots), not just the documents the client happens
    /// to have opened: folders are returned as
    /// <see cref="HierarchyNodeKind.Folder"/> nodes so a large project stays
    /// navigable. <c>folderPath</c> expands such a folder, and
    /// <c>{ "rescan": true }</c> re-scans the workspace roots from disk
    /// (picking up files created after initialize).
    /// </para>
    ///
    /// Response: <c>{ "nodes": [ RtlHierarchyNode, ... ] }</c>.
    /// </summary>
    private object? HandleHierarchy(JsonElement parameters, CancellationToken cancellationToken)
    {
        // Tell the background hierarchy walk that a request is being answered,
        // so it yields the (unfair) tree semaphore instead of grabbing it again
        // for the next instance it wants to parse. Without this the client's
        // request - the one the user is waiting for - queues behind an
        // unbounded number of background parses.
        _core.BeginForegroundHierarchy();
        try
        {
            return HandleHierarchyCore(parameters, cancellationToken);
        }
        finally
        {
            _core.EndForegroundHierarchy();
        }
    }

    /// <summary>
    /// The body of <see cref="HandleHierarchy"/>, with the foreground marker
    /// already taken (see <see cref="InMemorySystemVerilogCore.BeginForegroundHierarchy"/>).
    /// </summary>
    private object? HandleHierarchyCore(JsonElement parameters, CancellationToken cancellationToken)
    {
        // The node to expand is identified by an opaque token the client echoes
        // back verbatim (see ExpandToken). A missing token means "the workspace
        // root", i.e. the top level of the tree.
        string? tokenText = null;
        if (parameters.TryGetProperty("expandToken", out var tokenElement)
            && tokenElement.ValueKind == JsonValueKind.String)
        {
            tokenText = tokenElement.GetString();
        }
        ExpandToken.Payload? token = ExpandToken.Decode(tokenText);

        // explicit rescan request (the extension's refresh command). Keeps the
        // tree in sync with files added / removed on disk after initialize.
        if (parameters.TryGetProperty("rescan", out var rescanElement) && rescanElement.ValueKind == JsonValueKind.True)
        {
            RescanAllWorkspaceProjects();
        }

        // The project the node belongs to. Each workspace folder is its own
        // project (its own name space), so a listing has to read the file table
        // of THAT project; asking one shared "default" project used to answer
        // for every folder, which is what made the workspaces share one name
        // space.
        InMemoryProject project = ResolveProjectForHierarchy(token);

        // Self-heal the top level: when the client never reported a workspace
        // root (single file opened, "File > Open File"), the scan at initialize
        // never ran and the tree would only ever list the open documents. The
        // directory of any known document is a good enough root to scan once so
        // the whole project appears.
        if (token == null && _workspaceRoots.Count == 0)
        {
            EnsureWorkspaceRootFromKnownFiles(project);
        }

        // A single unreadable directory / file must never blank the whole tree:
        // the request is answered with whatever could be listed.
        try
        {
            switch (token?.Kind)
            {
                case ExpandToken.TokenKind.Folder:
                    return new HierarchyResult { Nodes = BuildFolderNodes(project, token.FolderPath ?? string.Empty) };

                case ExpandToken.TokenKind.File:
                {
                    string fileUri = NormalizeUri(token.Uri ?? string.Empty);
                    InMemoryFile? file = TryLoadFileFromDisk(project, fileUri);
                    if (file == null) return new HierarchyResult { Nodes = new List<HierarchyNode>() };
                    List<HierarchyNode> nodes = BuildFileNodes(file, Array.Empty<string>());
                    // The answer is on its way; parse and push the real level
                    // (see BuildFileNodes - the listing never parses).
                    ScheduleLevelParse(file, Array.Empty<string>());
                    return new HierarchyResult { Nodes = nodes };
                }

                case ExpandToken.TokenKind.Instance:
                {
                    string fileUri = NormalizeUri(token.Uri ?? string.Empty);
                    InMemoryFile? file = TryLoadFileFromDisk(project, fileUri);
                    if (file == null) return new HierarchyResult { Nodes = new List<HierarchyNode>() };
                    IReadOnlyList<string> path = token.InstancePath ?? Array.Empty<string>();
                    List<HierarchyNode> nodes = BuildFileNodes(file, path);
                    ScheduleLevelParse(file, path);
                    return new HierarchyResult { Nodes = nodes };
                }

                default:
                    // no token (or an unknown one): the workspace top level
                    return new HierarchyResult { Nodes = BuildWorkspaceNodes(project) };
            }
        }
        catch (Exception ex)
        {
            // Any failure while building the tree must not blank the view: the
            // client renders an empty tree when the request errors out, which
            // looks like "the extension does not start". Log the full stack so
            // the cause is visible in the extension log, and answer with an
            // empty (but valid) result.
            Console.Error.WriteLine($"rtl/hierarchy failed: {ex}");
            return new HierarchyResult { Nodes = new List<HierarchyNode>() };
        }
    }

    /// <summary>
    /// Top level of the hierarchy view: the whole workspace, i.e. every
    /// SystemVerilog / Verilog file loaded from the workspace roots (not just
    /// the documents the client opened). Folders come first, files after, both
    /// sorted by name so the tree mirrors the on-disk project layout.
    /// </summary>
    private List<HierarchyNode> BuildWorkspaceNodes(InMemoryProject project)
    {
        // The whole workspace is the union of every project's roots: each
        // workspace folder is its own project now, so the top level has to be
        // assembled across them.
        List<string> roots = new();
        foreach (InMemoryProject p in _core.Projects)
        {
            foreach (string root in p.WorkspaceRoots)
            {
                if (!roots.Contains(root)) roots.Add(root);
            }
        }
        return BuildRootNodes(roots, project);
    }

    /// <summary>
    /// The top level of the tree: one project node per workspace root.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Always one node per root, even when there is only one root.</b> A
    /// single-folder window used to list that folder's children directly, so the
    /// tree began with the project's files and the project itself was invisible -
    /// which is not what the tree means: its top level is the set of PROJECTS,
    /// and the multi-folder case already showed them. A user with one folder open
    /// had no way to see which project the tree below belonged to, and the
    /// right-click rows that act on a project (Add, Property) were unreachable.
    /// </para>
    /// <para>
    /// The node is a <see cref="HierarchyNodeKind.Folder"/> with the "project"
    /// icon: it IS a directory, so every folder-shaped behaviour (expanding it,
    /// adding a file inside it) is already correct, and the icon is what tells
    /// the two apart - exactly like the editor's ProjectNode vs FolderNode.
    /// </para>
    /// </remarks>
    private List<HierarchyNode> BuildRootNodes(List<string> roots, InMemoryProject fallback)
    {
        List<HierarchyNode> nodes = new();
        foreach (string root in roots)
        {
            string trimmed = InMemorySystemVerilogCore.TrimRootPath(root);
            // The node names its project, so expanding it reads that project's
            // own file table and name spaces (each workspace folder is its own
            // project).
            InMemoryProject owner = _core.FindProjectForPath(trimmed) ?? fallback;
            nodes.Add(new HierarchyNode
            {
                Label = Path.GetFileName(trimmed),
                Kind = HierarchyNodeKind.Folder,
                FolderPath = root,
                HasChildren = true,
                // A workspace root is the equivalent of the editor's ProjectNode
                // ("home" icon), while ordinary directories use the FolderNode
                // icon. Both ship in the extension's icons/.
                Icon = "project",
                ContextValue = "rtlFolder",
                Collapsible = "collapsed",
                Tooltip = root,
                FsPath = root,
                DirPath = root,
                ExpandToken = ExpandToken.ForFolder(root, owner.Id),
            });
        }
        nodes.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase));
        return nodes;
    }

    /// <summary>
    /// Children of one workspace folder: its sub-folders followed by the
    /// SystemVerilog / Verilog files directly inside it. An empty
    /// <paramref name="folderPath"/> lists the workspace roots themselves, so
    /// the top level of the tree is the workspace as a whole.
    /// </summary>
    private List<HierarchyNode> BuildFolderNodes(InMemoryProject project, string folderPath)
    {
        // Top level: one project node per workspace root, never the root's
        // children directly (see BuildRootNodes - a single-folder window must
        // show its project node too).
        if (string.IsNullOrEmpty(folderPath))
        {
            if (project.WorkspaceRoots.Count == 0) return new List<HierarchyNode>();
            return BuildRootNodes(new List<string>(project.WorkspaceRoots), project);
        }

        string? directory = ResolveFolderDirectory(project, folderPath);
        if (directory == null) return new List<HierarchyNode>();

        // a relative folderPath is resolved against the single workspace root,
        // so its children stay relative; an absolute one (multi-root listing)
        // keeps absolute child paths
        string basePath = Path.IsPathRooted(folderPath) ? folderPath : folderPath;
        return BuildDirectoryNodes(project, directory, basePath);
    }

    /// <summary>
    /// Maps a <c>folderPath</c> from the tree back to an absolute directory.
    /// Accepts both a workspace-relative path (single root) and an absolute
    /// path (a root node when several roots are open).
    /// </summary>
    private InMemoryFile? TryLoadFileFromDisk(InMemoryProject project, string uri)
    {
        if (project.FindFile(uri) is InMemoryFile known) return known;

        // <b>A file already registered under ANOTHER project is returned as it
        // is.</b> Clicking a `// @project` instance node asks about a file that
        // belongs to the other workspace folder, so a project-local lookup misses
        // it - and re-reading it from disk then overwrote the in-memory buffer
        // (the user's unsaved edits) with the saved text, and could register a
        // second copy of the same path in the asking project. The URI is unique
        // across projects, so a hit here is the same file.
        if (_core.FindFileByUri(uri) is InMemoryFile elsewhere) return elsewhere;

        string? path = UriToAbsolutePath(uri);
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;

        string ext = Path.GetExtension(path);
        if (ext is not (".sv" or ".svh" or ".v" or ".vh")) return null;

        // A file is loaded into the project that owns its folder, never into
        // the one that happened to ask: a project's name space holds only the
        // declarations below its own root, so registering a foreign file here
        // would make its modules visible without `// @project`.
        //
        // A file under NO root goes to the orphan project, exactly as
        // GetOrCreateProjectForUri does. Falling back to the asking project put
        // a foreign file into that project's name space - the very thing the
        // rule above forbids - so the two resolution paths disagreed and only one
        // of them was safe.
        InMemoryProject owner = _core.FindProjectForPath(path) ?? _core.GetOrphanProject();

        try
        {
            string text = File.ReadAllText(path);
            bool isSystemVerilog = ext is ".sv" or ".svh";
            InMemoryFile file = owner.AddOrUpdateFile(uri, path, text, isSystemVerilog);
            file.ForceBuild();
            return file;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ResolveFolderDirectory(InMemoryProject project, string folderPath)
    {
        if (Path.IsPathRooted(folderPath))
        {
            return Directory.Exists(folderPath) ? folderPath : null;
        }

        foreach (string root in project.WorkspaceRoots)
        {
            string candidate = Path.Combine(root, folderPath.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>
    /// Lists the real contents of <paramref name="directory"/>: every
    /// sub-directory and every file, exactly like RtlEditor2's NavigateView
    /// (not only the SystemVerilog sources). Build output / VCS directories are
    /// skipped. A SystemVerilog / Verilog file that the server has parsed is
    /// expandable into its instance hierarchy; other files are leaves that open
    /// in the editor.
    /// </summary>
    private List<HierarchyNode> BuildDirectoryNodes(InMemoryProject project, string directory, string basePath)
    {
        List<HierarchyNode> nodes = new();

        // Materialise the listings inside the try: Directory.Enumerate* is lazy,
        // so an unreadable entry would otherwise throw from the foreach below,
        // outside the guard, and the whole rtl/hierarchy request would fail
        // (the tree then renders empty).
        List<string> subDirectories;
        List<string> files;
        try
        {
            subDirectories = Directory.EnumerateDirectories(directory).ToList();
            files = Directory.EnumerateFiles(directory).ToList();
        }
        catch (IOException)
        {
            return nodes;
        }
        catch (UnauthorizedAccessException)
        {
            return nodes;
        }

        foreach (string sub in subDirectories)
        {
            string name = Path.GetFileName(sub);
            if (SkippedDirectoryNames.Contains(name)) continue;

            string childFolderPath = string.IsNullOrEmpty(basePath) ? name : basePath + "/" + name;
            nodes.Add(new HierarchyNode
            {
                Label = name,
                Kind = HierarchyNodeKind.Folder,
                FolderPath = childFolderPath,
                HasChildren = true,
                Icon = "folder",
                ContextValue = "rtlFolder",
                Collapsible = "collapsed",
                Tooltip = childFolderPath,
                FsPath = sub,
                DirPath = sub,
                // The project travels with the node: a sub-folder's listing has
                // to come from the same project (name space) as its parent.
                ExpandToken = ExpandToken.ForFolder(childFolderPath, project.Id),
            });
        }

        foreach (string path in files)
        {
            string name = Path.GetFileName(path);
            string uri = PathToUri(path);

            // A SystemVerilog / Verilog source is expandable into its instance
            // hierarchy; it is loaded and parsed lazily on expansion, so an
            // unparsed file still has to advertise itself as expandable or the
            // user could never expand it (the tree would show leaves only).
            string ext = Path.GetExtension(path);
            bool hasChildren = project.FindFile(uri) is InMemoryFile known
                ? known.HasHierarchyChildren()
                : ext is ".sv" or ".svh" or ".v" or ".vh";

            // Flag files with errors / warnings the way the editor's
            // NavigatePanel does with its exclamation badge. Only already
            // parsed files are inspected: parsing every file in the listing
            // would defeat the lazy expansion. HighestDiagnosticSeverity takes
            // the file's own lock, so a background parse replacing the list
            // cannot break the enumeration (which would fail the whole
            // rtl/hierarchy request and blank the tree).
            // Error > warning > dirty, the same priority the editor's
            // NavigatePanel icon uses (an exclamation triangle beats the shine).
            // `badge` is the preferred representation (the client picks
            // icons/{icon}-{badge}.svg); `iconColor` remains for clients that
            // do not ship those assets.
            string? iconColor = null;
            string? badge = null;
            if (project.FindFile(uri) is InMemoryFile parsedFile)
            {
                switch (parsedFile.HighestDiagnosticSeverity())
                {
                    case SystemVerilogSeverity.Error:
                        iconColor = "errorForeground";
                        badge = "error";
                        break;
                    case SystemVerilogSeverity.Warning:
                        iconColor = "editorWarning.foreground";
                        badge = "warning";
                        break;
                    default:
                        // no diagnostics: fall back to the unsaved-edits badge
                        if (parsedFile.IsDirty) badge = "dirty";
                        break;
                }
            }

            // The icon name mirrors the editor's NavigatePanel: a SystemVerilog
            // document, a Verilog document or a header, chosen by extension.
            // The client maps it onto the plugin's own SVG assets. The rule is
            // shared with the instance nodes so a file and the instances it
            // declares cannot end up with different glyphs.
            string iconName = InMemoryFile.ResolveDocumentIconName(path);

            nodes.Add(new HierarchyNode
            {
                Label = name,
                Uri = uri,
                Kind = HierarchyNodeKind.File,
                Detail = GetRelativePath(project, path) ?? name,
                HasChildren = hasChildren,
                Icon = iconName,
                Badge = badge,
                IconColor = iconColor,
                ContextValue = "rtlFile",
                Collapsible = hasChildren ? "collapsed" : "none",
                Tooltip = uri,
                FsPath = path,
                DirPath = Path.GetDirectoryName(path),
                ExpandToken = hasChildren ? ExpandToken.ForFile(uri) : null,
            });
        }

        nodes.Sort((a, b) =>
        {
            // folders first, then files, each alphabetically
            bool aFolder = a.Kind == HierarchyNodeKind.Folder;
            bool bFolder = b.Kind == HierarchyNodeKind.Folder;
            if (aFolder != bFolder) return aFolder ? -1 : 1;
            return string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase);
        });
        return nodes;
    }

    /// <summary>
    /// Directory names whose contents are build output / VCS metadata and are
    /// never shown in the tree.
    /// </summary>
    private static readonly HashSet<string> SkippedDirectoryNames =
        new(StringComparer.OrdinalIgnoreCase)
        { "obj", "bin", "publish", "node_modules", ".git", ".svn", ".hg" };

    /// <summary>
    /// Registers the single folder name that <paramref name="relativePath"/>
    /// contributes to the listing of <paramref name="folderPath"/>: the path
    /// segment directly below <paramref name="folderPath"/> on this file's
    /// branch (so "src/rtl/x.sv" contributes "rtl" to the listing of "src", and
    /// "src" to the listing of the workspace root).
    ///
    /// <para>
    /// Files that do not live under <paramref name="folderPath"/> contribute
    /// nothing: walking up without this prefix check made a file in
    /// "src/rtl" advertise a bogus "src" child when the expanded folder was
    /// "src/tb".
    /// </para>
    /// </summary>
    private static void AddChildFolder(string relativePath, string folderPath, SortedSet<string> folders)
    {
        string prefix = string.IsNullOrEmpty(folderPath) ? string.Empty : folderPath + "/";
        if (!relativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return;

        string remainder = relativePath.Substring(prefix.Length);
        int slash = remainder.IndexOf('/');
        if (slash <= 0) return;   // the file sits directly in folderPath: no sub-folder

        folders.Add(remainder.Substring(0, slash));
    }

    /// <summary>
    /// Parent folder of a workspace-relative path in '/'-separated form, or
    /// null when the path is directly under the workspace root.
    /// </summary>
    private static string? GetParentFolder(string relativePath)
    {
        int index = relativePath.LastIndexOf('/');
        return index <= 0 ? null : relativePath.Substring(0, index);
    }

    /// <summary>
    /// Parses the level a <c>rtl/hierarchy</c> request just listed from the
    /// previous parse, and pushes the result.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is the second half of the expand.</b> The listing
    /// (<see cref="BuildFileNodes"/>) deliberately never parses, so the request
    /// answers in milliseconds; this runs afterwards, parses what that level
    /// needs, rebuilds it, and lets the usual
    /// <c>rtl/hierarchyInvalidated</c> push make the client re-ask.
    /// </para>
    /// <para>
    /// It runs through the same walk phase 1 uses
    /// (<see cref="InMemorySystemVerilogCore.MaterializeHierarchyLevel"/>), so the
    /// level it produces is exactly the one the listing would have produced - it
    /// cannot invent nodes.
    /// </para>
    /// <para>
    /// Cancellation is shared with the walk (<see cref="InMemorySystemVerilogCore.StartHierarchyWalk"/>
    /// uses the same key), so clicking around a tree does not pile these up.
    /// </para>
    /// </remarks>
    private void ScheduleLevelParse(InMemoryFile file, IReadOnlyList<string> instancePath)
    {
        InMemorySystemVerilogCore.HierarchyWalkRoot root = new()
        {
            Uri = file.Id,
            InstancePath = instancePath,
        };
        _core.ReparseLevelInBackground(file, root, CancellationToken.None);
    }

    /// <summary>
    /// Children of the node addressed by <paramref name="instancePath"/> inside
    /// <paramref name="file"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The parse is NOT started here.</b> Listing an instance's children
    /// requires its own parameter-overridden parse, which on a large module takes
    /// long enough that the user sees the expand do nothing. So this lists what
    /// the item already has - nothing, on a first expand - answers immediately,
    /// and schedules the parse (<see cref="ScheduleLevelParse"/>); the parse then
    /// pushes <c>rtl/hierarchyInvalidated</c> and the client re-asks for the real
    /// children.
    /// </para>
    /// <para>
    /// The shape of the answer does not change: the client gets a node list
    /// either way. What changes is that it gets it in milliseconds instead of
    /// after the whole module parsed.
    /// </para>
    /// </remarks>
    private List<HierarchyNode> BuildFileNodes(InMemoryFile file, IReadOnlyList<string> instancePath)
    {
        // The editor's NavigatePanel update code resolves the children of the
        // node being expanded (an empty path means "the first level of this
        // file"), so the tree is built lazily exactly like the editor's.
        List<HierarchyNode> result = new();
        foreach (HierarchyNodeDescriptor child
                 in file.GetHierarchyChildrenFromCurrentParse(instancePath))
        {
            result.Add(new HierarchyNode
            {
                Label = child.Label,
                Kind = HierarchyNodeKind.Instance,
                Detail = child.Detail,
                Uri = child.Uri,
                StartLine = child.StartLine,
                StartCharacter = child.StartCharacter,
                HasChildren = child.HasChildren,
                // presentation metadata: the client only maps it onto the
                // VS Code TreeItem (no derivation on the client side). The
                // icon comes from the descriptor: the document icon of the
                // file declaring the instantiated block (the editor draws an
                // instance with VerilogFileNode.GetIcon), or "package" /
                // "header" for those node kinds. The colour flags files with
                // errors / warnings.
                // The descriptor always answers (ResolveTreeNodeIcon falls back
                // to "file" for an unknown extension), so this default only
                // guards against a future descriptor that omits the icon.
                Icon = child.Icon ?? "file",
                Badge = child.Badge,
                IconColor = child.IconColor,
                // Semantic label colour: set for a node whose instantiation
                // resolves into another project (`// @project <name>`). The
                // client maps it onto its own theme colour, so no colour name
                // crosses the wire.
                LabelStyle = child.LabelStyle,
                ContextValue = "rtlInstance",
                Collapsible = child.HasChildren ? "collapsed" : "none",
                Tooltip = string.IsNullOrEmpty(child.Detail)
                    ? child.InstancePath
                    : $"{child.InstancePath}  ({child.Detail})",
                InstancePath = child.InstancePath,
                // the client echoes this back in rtl/reparse so the server can
                // parse the document AS this instance (parameter overrides
                // applied), matching what the editor shows when the node is
                // selected
                InstancePathSegments = child.InstancePathSegments.Count > 0
                    ? new List<string>(child.InstancePathSegments)
                    : null,
                ParentUri = child.ParentUri,
                FsPath = child.FsPath,
                DirPath = child.DirPath,
                // opaque token for the next expansion (null for leaves). The
                // token addresses the chain inside the file the expansion was
                // requested on (ExpandUri = the chain's base, NOT the immediate
                // parent), which is not the file the node opens on click
                // (Uri = the instantiated module's own source).
                ExpandToken = child.HasChildren && !string.IsNullOrEmpty(child.ExpandUri)
                    ? ExpandToken.ForInstance(child.ExpandUri!, child.InstancePathSegments)
                    : null,
            });
        }
        return result;
    }

    /// <summary>
    /// Workspace-relative path of an absolute file path, for the tree node
    /// description (falls back to the file name when no workspace root matches).
    /// </summary>
    private static string? GetRelativePath(InMemoryProject project, string absolutePath)
    {
        foreach (string root in project.WorkspaceRoots)
        {
            string normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (absolutePath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return absolutePath.Substring(normalizedRoot.Length)
                    .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Replace(Path.DirectorySeparatorChar, '/');
            }
        }
        return null;
    }

    // ---------------------- diagnostics push ----------------------

    /// <summary>
    /// Asks the client to re-run its semantic-token provider.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why a push is the only way.</b> A client asks for semantic tokens when
    /// the TEXT changes. <c>rtl/reparse</c> re-parses the SAME text with a
    /// different building block selected, so the client has no reason to ask
    /// again - and the colours of the previous selection stay on screen. This
    /// notification is LSP's "ask me again".
    /// </para>
    /// <para>
    /// The client re-runs the provider for the editors it is showing, so the
    /// scope is "whatever is visible"; the server does not name a document
    /// because the notification carries no parameters in the protocol.
    /// </para>
    /// <para>
    /// A no-op until the host injects a <see cref="NotificationSender"/>, so the
    /// tests and the headless hosts are unaffected.
    /// </para>
    /// </remarks>
    private void PushSemanticTokensRefresh()
    {
        Action<LspMessage>? sender = NotificationSender;
        if (sender == null) return;

        sender(new LspMessage { Method = "semanticTokens/refresh" });
    }

    /// <summary>
    /// Tells the user something the row could not do, through
    /// <c>window/showMessage</c>.
    /// </summary>
    /// <param name="message">The text to show.</param>
    /// <param name="warning">
    /// <c>true</c> for a warning, <c>false</c> for information. Errors are not
    /// raised from a menu row: nothing the user did is wrong, the tree is simply
    /// out of date.
    /// </param>
    /// <remarks>
    /// <b>Why a notification and not only the log.</b> The Parse Log is an output
    /// channel that stays closed until the user opens it, so a row that only logs
    /// its refusal looks like a row that did nothing. This is the same reasoning
    /// that put a menu row's text into a read-only document instead of the log.
    /// </remarks>
    private void ShowUserMessage(string message, bool warning)
    {
        Action<LspMessage>? sender = NotificationSender;
        if (sender == null) return;

        sender(new LspMessage
        {
            Method = "window/showMessage",
            Params = new { type = warning ? 2 : 3, message = "SystemVerilog: " + message },
        });
    }

    /// <summary>
    /// Publishes the document's diagnostics to the client as a
    /// <c>textDocument/publishDiagnostics</c> notification. A no-op until
    /// the host injects a <see cref="NotificationSender"/>.
    /// </summary>
    private void PushDiagnostics(InMemoryProject project, string uri)
    {
        Action<LspMessage>? sender = NotificationSender;
        if (sender == null) return;

        List<Diagnostic> diagnostics = new();
        if (project.FindFile(uri) is InMemoryFile file)
        {
            ISystemVerilogDocument? doc = project.GetDocument(file);
            if (doc != null)
            {
                foreach (ISystemVerilogDiagnostic d in doc.Diagnostics)
                {
                    diagnostics.Add(new Diagnostic
                    {
                        Range = ToLspRange(file, d.Range),
                        Severity = d.Severity switch
                        {
                            SystemVerilogSeverity.Error => 1,
                            SystemVerilogSeverity.Warning => 2,
                            SystemVerilogSeverity.Information => 3,
                            _ => 4,
                        },
                        Message = d.Message,
                        Code = d.Code,
                    });
                }
            }
        }
        sender(new LspMessage
        {
            Method = "textDocument/publishDiagnostics",
            Params = new PublishDiagnosticsParams
            {
                // <b>The NORMALIZED uri, not the caller's spelling.</b> The client
                // matches this notification against the uri it is showing, and
                // that uri is the one VS Code reports - a lower-case, percent-
                // encoded drive letter (`file:///d%3A/dir/x.sv`) on Windows.
                // Publishing the caller's spelling is fine when the caller
                // already sent a normalized uri, but a re-parse path that
                // resolved the path itself publishes `file:///D:/dir/x.sv`, and
                // the client then drops the notification as "another file" -
                // which is why the Messages pane followed a hierarchy click but
                // not an edit.
                Uri = NormalizeUri(uri),
                Diagnostics = diagnostics,
            },
        });
    }

    /// <summary>
    /// Pushes <c>rtl/hierarchyInvalidated</c> so the client redraws the RTL
    /// Hierarchy tree without waiting for the user to press refresh.
    ///
    /// <para>
    /// This is a non-standard notification (vendor prefix <c>rtl/</c>, like
    /// <c>rtl/hierarchy</c> / <c>rtl/reparse</c>), so the standard LSP surface
    /// is untouched. The client only has to redraw: the tree is fetched lazily
    /// per expanded node, so no payload is needed here.
    /// </para>
    ///
    /// <para>
    /// Called from the message loop (didSave / watched files / workspace folder
    /// changes), so the writer is only ever used from the single LSP loop and
    /// no interleaving can occur. A no-op until the host injects
    /// <see cref="NotificationSender"/>.
    /// </para>
    /// </summary>
    private void PushHierarchyInvalidated(
        string reason,
        string? expandToken = null,
        string? parentExpandToken = null,
        bool progress = false,
        List<FoldRangeDto>? foldRanges = null)
    {
        Action<LspMessage>? sender = NotificationSender;
        if (sender == null) return;

        // <b>Progress is throttled; completion is not.</b> A scan or a walk
        // announces every batch, and each push makes the client re-ask for the
        // expanded nodes - so an unthrottled progress push turns a large
        // workspace into a request storm. The COMPLETION push must go out
        // immediately: delaying it is what made the tree appear to catch up only
        // after everything had finished.
        if (progress && !ShouldPushProgress(reason)) return;

        sender(new LspMessage
        {
            Method = "rtl/hierarchyInvalidated",
            Params = new HierarchyInvalidatedParams
            {
                Reason = reason,
                ExpandToken = expandToken,
                ParentExpandToken = parentExpandToken,
                Progress = progress,
                FoldRanges = foldRanges,
            },
        });
    }

    /// <summary>
    /// How often a <c>progress</c> push may be sent. Completion pushes are never
    /// rate limited.
    /// </summary>
    /// <remarks>
    /// <b>Measured against the client, not the server.</b> Each push makes the
    /// client re-fetch every expanded node, and the fetch is a round trip - so a
    /// scan of a large checkout produced more requests than files. 100 ms keeps
    /// the tree visibly filling in (ten updates a second reads as continuous)
    /// while bounding the requests to ten a second however big the workspace is.
    /// </remarks>
    private static readonly TimeSpan ProgressPushInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>The last time a progress push was sent, per reason.</summary>
    private readonly Dictionary<string, long> _lastProgressPush = new(StringComparer.Ordinal);

    /// <summary>
    /// True when a progress push is due. The LAST one of a phase is not special:
    /// the phase's completion push (which is not <c>progress</c>) is what carries
    /// the final state.
    /// </summary>
    private bool ShouldPushProgress(string reason)
    {
        long now = Environment.TickCount64;
        lock (_lastProgressPush)
        {
            if (_lastProgressPush.TryGetValue(reason, out long last)
                && now - last < (long)ProgressPushInterval.TotalMilliseconds)
            {
                return false;
            }
            _lastProgressPush[reason] = now;
            return true;
        }
    }

    // ---------------------- helpers ----------------------

    private bool TryGetFileAndIndex(JsonElement parameters, out ISystemVerilogFile file, out int index)
    {
        file = null!;
        index = 0;
        if (!parameters.TryGetProperty("textDocument", out var td)) return false;
        if (!td.TryGetProperty("uri", out var uriProp)) return false;
        string uri = NormalizeUri(uriProp.GetString() ?? string.Empty);
        if (!parameters.TryGetProperty("position", out var pos)) return false;

        InMemoryProject project = GetOrCreateProjectForUri(uri);
        ISystemVerilogFile? found = project.FindFile(uri);
        if (found == null) return false;

        int line = pos.TryGetProperty("line", out var lineProp) ? lineProp.GetInt32() : 0;
        int character = pos.TryGetProperty("character", out var charProp) ? charProp.GetInt32() : 0;
        int lineStart = found.CodeDocument.GetLineStartIndex(line);
        index = lineStart + character;

        // LSP positions are UTF-16 code-unit based, the same as .NET string
        // indices, so character maps 1:1. Clamp to the end of the line so a
        // caret parked at the end of a line (or beyond it) resolves to the
        // last word on the line instead of skipping into the next line.
        int lineLength = found.CodeDocument.GetLineLength(line);
        int lineEnd = lineStart + lineLength;
        if (index > lineEnd) index = lineEnd;
        if (index > found.CodeDocument.Length) index = found.CodeDocument.Length;

        // If the caret sits just after the last character of a word (the
        // usual editor caret position), step back so TryGetWord finds it.
        SystemVerilogCore.Documents.EditableTextDocument doc = found.CodeDocument;
        if ((index >= doc.Length || !char.IsLetterOrDigit(doc.GetCharAt(index))) && index > 0
            && (char.IsLetterOrDigit(doc.GetCharAt(index - 1)) || doc.GetCharAt(index - 1) == '_' || doc.GetCharAt(index - 1) == '$'))
        {
            index--;
        }

        file = found;
        return true;
    }

    /// <summary>
    /// Returns the project that owns <paramref name="uri"/>.
    ///
    /// <para>
    /// Each workspace folder is its own project, so a file is attributed to the
    /// project whose root contains it. Falls back to the first workspace root
    /// (or a default project when no root is known yet) so a request for an
    /// untitled buffer still resolves.
    /// </para>
    /// </summary>
    private InMemoryProject GetOrCreateProjectForUri(string uri)
    {
        string? absolutePath = UriToAbsolutePath(uri);
        InMemoryProject? owner = _core.FindProjectForPath(absolutePath);
        if (owner != null) return owner;

        // A file outside every workspace folder belongs to NO workspace. It
        // must not be attached to one of them: a project's name space holds
        // only the declarations below its own root, and putting a foreign file
        // there would make its modules visible from that workspace without
        // `// @project`. A rootless project keeps the parse result reachable
        // (diagnostics, colours, definition) without joining a name space.
        return _core.GetOrphanProject();
    }

    /// <summary>
    /// The project a hierarchy node belongs to.
    ///
    /// <para>
    /// A folder / file / instance node is answered from the project that owns
    /// it, because a project's name spaces hold only the declarations of the
    /// files below its own root. The token carries that project; a token
    /// without one (an old client, or the workspace top level) falls back to
    /// the first open root.
    /// </para>
    /// </summary>
    private InMemoryProject ResolveProjectForHierarchy(ExpandToken.Payload? token)
    {
        // A file / instance token names the document, which is enough to find
        // the owning project (the same rule every other request uses).
        if (!string.IsNullOrEmpty(token?.Uri))
        {
            string uri = NormalizeUri(token!.Uri!);
            string? absolutePath = UriToAbsolutePath(uri);
            InMemoryProject? owner = _core.FindProjectForPath(absolutePath);
            if (owner != null) return owner;
        }

        // A folder token names its project directly.
        if (!string.IsNullOrEmpty(token?.ProjectId))
        {
            InMemoryProject? byId = _core.FindProjectByName(token!.ProjectId);
            if (byId != null) return byId;
        }

        // A folder path that is an absolute root identifies its project too.
        if (!string.IsNullOrEmpty(token?.FolderPath) && Path.IsPathRooted(token!.FolderPath!))
        {
            InMemoryProject? owner = _core.FindProjectForPath(token.FolderPath);
            if (owner != null) return owner;
        }

        if (_workspaceRoots.Count > 0) return _core.GetOrCreateProjectForRoot(_workspaceRoots[0]);
        return _core.GetOrCreateProject("default");
    }

    /// <summary>
    /// The document version carried by a <c>textDocument</c> object, or 0 when
    /// the client did not send one.
    ///
    /// <para>
    /// The version is stored on the buffer so cached parse results can be
    /// validated against it: an instance parsed with parameter overrides stays
    /// valid only while the source text is unchanged, and the version is the
    /// client's own counter for that text.
    /// </para>
    /// </summary>
    private static ulong ReadDocumentVersion(JsonElement textDocument)
    {
        if (!textDocument.TryGetProperty("version", out JsonElement version)) return 0;
        return version.ValueKind switch
        {
            JsonValueKind.Number => version.TryGetUInt64(out ulong value) ? value : 0,
            JsonValueKind.String => ulong.TryParse(version.GetString(), out ulong parsed) ? parsed : 0,
            _ => 0,
        };
    }

    private static Location ToLocation(ISystemVerilogFile file, SystemVerilogRange range)
    {
        return new Location
        {
            Uri = file.Id,
            Range = ToLspRange(file, range),
        };
    }

    private static LspRange ToLspRange(ISystemVerilogFile file, SystemVerilogRange range)
    {
        SystemVerilogCore.Documents.EditableTextDocument doc = file.CodeDocument;
        int startLine = doc.GetLineAt(range.StartIndex);
        int startCol = range.StartIndex - doc.GetLineStartIndex(startLine);
        int endIndex = range.EndIndex;
        if (endIndex > doc.Length) endIndex = doc.Length;
        int endLine = doc.GetLineAt(endIndex);
        int endCol = endIndex - doc.GetLineStartIndex(endLine);
        return new LspRange
        {
            Start = new LspPosition { Line = startLine, Character = startCol },
            End = new LspPosition { Line = endLine, Character = endCol },
        };
    }
}

// ---------------------- LSP DTOs (subset) ----------------------

public sealed class InitializeResult
{
    [JsonPropertyName("capabilities")] public ServerCapabilities Capabilities { get; set; } = new();
    [JsonPropertyName("serverInfo")] public ServerInfo ServerInfo { get; set; } = new();
}

public sealed class ServerCapabilities
{
    [JsonPropertyName("textDocumentSync")] public TextDocumentSyncOptions? TextDocumentSync { get; set; }
    [JsonPropertyName("hoverProvider")] public bool HoverProvider { get; set; }
    [JsonPropertyName("definitionProvider")] public bool DefinitionProvider { get; set; }
    [JsonPropertyName("referencesProvider")] public bool ReferencesProvider { get; set; }
    [JsonPropertyName("documentSymbolProvider")] public bool DocumentSymbolProvider { get; set; }
    [JsonPropertyName("completionProvider")] public CompletionCapability? CompletionProvider { get; set; }
    [JsonPropertyName("semanticTokensProvider")] public SemanticTokensCapability? SemanticTokensProvider { get; set; }

    // ---- standard LSP features wired but not implemented yet ----
    [JsonPropertyName("documentFormattingProvider")] public bool DocumentFormattingProvider { get; set; }
    [JsonPropertyName("documentRangeFormattingProvider")] public bool DocumentRangeFormattingProvider { get; set; }
    [JsonPropertyName("renameProvider")] public bool RenameProvider { get; set; }
    [JsonPropertyName("codeActionProvider")] public bool CodeActionProvider { get; set; }
    [JsonPropertyName("codeLensProvider")] public CodeLensCapability? CodeLensProvider { get; set; }
    [JsonPropertyName("signatureHelpProvider")] public SignatureHelpCapability? SignatureHelpProvider { get; set; }
    [JsonPropertyName("inlayHintProvider")] public bool InlayHintProvider { get; set; }
    [JsonPropertyName("declarationProvider")] public bool DeclarationProvider { get; set; }
    [JsonPropertyName("typeDefinitionProvider")] public bool TypeDefinitionProvider { get; set; }
    [JsonPropertyName("implementationProvider")] public bool ImplementationProvider { get; set; }
    [JsonPropertyName("documentHighlightProvider")] public bool DocumentHighlightProvider { get; set; }
    [JsonPropertyName("foldingRangeProvider")] public bool FoldingRangeProvider { get; set; }
    [JsonPropertyName("selectionRangeProvider")] public bool SelectionRangeProvider { get; set; }
    [JsonPropertyName("documentLinkProvider")] public DocumentLinkCapability? DocumentLinkProvider { get; set; }
    [JsonPropertyName("workspaceSymbolProvider")] public bool WorkspaceSymbolProvider { get; set; }
    [JsonPropertyName("executeCommandProvider")] public ExecuteCommandCapability? ExecuteCommandProvider { get; set; }
}

public sealed class CodeLensCapability
{
    [JsonPropertyName("resolveProvider")] public bool ResolveProvider { get; set; }
}

public sealed class SignatureHelpCapability
{
    [JsonPropertyName("triggerCharacters")] public List<string>? TriggerCharacters { get; set; }
    [JsonPropertyName("retriggerCharacters")] public List<string>? RetriggerCharacters { get; set; }
}

public sealed class DocumentLinkCapability
{
    [JsonPropertyName("resolveProvider")] public bool ResolveProvider { get; set; }
}

public sealed class ExecuteCommandCapability
{
    [JsonPropertyName("commands")] public List<string> Commands { get; set; } = new();
}

public sealed class CompletionCapability
{
    [JsonPropertyName("triggerCharacters")] public List<string>? TriggerCharacters { get; set; }
    [JsonPropertyName("resolveProvider")] public bool ResolveProvider { get; set; }
}

public sealed class CompletionList
{
    [JsonPropertyName("isIncomplete")] public bool IsIncomplete { get; set; }
    [JsonPropertyName("items")] public List<CompletionItem> Items { get; set; } = new();
}

public sealed class CompletionItem
{
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    /// <summary>LSP CompletionItemKind (3=Function, 6=Variable, 9=Module, 14=Keyword).</summary>
    [JsonPropertyName("kind")] public int Kind { get; set; }
    [JsonPropertyName("detail")] public string? Detail { get; set; }
    /// <summary>Text inserted on accept. Omitted when it equals the label.</summary>
    [JsonPropertyName("insertText")] public string? InsertText { get; set; }
    /// <summary>LSP InsertTextFormat (1=PlainText, 2=Snippet).</summary>
    [JsonPropertyName("insertTextFormat")] public int? InsertTextFormat { get; set; }
}

public sealed class TextDocumentSyncOptions
{
    [JsonPropertyName("openClose")] public bool OpenClose { get; set; }
    [JsonPropertyName("change")] public TextDocumentSyncKind Change { get; set; }
}

public enum TextDocumentSyncKind { None = 0, Full = 1, Incremental = 2 }

public sealed class ServerInfo
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("version")] public string? Version { get; set; }
}

public sealed class Location
{
    [JsonPropertyName("uri")] public string Uri { get; set; } = string.Empty;
    [JsonPropertyName("range")] public LspRange Range { get; set; } = new();
}

public sealed class LspRange
{
    [JsonPropertyName("start")] public LspPosition Start { get; set; } = new();
    [JsonPropertyName("end")] public LspPosition End { get; set; } = new();
}

public sealed class LspPosition
{
    [JsonPropertyName("line")] public int Line { get; set; }
    [JsonPropertyName("character")] public int Character { get; set; }
}

public sealed class DocumentSymbol
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("kind")] public SymbolKind Kind { get; set; }
    [JsonPropertyName("range")] public LspRange Range { get; set; } = new();
    [JsonPropertyName("selectionRange")] public LspRange SelectionRange { get; set; } = new();
    [JsonPropertyName("children")] public List<DocumentSymbol>? Children { get; set; }
}

public enum SymbolKind
{
    File = 1, Module = 2, Namespace = 3, Package = 4, Class = 5, Method = 6,
    Property = 7, Field = 8, Constructor = 9, Enum = 10, Interface = 11,
    Function = 12, Variable = 13, Constant = 14, String = 15, Number = 16,
}

public sealed class Hover
{
    [JsonPropertyName("contents")] public MarkupContent Contents { get; set; } = new();
    [JsonPropertyName("range")] public LspRange? Range { get; set; }
}

public sealed class PublishDiagnosticsParams
{
    [JsonPropertyName("uri")] public string Uri { get; set; } = string.Empty;
    [JsonPropertyName("diagnostics")] public List<Diagnostic> Diagnostics { get; set; } = new();
}

/// <summary>
/// Body of the <c>rtl/hierarchyInvalidated</c> notification: which part of the
/// tree changed.
/// </summary>
/// <remarks>
/// <para>
/// <b>A payload, not just a reason.</b> The client used to redraw the ROOT and
/// every expanded node for any push, so a level that landed deep in one branch
/// made the whole visible tree re-fetch - and the user could not tell which
/// node the server had actually finished.
/// </para>
/// <para>
/// <b>The addressing is the tree's own</b> (<c>expandToken</c>, the same opaque
/// token <c>rtl/hierarchy</c> returns), so the client compares tokens instead of
/// re-deriving an instance path. <see cref="ExpandToken"/> names the node whose
/// CHILDREN are now known; <see cref="ParentExpandToken"/> names the node whose
/// child list changed (a sibling appeared or disappeared). A client that has
/// neither expanded ignores the push for that node.
/// </para>
/// <para>
/// <b>Absent tokens mean "everything".</b> A workspace scan, a save and a
/// project change are not about one branch, and a client that receives a push
/// without a token must still redraw - so the absence is the wide case, never
/// "nothing".
/// </para>
/// </remarks>
public sealed class HierarchyInvalidatedParams
{
    /// <summary>Why the server pushed (informational; shown in the client log).</summary>
    [JsonPropertyName("reason")] public string? Reason { get; set; }

    /// <summary>
    /// Expand token of the node whose CHILDREN are now materialised, or null
    /// when the push is not about one node.
    /// </summary>
    [JsonPropertyName("expandToken")] public string? ExpandToken { get; set; }

    /// <summary>
    /// Expand token of the node whose CHILD LIST changed (a node appeared or
    /// disappeared under it), or null.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="ExpandToken"/> because the two are different
    /// questions: "the children of this node are now parsed" and "the set of
    /// children under this node is different". A client redraws the token it
    /// has expanded, which may be either.
    /// </remarks>
    [JsonPropertyName("parentExpandToken")] public string? ParentExpandToken { get; set; }

    /// <summary>
    /// True while the server is still working (a scan / index / walk in
    /// progress), so a client may coalesce these pushes more aggressively.
    /// </summary>
    /// <remarks>
    /// <b>Progress is coalescible; completion is not.</b> A client that batches
    /// progress notifications must flush the completion immediately, or the
    /// final state waits for the next tick of its timer - the reported "the tree
    /// only catches up after the parse finished".
    /// </remarks>
    [JsonPropertyName("progress")] public bool Progress { get; set; }

    /// <summary>
    /// Blocks the editor should FOLD because they are not the one the document
    /// is now shown as; null when this push says nothing about folding.
    /// </summary>
    /// <remarks>
    /// <b>It travels with the push because the reply precedes the parse.</b> The
    /// click is answered immediately (the parse runs in the background, so the
    /// message loop keeps serving other requests) and the fold ranges only exist
    /// once the parse landed - so the reply cannot carry them. The client
    /// performs them when this notification arrives, which is the same moment it
    /// re-asks for the tree.
    /// </remarks>
    [JsonPropertyName("foldRanges")] public List<FoldRangeDto>? FoldRanges { get; set; }
}

/// <summary>
/// Body of the <c>rtl/theme</c> request: the semantic-token colour rules
/// (token type → "#RRGGBB") plus the legend the client must use.
/// </summary>
public sealed class ThemeResult
{
    [JsonPropertyName("rules")] public Dictionary<string, string> Rules { get; set; } = new();
    [JsonPropertyName("tokenTypes")] public List<string> TokenTypes { get; set; } = new();

    /// <summary>
    /// Tone name → <c>#RRGGBB</c>, for the server-described UI (<c>rtl/ui/*</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A <see cref="SystemVerilogCore.Ui.UiText"/> can carry a
    /// <see cref="SystemVerilogCore.Ui.UiText.Tone"/> - the parser's palette
    /// slot for one run - and a webview cannot read
    /// <c>editor.semanticTokenColorCustomizations</c>, so the same palette has to
    /// travel a second time. Sending it here keeps ONE source: the values come
    /// from <c>VerilogColorPalette</c>, the same table <see cref="Rules"/> is
    /// built from.
    /// </para>
    /// <para>
    /// <b>Why not let the client hard-code it.</b> The webview's palette would
    /// then be a second copy of <c>CodeDrawStyle</c>, and a palette change would
    /// recolour the editor and not the form. The keys are the
    /// <c>VerilogColorType</c> member names in camelCase, which is exactly what
    /// <see cref="SystemVerilogCore.Ui.UiText.Tone"/> serialises to, so a
    /// renderer looks the tone up with no mapping.
    /// </para>
    /// </remarks>
    [JsonPropertyName("tones")] public Dictionary<string, string> Tones { get; set; } = new();
}

public sealed class Diagnostic
{
    [JsonPropertyName("range")] public LspRange Range { get; set; } = new();
    [JsonPropertyName("severity")] public int Severity { get; set; }
    [JsonPropertyName("code")] public string? Code { get; set; }
    [JsonPropertyName("source")] public string? Source { get; set; } = "SystemVerilogLanguageServer";
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
}

public sealed class SemanticTokensCapability
{
    [JsonPropertyName("legend")] public SemanticTokensLegend Legend { get; set; } = new();
    [JsonPropertyName("full")] public bool Full { get; set; }
    [JsonPropertyName("range")] public bool Range { get; set; }
}

public sealed class SemanticTokensLegend
{
    [JsonPropertyName("tokenTypes")] public List<string> TokenTypes { get; set; } = new();
    [JsonPropertyName("tokenModifiers")] public List<string> TokenModifiers { get; set; } = new();
}

public sealed class SemanticTokens
{
    [JsonPropertyName("data")] public List<int> Data { get; set; } = new();
}

public sealed class MarkupContent
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "plaintext";
    [JsonPropertyName("value")] public string Value { get; set; } = string.Empty;
}

// ---------------------- DTOs for the not-yet-implemented features ----------------------
// The handlers in LspHandler.Unimplemented.cs return empty collections of these
// types, so the wire shape is already correct when the implementation lands.

public sealed class TextEdit
{
    [JsonPropertyName("range")] public LspRange Range { get; set; } = new();
    [JsonPropertyName("newText")] public string NewText { get; set; } = string.Empty;
}

public sealed class CodeAction
{
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("kind")] public string? Kind { get; set; }
    [JsonPropertyName("diagnostics")] public List<Diagnostic>? Diagnostics { get; set; }
    [JsonPropertyName("edit")] public WorkspaceEdit? Edit { get; set; }
}

public sealed class WorkspaceEdit
{
    [JsonPropertyName("changes")] public Dictionary<string, List<TextEdit>>? Changes { get; set; }
}

public sealed class PrepareRenameResult
{
    [JsonPropertyName("range")] public LspRange Range { get; set; } = new();
    [JsonPropertyName("placeholder")] public string? Placeholder { get; set; }
}

public sealed class CodeLens
{
    [JsonPropertyName("range")] public LspRange Range { get; set; } = new();
    [JsonPropertyName("command")] public Command? Command { get; set; }
}

public sealed class Command
{
    [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    [JsonPropertyName("command")] public string CommandName { get; set; } = string.Empty;
    [JsonPropertyName("arguments")] public List<object>? Arguments { get; set; }
}

public sealed class SignatureHelp
{
    [JsonPropertyName("signatures")] public List<SignatureInformation> Signatures { get; set; } = new();
    [JsonPropertyName("activeSignature")] public int ActiveSignature { get; set; }
    [JsonPropertyName("activeParameter")] public int ActiveParameter { get; set; }
}

public sealed class SignatureInformation
{
    [JsonPropertyName("label")] public string Label { get; set; } = string.Empty;
    [JsonPropertyName("documentation")] public MarkupContent? Documentation { get; set; }
    [JsonPropertyName("parameters")] public List<ParameterInformation>? Parameters { get; set; }
}

public sealed class ParameterInformation
{
    [JsonPropertyName("label")] public string Label { get; set; } = string.Empty;
}

public sealed class InlayHint
{
    [JsonPropertyName("position")] public LspPosition Position { get; set; } = new();
    [JsonPropertyName("label")] public string Label { get; set; } = string.Empty;
    [JsonPropertyName("kind")] public int? Kind { get; set; }
}

public sealed class DocumentHighlight
{
    [JsonPropertyName("range")] public LspRange Range { get; set; } = new();
    [JsonPropertyName("kind")] public int? Kind { get; set; }
}

public sealed class FoldingRange
{
    [JsonPropertyName("startLine")] public int StartLine { get; set; }
    [JsonPropertyName("endLine")] public int EndLine { get; set; }
    [JsonPropertyName("kind")] public string? Kind { get; set; }
}

public sealed class SelectionRange
{
    [JsonPropertyName("range")] public LspRange Range { get; set; } = new();
    [JsonPropertyName("parent")] public SelectionRange? Parent { get; set; }
}

public sealed class DocumentLink
{
    [JsonPropertyName("range")] public LspRange Range { get; set; } = new();
    [JsonPropertyName("target")] public string? Target { get; set; }
}

public sealed class WorkspaceSymbol
{
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("kind")] public SymbolKind Kind { get; set; }
    [JsonPropertyName("location")] public Location Location { get; set; } = new();
}
