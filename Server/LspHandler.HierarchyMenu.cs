
using System.Text.Json;
using System.Threading;

namespace SystemVerilogLanguageServer.Server;

/// <summary>
/// <c>rtl/hierarchyMenu</c> — the RTL Hierarchy node menu as data, so the
/// extension can offer menu entries that are defined in C#.
///
/// <para>
/// VS Code declares <c>contributes.menus."view/item/context"</c> statically in
/// <c>package.json</c>, so a menu row written in C# could never appear unless
/// the client also knew about it. Instead the client registers ONE static
/// command ("Show Menu…") and this request answers which rows apply to the
/// selected node: adding an entry to
/// <c>CoreBridge.HierarchyMenuCatalog</c> (or from another plugin through
/// <c>HierarchyMenuCatalog.Register</c>) makes it show up with no client
/// change at all.
/// </para>
///
/// <para>
/// Params: <c>{ "kind": "instance", "uri": "file:///...", "label": "u_leaf",
/// "instancePath": "u_mid.u_leaf" }</c>. <c>uri</c> is the file the node opens
/// (for an instance, the instantiated module's source), so the server can
/// resolve the parse result the entry needs.
/// </para>
/// </summary>
public sealed partial class LspHandler
{
    /// <summary>
    /// Returns the menu rows that apply to the node described in
    /// <paramref name="parameters"/>.
    /// </summary>
    private object? HandleHierarchyMenu(JsonElement parameters, CancellationToken cancellationToken)
    {
        HierarchyMenuResultDto dto = new();

        string kind = ReadString(parameters, "kind") ?? string.Empty;
        if (string.IsNullOrEmpty(kind))
        {
            dto.Message = "no node kind given";
            return dto;
        }

        string? instancePath = ReadString(parameters, "instancePath");
        SystemVerilogCore.Documents.IVerilogSourceFile? file = ResolveHierarchyMenuFile(parameters);

        // The rows come from the catalog in SystemVerilogCore, and the builder
        // decides which of them apply to this node. The host only has to say
        // which node it is and (for the simulation row) how to collect the file
        // list, which walks the host's own item tree.
        SystemVerilogCore.Menus.NavigateNodeMenuContext context = new()
        {
            Kind = SystemVerilogCore.Menus.NavigateNodeMenuContext.KindFromName(kind),
            File = file,
            NodeLabel = ReadString(parameters, "label"),
            InstancePath = instancePath,
            ParentUri = ReadString(parameters, "parentUri"),
            InstancePathSegments = ReadInstancePathSegments(parameters),
            WorkspaceRelativePath = ReadString(parameters, "relativePath"),
            FsPath = ReadString(parameters, "fsPath"),
            DirPath = ResolveMenuDirPath(
                ReadString(parameters, "kind"), ReadString(parameters, "fsPath")),
            SimulationSetupText = BuildSimulationSetupText,
            ParseAllItemsText = ParseAllHierarchyItems,
        };

        SystemVerilogCore.Menus.NavigateNodeMenuBuilder.MenuResult result =
            SystemVerilogCore.Menus.NavigateNodeMenuBuilder.Build(
                context, SystemVerilogCore.Menus.HierarchyMenuCatalog.Hosts.VsCode);

        dto.Message = result.Message;
        foreach (SystemVerilogCore.Menus.NavigateNodeMenuBuilder.MenuEntry entry in result.Entries)
        {
            dto.Entries.Add(new HierarchyMenuEntryDto
            {
                Id = entry.Id,
                Label = entry.Label,
                Detail = entry.Detail,
                Enabled = entry.Enabled,
                Reason = entry.Reason,
                Group = entry.Group,
                Icon = entry.VsCodeIcon,
                ContributedByHost = entry.ContributedByHost,
            });
        }
        return dto;
    }

    /// <summary>
    /// Runs one menu entry for the node and returns what the client should
    /// show (text to display, a path to reveal, or text to copy).
    /// </summary>
    /// <summary>
    /// The catalog entry ids the client must register a VS Code command for.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Answered from the catalog at run time, not from a list in the client.</b>
    /// The extension used to hold a hand-written array of ids that a test
    /// compared against <c>HierarchyMenuCatalog</c>. That cannot cover a row a
    /// HOST adds: the wrapper contributes rows from its settings file, they are
    /// written into <c>package.json</c> so VS Code shows them, but the client had
    /// never registered their commands - so clicking one reported "command not
    /// found".
    /// </para>
    /// <para>
    /// The wrapper answers this too (it runs this same handler), so its own rows
    /// are included without the client knowing the wrapper exists.
    /// </para>
    /// </remarks>
    private object? HandleHierarchyMenuCommandIds(
        JsonElement parameters, CancellationToken cancellationToken)
    {
        return SystemVerilogCore.Menus.HierarchyMenuManifest.CommandIds();
    }

    private object? HandleHierarchyMenuInvoke(JsonElement parameters, CancellationToken cancellationToken)
    {
        string id = ReadString(parameters, "id") ?? string.Empty;
        if (string.IsNullOrEmpty(id))
        {
            return new HierarchyMenuInvokeResultDto { Message = "no menu id given" };
        }

        string? label = ReadString(parameters, "label");
        string? instancePath = ReadString(parameters, "instancePath");
        string? fsPath = ReadString(parameters, "fsPath");
        string? relativePath = ReadString(parameters, "relativePath");
        string? argument = ReadString(parameters, "argument");
        string? kind = ReadString(parameters, "kind");
        SystemVerilogCore.Documents.IVerilogSourceFile? file = ResolveHierarchyMenuFile(parameters);

        // The catalog is the single source of truth for both hosts, so the entry
        // is run through the shared builder (the editor calls the same method).
        SystemVerilogCore.Menus.NavigateNodeMenuContext context = new()
        {
            Kind = SystemVerilogCore.Menus.NavigateNodeMenuContext.KindFromName(kind),
            File = file,
            NodeLabel = label,
            InstancePath = instancePath,
            ParentUri = ReadString(parameters, "parentUri"),
            InstancePathSegments = ReadInstancePathSegments(parameters),
            WorkspaceRelativePath = relativePath,
            FsPath = fsPath,
            DirPath = ResolveMenuDirPath(kind, fsPath),
            SimulationSetupText = BuildSimulationSetupText,
            ParseAllItemsText = ParseAllHierarchyItems,
        };

        SystemVerilogCore.Menus.NavigateNodeMenuBuilder.InvokeResult result =
            SystemVerilogCore.Menus.NavigateNodeMenuBuilder.Invoke(id, context, argument);

        return new HierarchyMenuInvokeResultDto
        {
            Title = result.Title,
            Text = result.Text,
            // A row that answers with a form (the Property row) tells the client
            // WHICH form to open; the client then calls rtl/ui/open with that kind
            // and the node description it already holds. Same mechanism as the
            // auto-connect snippet, so the row needs no presentation of its own.
            FormKind = result.FormKind,
            Node = result.FormKind == null ? null : ToNodeDto(parameters, kind),
            ClipboardText = result.ClipboardText,
            Prompt = result.Prompt,
            Operation = ToOperationDto(result.Operation),
            Message = result.Message,
        };
    }

    /// <summary>
    /// Echoes the node description back to the client so it can pass it to
    /// <c>rtl/ui/open</c> unchanged.
    /// </summary>
    /// <remarks>
    /// The client already holds these values (it sent them), but echoing them
    /// keeps the two requests describing the same node by construction: the form
    /// is opened for exactly the node the menu was invoked on, not for whatever
    /// happens to be selected by the time the user clicks the row.
    /// </remarks>
    private static HierarchyMenuNodeDto ToNodeDto(JsonElement parameters, string? kind)
    {
        return new HierarchyMenuNodeDto
        {
            NodeKind = kind,
            Uri = ReadString(parameters, "uri"),
            Label = ReadString(parameters, "label"),
            InstancePath = ReadString(parameters, "instancePath"),
            RelativePath = ReadString(parameters, "relativePath"),
            FsPath = ReadString(parameters, "fsPath"),
        };
    }

    /// <summary>Maps the builder's operation onto the wire DTO.</summary>
    private static HierarchyMenuOperationDto? ToOperationDto(
        SystemVerilogCore.Menus.NavigateNodeMenuBuilder.ClientOperation? operation)
    {
        if (operation == null) return null;
        return new HierarchyMenuOperationDto
        {
            Kind = operation.Kind,
            Path = operation.Path,
            Content = operation.Content,
            Recursive = operation.Recursive,
        };
    }

    /// <summary>
    /// Resolves the plugin file the node belongs to. <c>uri</c> is the file the
    /// node opens (for an instance the instantiated module's source), so loading
    /// it from disk when it is not open keeps a node menu usable without having
    /// opened the file first.
    /// </summary>
    private SystemVerilogCore.Documents.IVerilogSourceFile? ResolveHierarchyMenuFile(JsonElement parameters)
    {
        string? uri = ReadString(parameters, "uri");
        if (string.IsNullOrEmpty(uri)) return null;

        string normalized = NormalizeUri(uri);
        InMemoryProject project = GetOrCreateProjectForUri(normalized);
        InMemoryFile? file = TryLoadFileFromDisk(project, normalized);
        if (file == null) return null;

        // NOTE: the whole-hierarchy parse the simulation setup needs is NOT done
        // here. This method runs for every node menu the user opens, and parsing
        // the design to the leaves for a menu would be wildly out of proportion.
        // It happens in BuildSimulationSetupText, which only runs when the user
        // actually invokes the row.

        // The parse result, name spaces and buffer live on this object, so both
        // the menu's "has it been parsed" gate and the simulation-setup
        // collector (SystemVerilogCore.Data.SimulationSetup) read it through the
        // contract.
        file.EnsureBuiltForResolve();
        return file;
    }

    /// <summary>
    /// The body of the "Simulation Setup (files)" row: the top module plus every
    /// file the simulator would compile, and the include paths.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The collector lives in <c>SystemVerilogCore.Data.SimulationSetup</c>, so
    /// the editor and VS Code report the same list rather than two
    /// implementations. The host supplies only the callback
    /// (<c>NavigateNodeMenuContext.SimulationSetupText</c>) because the row's
    /// text is a presentation choice.
    /// </para>
    /// <para>
    /// Instance nodes are passed as the instance file (not the base file),
    /// because only the instance parse carries the parameter overrides written
    /// at the instantiation - the same reason the editor passes
    /// <c>VerilogModuleInstance</c>.
    /// </para>
    /// </remarks>
    private string? BuildSimulationSetupText(
        SystemVerilogCore.Menus.NavigateNodeMenuContext context)
    {
        // The collector is SystemVerilogCore's now, so it takes the contract file
        // the menu carries - no narrowing to a host type.
        SystemVerilogCore.Documents.IVerilogSourceFile? file = context.File;
        if (file == null) return null;

        // ---- parse the SELECTED subtree, and nothing else -------------------
        // The collector walks the INSTANCE tree, and an instance node only has a
        // parse result once it has been expanded, so the levels below the
        // selection have to be parsed before the list is collected.
        //
        // <b>The selection is the scope.</b> This used to run the whole-design
        // walk, which parsed every other file of the workspace and every
        // unresolved reference before the collector even started - the reported
        // "Simulation Setup parses designs other than the selected one". What the
        // row needs is the subtree under the node the user right-clicked; the
        // workspace INDEX (already built) is what resolves the chain and lists
        // the levels, so nothing is re-scanned.
        //
        // The background walk is NOT a substitute (StartHierarchyWalk): it is
        // speculative, cancellable, yields to foreground requests and returns
        // immediately - none of which is compatible with "collect a complete
        // list for this node".
        InMemoryFile? memFile = file as InMemoryFile;
        if (memFile != null)
        {
            try
            {
                // <b>The workspace index has to be there before the chain is
                // resolved.</b> It is what says which module lives in which
                // file, so walking a selection before the scan / index pass has
                // finished finds nothing below it and the compile list comes
                // back with just the top file. The wait is bounded (see
                // AnalysisReadinessTimeout): past it the row answers with what
                // it has and says the answer may be short.
                bool settled = WaitForWorkspaceReady(
                    AnalysisReadinessTimeout, System.Threading.CancellationToken.None);

                int parsed = _core.WalkHierarchyAt(
                    memFile,
                    context.InstancePathSegments,
                    System.Threading.CancellationToken.None,
                    parseAllItems: false,
                    out string? message);

                if (!settled)
                {
                    SystemVerilogCore.Global.AppendLog(
                        "simulation setup: the workspace was still being prepared, so the list may be short",
                        SystemVerilogCore.LogColor.Warning);
                }

                if (parsed < 0)
                {
                    // <b>No answer, and the reason said out loud.</b> Falling
                    // back to the whole design would parse what the user did not
                    // select and answer a different question.
                    SystemVerilogCore.Global.AppendLog(
                        "simulation setup: " + (message ?? "the selected node could not be resolved"),
                        SystemVerilogCore.LogColor.Warning);
                    ShowUserMessage(
                        "Simulation Setup: " + (message ?? "the selected node could not be resolved"),
                        warning: true);
                    return null;
                }

                SystemVerilogCore.Global.AppendLog(
                    "simulation setup: parsed " + parsed
                        + " instance(s) below the selection in " + memFile.Id,
                    SystemVerilogCore.LogColor.Debug);

                if (_core.LastWalkTruncated)
                {
                    // The list below cannot be complete: say so instead of
                    // presenting it as the answer (the collector refuses to
                    // return a setup when it can see the walk was cut, but this
                    // is the walk's own fact and is worth reporting either way).
                    SystemVerilogCore.Global.AppendLog(
                        "simulation setup: the walk hit its depth cap, so the list below may be short",
                        SystemVerilogCore.LogColor.Warning);
                }
            }
            catch (Exception ex)
            {
                // A walk failure must not cost the whole row: the collector still
                // runs on what was parsed and reports the rest as unfound.
                SystemVerilogCore.Global.AppendLog(
                    "simulation setup: hierarchy walk failed: " + ex.Message,
                    SystemVerilogCore.LogColor.Error);
            }
        }

        SystemVerilogCore.Verilog.ParsedDocument? parsedDocument =
            file.VerilogParsedResult as SystemVerilogCore.Verilog.ParsedDocument;
        if (parsedDocument?.Root == null)
        {
            ReportSetupRefusal(
                "the file has no parse result yet, so there is nothing to collect");
            return null;
        }

        // Pick the building block this node represents: the instance's own
        // module when known, otherwise the first non-class block (the same rule
        // SimulationSetup.Create uses for a plain file).
        string? buildingBlockName = context.NodeLabel;
        if (string.IsNullOrEmpty(buildingBlockName)
            || !parsedDocument.Root.BuildingBlocks.ContainsKey(buildingBlockName))
        {
            buildingBlockName = null;
            foreach (SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock block
                     in parsedDocument.Root.BuildingBlocks.Values)
            {
                if (block is SystemVerilogCore.Verilog.BuildingBlocks.Class) continue;
                if (block is SystemVerilogCore.Verilog.BuildingBlocks.InterfaceClass) continue;
                if (block is SystemVerilogCore.Verilog.BuildingBlocks.Package) continue;
                buildingBlockName = block.Name;
                break;
            }
        }
        if (buildingBlockName == null)
        {
            ReportSetupRefusal("the node is not a module / interface, so it has no compile list");
            return null;
        }

        SystemVerilogCore.Data.SimulationSetup? setup;
        try
        {
            setup = SystemVerilogCore.Data.SimulationSetup.Create(
                file, buildingBlockName, out SystemVerilogCore.Data.SimulationSetup? incomplete);

            if (setup == null)
            {
                // <b>The refusal carries the reason.</b> "Could not be collected"
                // tells the user nothing; the collector knows which instance's
                // parameter-applied parse was missing, or that the walk was cut,
                // and that is what makes the answer actionable.
                ReportSetupRefusal(
                    DescribeIncomplete(incomplete)
                    ?? "the compile list could not be collected for this node");
                return null;
            }
        }
        catch (Exception ex)
        {
            // A collection failure must not take the menu down; the row reports
            // itself as uncollectable, and why.
            ReportSetupRefusal("collecting the compile list failed: " + ex.Message);
            return null;
        }

        // One SECTION per project. The setup is one compile, but each project
        // has its own root, its own include paths and its own unresolved names,
        // and a simulator runs them as separate compiles linked together - so a
        // single merged list (which is what this used to print) mixed absolute
        // paths from different roots into one block and could not be split again.
        System.Text.StringBuilder sb = new();
        foreach (SystemVerilogCore.Data.SimulationSetup perProject in OrderSetups(setup))
        {
            AppendProjectSection(sb, perProject, ReferenceEquals(perProject, setup));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Reports that the Simulation Setup row has no answer, with the reason.
    /// </summary>
    /// <remarks>
    /// <b>A row that returns nothing is indistinguishable from a broken row.</b>
    /// Both the Parse Log and a status message carry the reason, so the user
    /// learns whether the node was stale, the parse was missing, or the walk was
    /// cut short - instead of the menu silently doing nothing.
    /// </remarks>
    private void ReportSetupRefusal(string reason)
    {
        SystemVerilogCore.Global.AppendLog(
            "simulation setup: " + reason, SystemVerilogCore.LogColor.Warning);
        ShowUserMessage("Simulation Setup: " + reason, warning: true);
    }

    /// <summary>
    /// The reasons a collection could not be completed, as one line, or null when
    /// the partial setup carries none.
    /// </summary>
    private static string? DescribeIncomplete(SystemVerilogCore.Data.SimulationSetup? incomplete)
    {
        if (incomplete == null || incomplete.IncompleteReasons.Count == 0) return null;
        return string.Join("; ", incomplete.IncompleteReasons);
    }

    /// <summary>
    /// The setups of the whole compile, the root first and then depth first
    /// through <see cref="SystemVerilogCore.Data.SimulationSetup.ExternalProjectReferences"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="SystemVerilogCore.Data.SimulationSetup.ProjectSetups"/> is the
    /// complete set but a dictionary (no order), and it also holds projects that
    /// are only reached through a package / class reference rather than an
    /// instantiation. Walking the edges gives the readable order; anything the
    /// walk did not reach is appended, so nothing is dropped.
    /// </remarks>
    private static System.Collections.Generic.List<SystemVerilogCore.Data.SimulationSetup> OrderSetups(
        SystemVerilogCore.Data.SimulationSetup root)
    {
        System.Collections.Generic.List<SystemVerilogCore.Data.SimulationSetup> ordered = new();
        CollectOrdered(root, ordered);

        foreach (SystemVerilogCore.Data.SimulationSetup candidate in root.ProjectSetups.Values)
        {
            if (!ordered.Contains(candidate)) ordered.Add(candidate);
        }
        return ordered;
    }

    private static void CollectOrdered(
        SystemVerilogCore.Data.SimulationSetup setup,
        System.Collections.Generic.List<SystemVerilogCore.Data.SimulationSetup> ordered)
    {
        if (ordered.Contains(setup)) return;
        ordered.Add(setup);

        foreach (SystemVerilogCore.Data.SimulationSetup.ExternalProjectReference reference
                 in setup.ExternalProjectReferences)
        {
            if (reference.Setup == null) continue;
            CollectOrdered(reference.Setup, ordered);
        }
    }

    /// <summary>
    /// Appends one project's block: its root, its tops, its own files, its own
    /// include paths and its own unresolved names.
    /// </summary>
    /// <param name="isRoot">
    /// The project the row was invoked on. It is marked, so a user reading a
    /// two-project answer can tell which half is the one they clicked.
    /// </param>
    private static void AppendProjectSection(
        System.Text.StringBuilder sb,
        SystemVerilogCore.Data.SimulationSetup setup,
        bool isRoot)
    {
        string projectName = setup.Project?.Name ?? "(unknown project)";
        sb.Append("=== ").Append(projectName).Append(isRoot ? " (root)" : string.Empty)
          .Append(" ===\n");

        // The project's own directory. Each project is a separate workspace
        // folder, so the roots differ - which is why one merged list could not
        // say where a path came from.
        string? projectRoot = setup.Project?.GetAbsolutePath(string.Empty);
        if (!string.IsNullOrEmpty(projectRoot))
        {
            sb.Append("root: ").Append(projectRoot).Append('\n');
        }

        // Every entry point of THIS project, with the path it was entered at.
        if (setup.EntryPoints.Count == 0)
        {
            sb.Append("top: (none - reached only through a package / class)\n");
        }
        else
        {
            sb.Append("top: ");
            for (int i = 0; i < setup.EntryPoints.Count; i++)
            {
                SystemVerilogCore.Data.SimulationSetup.EntryPoint entry = setup.EntryPoints[i];
                if (i > 0) sb.Append("\n     ");
                sb.Append(entry.TopName);
                if (!string.IsNullOrEmpty(entry.InstancePath)
                    && !string.Equals(entry.InstancePath, entry.TopName, StringComparison.Ordinal))
                {
                    sb.Append(" (").Append(entry.InstancePath).Append(')');
                }
            }
            sb.Append('\n');
        }

        // This project's own files: what its compile is given.
        System.Collections.Generic.List<string> files = new();
        foreach (SystemVerilogCore.Documents.IVerilogSourceFile target in setup.Files)
        {
            string? path = SystemVerilogCore.Data.SimulationSetup.GetAbsolutePath(target)
                ?? target.FileRelativePath;
            if (!string.IsNullOrEmpty(path) && !files.Contains(path)) files.Add(path);
        }
        sb.Append('\n').Append("files (").Append(files.Count).Append("):\n");
        foreach (string path in files) sb.Append("  ").Append(path).Append('\n');

        if (setup.IncludePaths.Count > 0)
        {
            sb.Append('\n').Append("include paths (").Append(setup.IncludePaths.Count).Append("):\n");
            foreach (string path in setup.IncludePaths) sb.Append("  ").Append(path).Append('\n');
        }

        if (setup.UnfoundModules.Count > 0)
        {
            sb.Append('\n').Append("unresolved (").Append(setup.UnfoundModules.Count).Append("):\n");
            foreach (string name in setup.UnfoundModules) sb.Append("  ").Append(name).Append('\n');
        }

        sb.Append('\n');
    }

    /// <summary>
    /// Re-parses every item in the hierarchy, ignoring the per-item re-parse
    /// request flags, and reports what it did.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why this row exists.</b> <c>VerilogItem.ReparseRequested</c> lets a pass
    /// skip items an edit did not touch, which is what keeps a re-parse from
    /// walking the whole design on every keystroke. Its propagation can miss -
    /// an edit that changes what a file EXPORTS, a project parsed after the
    /// request, a node created afterwards - and a missed request leaves a stale
    /// tree with no way for the user to say "no, really, parse it". This is that
    /// way.
    /// </para>
    /// <para>
    /// It goes through the same walk the Simulation Setup uses, with
    /// <c>parseAllItems: true</c>, so it visits exactly the nodes the tree shows
    /// and cannot invent a second traversal.
    /// </para>
    /// </remarks>
    private string? ParseAllHierarchyItems(
        SystemVerilogCore.Menus.NavigateNodeMenuContext context)
    {
        // <b>The row is scoped to the node it was invoked on.</b> It used to run
        // the whole-design walk, which after the selected file went on to every
        // unrelated file and every unresolved reference - the reported "it
        // explored files that have nothing to do with the selection". The
        // workspace index is still what resolves the chain; what is gone is the
        // whole-design sweep, the wait for it, and the fallback to it.
        InMemoryFile? file = context.File as InMemoryFile;
        try
        {
            int parsed = _core.WalkHierarchyAt(
                file,
                context.InstancePathSegments,
                System.Threading.CancellationToken.None,
                parseAllItems: true,
                out string? message);

            if (parsed < 0)
            {
                // <b>Reported, not swallowed, and NOT retried against the whole
                // design.</b> A stale node is a normal thing to hit (the tree is
                // rebuilt after an edit); the user can act on "refresh the tree",
                // and parsing everything would answer a different question.
                ReportParseAllItems(message ?? "the selected node could not be resolved",
                    SystemVerilogCore.LogColor.Warning);
                return null;
            }

            ReportParseAllItems(
                "Parse All Items: " + parsed + " instance(s) from "
                    + (context.InstancePathSegments.Count == 0
                        ? (file?.Id ?? "the selected file")
                        : string.Join(".", context.InstancePathSegments))
                    + (_core.LastWalkTruncated ? ", TRUNCATED at the depth cap" : string.Empty),
                _core.LastWalkTruncated
                    ? SystemVerilogCore.LogColor.Warning
                    : SystemVerilogCore.LogColor.Info);

            // No text: the log line above is the result, and a multi-line body
            // here would only make the client open a document for it again (see
            // hierarchy.js). Returning null means "this row has nothing to show
            // besides what it already reported".
            return null;
        }
        catch (Exception ex)
        {
            ReportParseAllItems(
                "Parse All Items failed: " + ex.Message, SystemVerilogCore.LogColor.Error);
            return null;
        }
    }

    /// <summary>
    /// Puts a Parse All Items outcome in the Parse Log <b>and</b> on screen.
    /// </summary>
    /// <remarks>
    /// <b>The log alone is not "reporting".</b> The OutputChannel is invisible
    /// until the user opens it, so a row that only logs looks like a row that did
    /// nothing - which is exactly how the stale-selection and cancellation cases
    /// used to appear. The status bar line is transient and needs no document, so
    /// it can carry a warning without opening a tab.
    /// </remarks>
    private void ReportParseAllItems(string line, SystemVerilogCore.LogColor color)
    {
        SystemVerilogCore.Global.AppendLog(line, color);
        if (color != SystemVerilogCore.LogColor.Info)
        {
            ShowUserMessage(line, warning: true);
        }
    }

    /// <summary>
    /// Runs the whole-design walk for a host, and reports what it did.
    /// </summary>
    /// <param name="file">The file to walk first, or null for every project.</param>
    /// <param name="request">
    /// The host's request when it came from <see cref="LspServerOptions.HierarchyAnalysis"/>,
    /// or null for the built-in rows.
    /// </param>
    /// <param name="parseAllItems">Ignores the per-item re-parse flags.</param>
    /// <remarks>
    /// <para>
    /// <b>One walk, three callers.</b> The standard Simulation Setup row, the
    /// Parse All Items row and a host's contributed row all come through here, so
    /// "the host's menu scanned the design a second time" cannot happen by
    /// accident: the host has no other way to reach the walk (its types are
    /// internal), and this method delegates to the one core entry point.
    /// </para>
    /// <para>
    /// <b>A second call on an unchanged design is nearly free.</b> The walk
    /// skips files whose instance tree is already current, which is what the
    /// <c>VisitedFileCount</c> in the result reports: 0 means "nothing had to be
    /// re-walked". No extra de-duplication is layered on top, because that
    /// saving already exists and a second mechanism would only hide it.
    /// </para>
    /// </remarks>
    /// <summary>
    /// How long a whole-design analysis waits for the workspace preparation.
    /// </summary>
    /// <remarks>
    /// <b>Long enough to cover a normal startup, short enough that a menu row
    /// still answers.</b> Past this the result is reported as incomplete, which is
    /// actionable; blocking longer is not (the user is staring at a menu).
    /// </remarks>
    private static readonly TimeSpan AnalysisReadinessTimeout = TimeSpan.FromSeconds(20);

    private InMemorySystemVerilogCore.HierarchyAnalysisReport AnalyzeHierarchyFor(
        InMemoryFile? file,
        SystemVerilogCore.Data.HierarchyAnalysisRequest? request,
        bool parseAllItems)
    {
        // <b>A host's request names a NODE, so that node is the scope.</b> The
        // API used to run the whole-design walk whatever the request said, so a
        // host that asked about one node got every unrelated file parsed and
        // every unresolved reference re-walked. The request already carries the
        // tree's own addressing (uri + instance chain); using it is what makes
        // the answer about the selection.
        //
        // A request with NO uri is the documented "every project" form, so that
        // one still runs the whole-design walk - it is what the host explicitly
        // asked for.
        if (request != null && !string.IsNullOrEmpty(request.Uri))
        {
            bool settledHere = WaitForWorkspaceReady(
                AnalysisReadinessTimeout, System.Threading.CancellationToken.None);

            InMemorySystemVerilogCore.HierarchyAnalysisReport scoped = new();
            int parsed = _core.WalkHierarchyAt(
                file, request.InstancePath,
                System.Threading.CancellationToken.None,
                parseAllItems, out string? message);

            if (parsed < 0)
            {
                // Reported as "nothing was analysed, and why" - never as a
                // silently empty success, and never as a whole-design answer to a
                // question about one node.
                scoped.SelectionUnresolved = true;
                scoped.Message = message;
                scoped.WasCancelled = !settledHere;
                scoped.VisitedFileCount = _core.LastWalkFileCount;
                SystemVerilogCore.Global.AppendLog(
                    "hierarchy analysis: " + (message ?? "the selection did not resolve"),
                    SystemVerilogCore.LogColor.Warning);
                return scoped;
            }

            scoped.ParsedInstanceCount = parsed;
            scoped.VisitedFileCount = _core.LastWalkFileCount;
            scoped.WasTruncated = _core.LastWalkTruncated;
            scoped.WasCancelled = !settledHere;
            // Unresolved names belong to the WHOLE design, and reporting them
            // here would say "the selection still has unresolved references"
            // about files it never looked at. The scoped rows report the selected
            // subtree's outcome; the whole-design walk is where unresolved names
            // are meaningful.
            scoped.UnresolvedNames = Array.Empty<string>();
            return scoped;
        }

        // <b>The analysis waits for the workspace to settle, briefly.</b> It is
        // the one caller that needs the WHOLE design (a partial compile list is a
        // wrong answer, not a slow one). The wait is bounded: on a huge checkout,
        // or when an edit keeps the workspace changing, it gives up and reports
        // the result as incomplete rather than blocking the menu forever.
        bool settled = WaitForWorkspaceReady(
            AnalysisReadinessTimeout, System.Threading.CancellationToken.None);

        // <b>An exception does not abort the collection; it is logged and the
        // partial design is reported.</b> Every caller of this method is a menu
        // row the user is waiting on, and the files parsed before the failure are
        // still a usable (if incomplete) answer. The failure is recorded as
        // incompleteness so a host cannot mistake it for a finished analysis -
        // that is the whole point of reporting these flags at all.
        InMemorySystemVerilogCore.HierarchyAnalysisReport report;
        try
        {
            report = _core.AnalyzeHierarchy(
                new System.Collections.Generic.List<InMemoryProject>(_core.Projects),
                file,
                System.Threading.CancellationToken.None,
                parseAllItems);
        }
        catch (Exception ex)
        {
            SystemVerilogCore.Global.AppendLog(
                "hierarchy analysis: the walk failed (" + ex.Message
                    + "), so the result describes only what was collected before it",
                SystemVerilogCore.LogColor.Error);

            // A report that says "nothing was collected and it is incomplete" -
            // never a silently empty success.
            return new InMemorySystemVerilogCore.HierarchyAnalysisReport
            {
                ParsedInstanceCount = 0,
                VisitedFileCount = _core.LastWalkFileCount,
                WasCancelled = !settled,
                WasTruncated = _core.LastWalkTruncated,
                UnresolvedNames = Array.Empty<string>(),
            };
        }

        if (!settled)
        {
            // Reported, not hidden: the host must be able to tell the user that
            // the list it just produced may be short.
            SystemVerilogCore.Global.AppendLog(
                "hierarchy analysis: the workspace was still being prepared, so the result may be incomplete",
                SystemVerilogCore.LogColor.Warning);
            report.WasCancelled = true;
        }

        if (request != null)
        {
            SystemVerilogCore.Global.AppendLog(
                "hierarchy analysis: " + report.ParsedInstanceCount + " instance(s), "
                    + report.VisitedFileCount + " file(s) visited"
                    + (report.UnresolvedNames.Count == 0
                        ? ", nothing unresolved"
                        : ", " + report.UnresolvedNames.Count + " unresolved")
                    // Said out loud, because a host that writes a file list from
                    // this result must be able to see that it is short.
                    + (report.WasCancelled ? ", CANCELLED" : string.Empty)
                    + (report.WasTruncated ? ", TRUNCATED at the depth cap" : string.Empty),
                report.WasCancelled || report.WasTruncated
                    ? SystemVerilogCore.LogColor.Warning
                    : SystemVerilogCore.LogColor.Debug);
        }
        return report;
    }

    /// <summary>
    /// The directory a menu row should act on for a node: the node itself when
    /// it IS a folder, otherwise the directory that contains it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why this is not just <c>GetDirectoryName</c>.</b> Create File / Create
    /// Folder / Create Source File put the new file "in this directory", so a
    /// FOLDER node has to answer with its own path. Taking the parent of every
    /// node put the file beside the folder instead of inside it - the reported
    /// "Add on a folder creates the file in the folder's parent".
    /// </para>
    /// <para>
    /// A file / instance node keeps the old behaviour: the new file goes beside
    /// it, because there is no "inside" a file.
    /// </para>
    /// </remarks>
    private static string? ResolveMenuDirPath(string? kind, string? fsPath)
    {
        if (string.IsNullOrEmpty(fsPath)) return null;

        if (string.Equals(kind, "folder", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "project", StringComparison.OrdinalIgnoreCase))
        {
            return fsPath;
        }

        return System.IO.Path.GetDirectoryName(fsPath);
    }

    /// <summary>
    /// Reads the instance chain a node menu was opened on (empty when the node is
    /// a file / folder).
    /// </summary>
    /// <remarks>
    /// The same coordinates <c>rtl/hierarchy</c> reports and <c>rtl/reparse</c>
    /// accepts, so a row that needs "the parse of THIS instance" (Simulation
    /// Setup) can ask for it with the server's own addressing instead of
    /// re-deriving it from the label.
    /// </remarks>
    private static IReadOnlyList<string> ReadInstancePathSegments(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("instancePathSegments", out var element)
            || element.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        List<string> segments = new();
        foreach (JsonElement segment in element.EnumerateArray())
        {
            if (segment.ValueKind == JsonValueKind.String)
            {
                string? value = segment.GetString();
                if (!string.IsNullOrEmpty(value)) segments.Add(value);
            }
        }
        return segments;
    }

    /// <summary>Reads an optional string property, or null when absent / not a string.</summary>
    private static string? ReadString(JsonElement parameters, string property)
    {
        if (!parameters.TryGetProperty(property, out var element)) return null;
        if (element.ValueKind != JsonValueKind.String) return null;
        string? value = element.GetString();
        return string.IsNullOrEmpty(value) ? null : value;
    }
}

/// <summary>The body of the <c>rtl/workspaceState</c> notification.</summary>
/// <remarks>
/// A vendor notification, like <c>rtl/log</c>: the client may ignore it, and the
/// tree still fills in because every transition that changes what the tree shows
/// also pushes <c>rtl/hierarchyInvalidated</c>. What it adds is the REASON - a
/// client that wants to say "still indexing 1200 files" can, instead of showing
/// an empty tree with no explanation.
/// </remarks>
public sealed class WorkspaceStateNotification
{
    /// <summary>
    /// <c>notStarted</c> / <c>scanning</c> / <c>indexing</c> / <c>parsing</c> /
    /// <c>ready</c> / <c>failed</c>.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("state")]
    public string State { get; set; } = "notStarted";

    /// <summary>How many source files the scan registered.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("files")]
    public int Files { get; set; }

    /// <summary>How many of them have an index parse (names known).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("indexed")]
    public int Indexed { get; set; }

    /// <summary>How many of them have a full parse (bodies known).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("parsed")]
    public int Parsed { get; set; }
}

/// <summary>Result of <c>rtl/hierarchyMenu</c>.</summary>
public sealed class HierarchyMenuResultDto
{
    /// <summary>Rows that apply to the node, in group order.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("entries")]
    public System.Collections.Generic.List<HierarchyMenuEntryDto> Entries { get; set; } = new();

    /// <summary>Why the menu is empty (only set when it is).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("message")]
    public string? Message { get; set; }
}

/// <summary>One row of the hierarchy node menu.</summary>
public sealed class HierarchyMenuEntryDto
{
    /// <summary>Stable id, sent back to <c>rtl/hierarchyMenuInvoke</c>.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [System.Text.Json.Serialization.JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [System.Text.Json.Serialization.JsonPropertyName("detail")]
    public string? Detail { get; set; }

    /// <summary><c>false</c> when the entry cannot run for this node.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    /// <summary>Why the entry cannot run (only set when disabled).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("reason")]
    public string? Reason { get; set; }

    /// <summary>Ordering group.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("group")]
    public int Group { get; set; }

    /// <summary>
    /// Icon the client can draw: an icon name under the extension's
    /// <c>icons/</c> folder, or a <c>$(...)</c> codicon. Null when the row has
    /// none.
    /// </summary>
    /// <remarks>
    /// Only the QuickPick fallback can use it - the native
    /// <c>view/item/context</c> menu has no icon property, so VS Code draws
    /// those rows as text only.
    /// </remarks>
    [System.Text.Json.Serialization.JsonPropertyName("icon")]
    public string? Icon { get; set; }

    /// <summary>
    /// <c>true</c> when the host that served this menu contributed the row (a
    /// wrapper's settings file). The client must then ask that host to run it -
    /// there is no built-in command for it.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("contributedByHost")]
    public bool ContributedByHost { get; set; }
}

/// <summary>Result of <c>rtl/hierarchyMenuInvoke</c>.</summary>
public sealed class HierarchyMenuInvokeResultDto
{
    [System.Text.Json.Serialization.JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    /// <summary>Body text to display (may be multi-line).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("text")]
    public string? Text { get; set; }

    /// <summary>Absolute path to reveal in the OS file manager.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("fsPath")]
    public string? FsPath { get; set; }

    /// <summary>Text to put on the clipboard.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("clipboardText")]
    public string? ClipboardText { get; set; }

    /// <summary>
    /// Question the client should ask before the entry can run (a new folder /
    /// file / module name). The client shows an input box and calls
    /// <c>rtl/hierarchyMenuInvoke</c> again with <c>argument</c> set to the
    /// answer, exactly like the editor's input window.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("prompt")]
    public string? Prompt { get; set; }

    /// <summary>
    /// File-system work the client performs. The server decides what and where;
    /// the client uses <c>vscode.workspace.fs</c> so remote and virtual file
    /// systems keep working.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("operation")]
    public HierarchyMenuOperationDto? Operation { get; set; }

    /// <summary>
    /// The form the client should open instead of showing <see cref="Text"/>, or
    /// null when the row answers with text.
    /// </summary>
    /// <remarks>
    /// The value is a <c>rtl/ui/open</c> kind (<c>nodeProperty</c>), so the client
    /// only has to forward it together with <see cref="Node"/> - it never
    /// interprets what the form contains.
    /// </remarks>
    [System.Text.Json.Serialization.JsonPropertyName("formKind")]
    public string? FormKind { get; set; }

    /// <summary>
    /// The node the row was run for, echoed back so the client can open the form
    /// for exactly that node. Null when the row answers with text.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("node")]
    public HierarchyMenuNodeDto? Node { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("message")]
    public string? Message { get; set; }
}

/// <summary>
/// The node a node-menu row was invoked on, as the client sends it back when it
/// opens the row's form.
/// </summary>
/// <remarks>
/// The same fields <c>rtl/hierarchyMenu</c> is built from, so the form and the
/// menu can never describe a different node.
/// </remarks>
public sealed class HierarchyMenuNodeDto
{
    [System.Text.Json.Serialization.JsonPropertyName("nodeKind")]
    public string? NodeKind { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("uri")]
    public string? Uri { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("label")]
    public string? Label { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("instancePath")]
    public string? InstancePath { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("relativePath")]
    public string? RelativePath { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("fsPath")]
    public string? FsPath { get; set; }
}

/// <summary>
/// A file-system operation the client performs on the server's behalf:
/// <c>createFolder</c> / <c>createFile</c> / <c>delete</c> / <c>reveal</c>.
/// </summary>
public sealed class HierarchyMenuOperationDto
{
    /// <summary>Operation kind (see <see cref="HierarchyMenuOperationDto"/>).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("kind")]
    public string Kind { get; set; } = string.Empty;

    /// <summary>Absolute path the operation acts on.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("path")]
    public string? Path { get; set; }

    /// <summary>Initial content for <c>createFile</c>.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("content")]
    public string? Content { get; set; }

    /// <summary>Delete directories recursively.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("recursive")]
    public bool Recursive { get; set; }
}
