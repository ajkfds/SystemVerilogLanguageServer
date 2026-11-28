using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SystemVerilogCore;
using SystemVerilogCore.Diagnostics;
using SystemVerilogCore.Documents;
using SystemVerilogCore.Tree;

namespace SystemVerilogLanguageServer.Server;

/// <summary>
/// Parser-backed implementation of <see cref="ISystemVerilogCore"/> for the
/// VS Code language server. The open files are held in memory and parsed by
/// the real parser through <c>SystemVerilogCore.Parsing.ParseEngine</c> (the
/// UI-free engine, so this host parses without the editor stack); every query
/// (symbols, diagnostics, colours, hierarchy, snippets, ...) is answered from
/// that parse result.
///
/// <para>
/// This class is the <b>only</b> <see cref="ISystemVerilogCore"/>
/// implementation. The desktop editor does not use it: it drives the plugin
/// types (<c>pluginVerilog.Data.*</c>) directly, so the plugin has no
/// dependency on this assembly or on <c>SystemVerilogCore</c>.
/// </para>
/// </summary>
public sealed class InMemorySystemVerilogCore : ISystemVerilogCore
{
    private readonly ConcurrentDictionary<string, InMemoryProject> _projects = new();

    /// <summary>
    /// Set by the LSP host so a data-layer change can be pushed to the client
    /// (as <c>rtl/hierarchyInvalidated</c>). Null in tests / headless runs,
    /// where the callback is simply not invoked.
    ///
    /// <para>
    /// Lives on the core rather than on a project because the host owns one
    /// handler for the whole session, while items live in per-project trees.
    /// Each <see cref="InMemoryProject"/> forwards its items' notifications
    /// here.
    /// </para>
    /// </summary>
    internal Action<string>? PresentationChangedNotification { get; set; }

    public Task<ISystemVerilogProject> GetProjectAsync(string projectId, CancellationToken cancellationToken = default)
    {
        InMemoryProject project = _projects.GetOrAdd(projectId, id => new InMemoryProject(id, this));
        return Task.FromResult<ISystemVerilogProject>(project);
    }

    /// <summary>
    /// Returns the project that owns <paramref name="absolutePath"/>, or null
    /// when the path is not under any registered workspace root.
    ///
    /// <para>
    /// Each workspace folder is its own project (the language-server equivalent
    /// of the editor's per-project <c>Global.Projects</c>), so a file's project
    /// is decided by which root it lives under. The longest matching root wins,
    /// so a nested folder is attributed to the more specific project.
    /// </para>
    /// </summary>
    internal InMemoryProject? FindProjectForPath(string? absolutePath)
    {
        if (string.IsNullOrEmpty(absolutePath)) return null;

        InMemoryProject? best = null;
        int bestLength = -1;
        foreach (InMemoryProject project in _projects.Values)
        {
            foreach (string root in project.WorkspaceRoots)
            {
                string normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (normalizedRoot.Length <= bestLength) continue;
                string prefix = normalizedRoot + Path.DirectorySeparatorChar;
                if (absolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    best = project;
                    bestLength = normalizedRoot.Length;
                }
            }
        }
        return best;
    }

    /// <summary>
    /// Resolves a project by name for <c>// @project &lt;name&gt;</c>
    /// references. The name is the workspace folder's name (its last path
    /// segment), which is what a user writes in the annotation.
    /// </summary>
    internal InMemoryProject? FindProjectByName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        foreach (InMemoryProject project in _projects.Values)
        {
            if (string.Equals(project.Name, name, StringComparison.OrdinalIgnoreCase)) return project;
        }
        return null;
    }

    internal InMemoryProject GetOrCreateProject(string projectId)
    {
        // Projects are keyed by workspace folder name now, but existing callers
        // (and the test suite) still ask for the historical single project id
        // "default". Resolve that to the one project when there is exactly one,
        // instead of creating a second, empty project next to it.
        if (string.Equals(projectId, "default", StringComparison.Ordinal)
            && _projects.Count == 1)
        {
            foreach (InMemoryProject only in _projects.Values) return only;
        }
        return _projects.GetOrAdd(projectId, id => new InMemoryProject(id, this));
    }

    /// <summary>All projects (one per workspace folder).</summary>
    internal IReadOnlyCollection<InMemoryProject> Projects =>
        (IReadOnlyCollection<InMemoryProject>)_projects.Values;

    /// <summary>
    /// Test-only entry point that exposes the same per-project handle the
    /// LSP dispatcher uses internally, so external test projects can build
    /// up an in-memory file table without having to round-trip through
    /// <c>textDocument/didOpen</c>. The handle is also retrievable through
    /// <see cref="GetProjectAsync"/>; this overload just avoids the async
    /// ceremony.
    /// </summary>
    public ISystemVerilogProject GetOrCreateProjectPublic(string projectId) =>
        GetOrCreateProject(projectId);
}

/// <summary>
/// Minimal UI-free <see cref="CodeEditor2.Data.Project"/> stub. The Project
/// constructor is protected, so a derived class in this assembly calls it
/// without running Project.CreateAsync (which needs the Avalonia dispatcher).
/// One instance is shared by every file of an <see cref="InMemoryProject"/> so
/// that all files register into / resolve from the same plugin name spaces
/// (see <see cref="InMemoryProject.PluginProject"/>).
/// </summary>
internal sealed class ParserProjectStub : CodeEditor2.Data.Project
{
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public ParserProjectStub() : base("lsp", System.IO.Path.GetTempPath(), "") { }
}

/// <summary>
/// The language server's project: a <see cref="SystemVerilogCore.Data.VerilogItemProject"/>
/// plus the file table this host parses from.
///
/// <para>
/// <b>One tree, not two.</b> The project used to implement
/// <c>IVerilogProject</c> itself while the item tree lived in the editor
/// (<c>CodeEditor2.Data.TextFile</c>), so the hierarchy, the include wrappers and
/// the parser's name spaces each had their own idea of "the tree". Deriving from
/// the UI-free project makes the tree the project's own: the hierarchy walks it,
/// the parser resolves includes through it, and the include wrappers are nodes in
/// it.
/// </para>
/// </summary>
internal sealed class InMemoryProject : SystemVerilogCore.Data.VerilogItemProject,
    ISystemVerilogProject,
    SystemVerilogCore.Projects.IVerilogProject
{
    private readonly ConcurrentDictionary<string, InMemoryFile> _files = new();

    /// <summary>
    /// The parser settings this host presents (the plugin's, with the
    /// instance-item hook answered locally). Cached so the same instance is
    /// handed out: the parse compares nothing on identity, but the name spaces
    /// inside are the cross-file symbol tables.
    /// </summary>
    private InMemoryParserSettings? parserSettings;

    /// <summary>
    /// Snapshot of the registered files, used by the item-tree adapter.
    /// </summary>
    internal IReadOnlyCollection<InMemoryFile> FilesInternal =>
        (IReadOnlyCollection<InMemoryFile>)_files.Values;

    /// <summary>
    /// Project name: the workspace folder's name (its last path segment).
    ///
    /// <para>
    /// This is the name a user writes in <c>// @project &lt;name&gt;</c>, so a
    /// multi-root workspace can reference modules across folders the same way
    /// the editor does. Falls back to the id when no root is known yet.
    /// </para>
    /// </summary>
    internal string Name
    {
        get
        {
            if (WorkspaceRoots.Count == 0) return Id;
            string root = WorkspaceRoots[0]
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string name = Path.GetFileName(root);
            return string.IsNullOrEmpty(name) ? Id : name;
        }
    }

    // ---- SystemVerilogCore.Projects.IVerilogProject -------------------

    string SystemVerilogCore.Projects.IVerilogProject.Name => Name;

    /// <summary>
    /// This project's parser settings, i.e. the "Verilog" project property of
    /// the shared plugin project. Each workspace folder has its own, which is
    /// the language-server equivalent of per-project settings in the editor.
    /// </summary>
    SystemVerilogCore.Projects.IVerilogProjectSettings?
        SystemVerilogCore.Projects.IVerilogProject.Settings
    {
        get
        {
            // Resolved by capability rather than by plugin id: this assembly
            // must not assume which plugin owns the settings.
            foreach (CodeEditor2.Data.ProjectProperty property in PluginProject.ProjectProperties.Values)
            {
                if (property is SystemVerilogCore.Verilog.IVerilogParserSettings settings)
                {
                    // Wrapped so the parser's instance-item hook returns null:
                    // this host has no item tree, and the plugin's implementation
                    // would try to build an editor item (see the wrapper).
                    return parserSettings ??= new InMemoryParserSettings(settings);
                }
            }
            return null;
        }
    }

    /// <summary>
    /// Resolves another workspace folder by name, for
    /// <c>// @project &lt;name&gt;</c>.
    /// </summary>
    SystemVerilogCore.Projects.IVerilogProject?
        SystemVerilogCore.Projects.IVerilogProject.ResolveProject(string name) =>
            _owner?.FindProjectByName(name);

    /// <summary>
    /// The parser's informational log lines. This host has no log view, so
    /// there is nothing to show them in: returning null makes the parser drop
    /// them (a log line never affects the parse result). Diagnostics reach the
    /// client through <c>publishDiagnostics</c> instead.
    /// </summary>
    SystemVerilogCore.Parsing.IVerilogDiagnosticLog?
        SystemVerilogCore.Projects.IVerilogProject.Log => null;

    /// <summary>
    /// The include-instance factory, or null.
    ///
    /// <para>
    /// The language server has no item tree and no displayed buffers, so it
    /// cannot create the editor-style include wrapper. Null tells the parser to
    /// treat <c>include</c> directives as unresolved, which is correct here: the
    /// server resolves includes for diagnostics but never colours or re-parses
    /// them as separate documents.
    /// </para>
    /// </summary>
    /// <summary>
    /// The include-instance factory, over this project's own tree.
    ///
    /// <para>
    /// This host used to return null ("no item tree"), which made every
    /// <c>include</c> unresolved. The tree is <see cref="SystemVerilogCore.Data"/>'s
    /// now, so the host can make the wrapper itself - the same shape the editor
    /// uses, without the editor type.
    /// </para>
    /// </summary>
    SystemVerilogCore.Documents.IVerilogIncludeFileFactory?
        SystemVerilogCore.Projects.IVerilogProject.IncludeFileFactory =>
            includeFileFactory ??= new SystemVerilogCore.Data.VerilogIncludeFileFactory(
                ItemTree, ResolveIncludeSourceFile);

    private SystemVerilogCore.Data.VerilogIncludeFileFactory? includeFileFactory;

    /// <summary>
    /// The source file an <c>include</c> target resolves to, or null when it is
    /// not loaded.
    /// </summary>
    /// <remarks>
    /// Only this host knows where its buffers live (its <see cref="InMemoryFile"/>
    /// table), so the factory asks instead of guessing from the tree.
    /// </remarks>
    private SystemVerilogCore.Documents.IVerilogSourceFile? ResolveIncludeSourceFile(
        string relativePath)
    {
        string normalized = relativePath.Replace('\\', '/').TrimStart('/');
        foreach (InMemoryFile file in _files.Values)
        {
            string? candidate = GetProjectRelativePath(file.AbsolutePath);
            if (candidate == null) continue;
            if (string.Equals(
                    candidate.Replace('\\', '/').TrimStart('/'), normalized,
                    StringComparison.OrdinalIgnoreCase))
            {
                return file;
            }
        }
        return null;
    }

    /// <summary>
    /// The root of this project's item tree.
    /// </summary>
    SystemVerilogCore.Projects.IVerilogItemTree
        SystemVerilogCore.Projects.IVerilogProject.Items =>
            this;

    private InMemoryItemTree? itemTree;

    /// <summary>
    /// The single plugin-side <see cref="CodeEditor2.Data.Project"/> shared by
    /// every file of this project.
    ///
    /// <para>
    /// The plugin resolves cross-file symbols through
    /// <c>ProjectProperty.DefinitionNameSpace</c> /
    /// <c>PackageNameSpace</c> / <c>UnitNameSpace</c>, and
    /// <c>VerilogFile.ProjectProperty</c> is looked up from
    /// <c>Project.ProjectProperties["Verilog"]</c>. Giving each file its own
    /// Project (and therefore its own ProjectProperty) means every file has a
    /// private set of name spaces, so a module declared in another file of the
    /// same workspace is never found ("unfound module"). Sharing one Project
    /// makes all files register into / resolve from the same name spaces.
    /// </para>
    /// </summary>
    internal CodeEditor2.Data.Project PluginProject { get; }

    /// <summary>
    /// Absolute workspace root folders (reported by the client at initialize).
    /// Used to render workspace-relative paths in the hierarchy tree.
    /// </summary>
    internal List<string> WorkspaceRoots { get; } = new();

    /// <summary>
    /// Plugin-side item tree registration, keyed by project-relative path.
    ///
    /// <para>
    /// The plugin resolves <c>`include</c> targets exclusively through the
    /// plugin <see cref="CodeEditor2.Data.Project"/>'s item tree
    /// (<c>Project.FindItems</c> / <c>Project.SearchFile</c> /
    /// <c>Project.GetItem</c>, see <c>WordScanner.parseInclude</c> and
    /// <c>VerilogHeaderInstance.Create</c>). The LSP host never builds that
    /// tree — it only keeps <see cref="InMemoryFile"/> entries — so every
    /// <c>`include</c> reported "file not found" even though the target had
    /// been loaded from disk. The editor builds the tree in
    /// <c>Folder.UpdateAsync</c>, which is why the same project resolves
    /// includes correctly in RtlEditor.
    /// </para>
    /// </summary>
    private readonly Dictionary<string, CodeEditor2.Data.TextFile> _pluginItems =
        new(StringComparer.Ordinal);

    /// <summary>
    /// The host's own item tree, from <see cref="SystemVerilogCore.Data"/>.
    ///
    /// <para>
    /// This is the tree the hierarchy walks. The editor's <c>Data.Item</c> tree
    /// used to be the only one, so a host without the editor had to keep the
    /// editor's items anyway (to resolve <c>include</c>s and to run the editor's
    /// Updater). Moving the tree into the UI-free assembly removes that: one node
    /// type serves the parser, the hierarchy and the include wrappers.
    /// </para>
    /// </summary>
    internal SystemVerilogCore.Data.VerilogItemProject ItemTree { get; } =
        new() { Name = "root" };

    /// <summary>Guards <see cref="_pluginItems"/> and the plugin item tree.</summary>
    private readonly object _pluginItemLock = new();

    /// <summary>
    /// Points the shared plugin project at the workspace root, so that the
    /// plugin's path helpers (<c>GetAbsolutePath</c> / <c>GetRelativePath</c>,
    /// used by the hierarchy file operations and by SimulationSetup) resolve
    /// against the real workspace instead of the placeholder root the stub was
    /// created with (the workspace root is only known after <c>initialize</c>).
    /// </summary>
    internal void SetPluginRootPath(string rootPath)
    {
        if (string.IsNullOrEmpty(rootPath)) return;
        if (string.Equals(PluginProject.RootPath, rootPath, StringComparison.OrdinalIgnoreCase)) return;
        PluginProject.RootPath = rootPath;
    }

    /// <summary>
    /// The core that owns this project, used to forward data-layer change
    /// notifications to the LSP host. Null when a project is built standalone
    /// (tests), in which case notifications are simply dropped.
    /// </summary>
    private readonly InMemorySystemVerilogCore? _owner;

    public InMemoryProject(string id) : this(id, null) { }

    public InMemoryProject(string id, InMemorySystemVerilogCore? owner)
    {
        Id = id;
        _owner = owner;

        // register the plugin file types once (UI-free) so that
        // pluginVerilog.Plugin.StaticID / ProjectProperty are available
        if (CodeEditor2.Global.FileTypes.Count == 0)
        {
            new pluginVerilog.Plugin().Register();
        }

        PluginProject = new ParserProjectStub();
        // Normally registered by Plugin.projectCreated (fired from
        // Project.CreateAsync); the UI-free parse path bypasses it.
        if (!PluginProject.ProjectProperties.ContainsKey(pluginVerilog.Plugin.StaticID))
        {
            PluginProject.ProjectProperties.Add(
                pluginVerilog.Plugin.StaticID,
                new pluginVerilog.ProjectProperty(
                    PluginProject, new pluginVerilog.ProjectProperty.Setup()));
        }
    }

    public string Id { get; }

    public IReadOnlyList<ISystemVerilogFile> Files
    {
        get
        {
            List<ISystemVerilogFile> list = new(_files.Count);
            foreach (var f in _files.Values) list.Add(f);
            return list;
        }
    }

    public ISystemVerilogFile? FindFile(string id)
    {
        _files.TryGetValue(id, out var f);
        return f;
    }

    public InMemoryFile AddOrUpdateFile(string id, string? absolutePath, string text, bool isSystemVerilog)
    {
        return AddOrUpdateFile(id, absolutePath, text, isSystemVerilog, 0);
    }

    /// <summary>
    /// Registers or updates a file, stamped with <paramref name="version"/> (the
    /// client's document version, or 0 when the caller has none).
    ///
    /// <para>
    /// The version matters because cached parse results are validated against it:
    /// an instance's parameter-overridden parse stays valid only while the source
    /// text it came from is unchanged, and the version is how that is observed.
    /// </para>
    /// </summary>
    public InMemoryFile AddOrUpdateFile(
        string id, string? absolutePath, string text, bool isSystemVerilog, ulong version)
    {
        // Reuse the existing entry when the file is already known: it carries
        // per-document state that a fresh instance would lose - most notably
        // SelectedInstance (the instance the document was clicked open AS), so
        // recreating it on every didChange silently dropped the instantiation's
        // parameter overrides after the first keystroke.
        if (_files.TryGetValue(id, out InMemoryFile? existing))
        {
            existing.SetText(text, version);
            // Keep the plugin item in sync exactly like the create path does:
            // it carries the text the editor's Updater reads and drops the
            // per-instance parse cache so an expand re-parses the new text.
            RegisterPluginItem(existing);
            return existing;
        }

        InMemoryFile file = new(id, absolutePath, isSystemVerilog, text, version);
        file.ProjectOwner = this;
        _files[id] = file;
        // keep the plugin item tree in sync: `include resolution goes through
        // it (see RegisterPluginItem)
        RegisterPluginItem(file);
        return file;
    }

    /// <summary>
    /// Returns the plugin item tree entry for <paramref name="relativePath"/>
    /// (the <see cref="pluginVerilog.Data.VerilogFile"/> /
    /// <see cref="pluginVerilog.Data.VerilogHeaderFile"/> the editor's
    /// NavigatePanel update code operates on), or null when the file has not
    /// been registered (no workspace root yet).
    /// </summary>
    internal CodeEditor2.Data.TextFile? GetPluginItem(string relativePath)
    {
        lock (_pluginItemLock)
        {
            return _pluginItems.TryGetValue(relativePath, out CodeEditor2.Data.TextFile? item) ? item : null;
        }
    }

    /// <summary>
    /// Maps a workspace-relative path back to the document URI the LSP client
    /// uses, so a hierarchy node can open the file it lives in. Returns null
    /// when no loaded file matches (e.g. an include that was never opened).
    /// </summary>
    internal string? GetUriForRelativePath(string? relativePath)
    {
        return GetFileForRelativePath(relativePath)?.Id;
    }

    /// <summary>
    /// The loaded file at <paramref name="relativePath"/>, or null. This is the
    /// inverse of <see cref="GetProjectRelativePath"/> and is what a tree node
    /// uses to find the buffer it has to parse.
    /// </summary>
    internal InMemoryFile? GetFileForRelativePath(string? relativePath)
    {
        if (string.IsNullOrEmpty(relativePath)) return null;
        string normalized = relativePath.Replace('\\', '/').TrimStart('/');
        foreach (InMemoryFile file in _files.Values)
        {
            string? candidate = GetProjectRelativePath(file.AbsolutePath);
            if (candidate == null) continue;
            if (string.Equals(
                    candidate.Replace('\\', '/').TrimStart('/'), normalized, StringComparison.Ordinal))
            {
                return file;
            }
        }
        return null;
    }

    /// <summary>
    /// Converts an absolute path into the project-relative path the plugin
    /// item tree is keyed by (workspace-relative, '/' separated). Returns null
    /// when the path is not under any workspace root (an untitled buffer, or a
    /// file opened before a root was known).
    /// </summary>
    internal string? GetProjectRelativePath(string? absolutePath)
    {
        if (string.IsNullOrEmpty(absolutePath)) return null;

        foreach (string root in WorkspaceRoots)
        {
            string normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                    + Path.DirectorySeparatorChar;
            if (absolutePath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return absolutePath.Substring(normalizedRoot.Length).Replace('\\', '/');
            }
        }
        return null;
    }

    /// <summary>
    /// Registers (or refreshes) the plugin-side item tree entry for
    /// <paramref name="file"/>.
    ///
    /// <para>
    /// <c>WordScanner.parseInclude</c> resolves an include target only through
    /// the plugin <see cref="CodeEditor2.Data.Project"/> item tree
    /// (<c>FindItems</c> / <c>SearchFile</c>) and
    /// <c>VerilogHeaderInstance.Create</c> only through
    /// <c>Project.GetItem</c>. The LSP host keeps its own
    /// <see cref="InMemoryFile"/> table and never built that tree, so every
    /// <c>`include</c> reported "file not found" although the target had been
    /// loaded from disk. The editor builds the tree in
    /// <c>Folder.UpdateAsync</c>, which is why the same project resolves
    /// includes in RtlEditor.
    /// </para>
    ///
    /// <para>
    /// The tree is keyed by the workspace-relative path with '/' separators
    /// (the form <c>parseInclude</c> compares against after normalising
    /// backslashes). <c>Item.GetItem</c> accepts both separators, so the
    /// lookup works on Windows and Linux alike.
    /// </para>
    /// </summary>
    internal void RegisterPluginItem(InMemoryFile file)
    {
        string? relativePath = GetProjectRelativePath(file.AbsolutePath);
        if (string.IsNullOrEmpty(relativePath)) return;

        lock (_pluginItemLock)
        {
            // Also register in the UI-free tree: the file IS a node of it
            // (InMemoryFile derives from VerilogItem), so the hierarchy, the
            // include factory and the parser's item-tree contract can all walk
            // the same structure.
            RegisterInItemTree(file, relativePath);

            CodeEditor2.Data.TextFile textFile = GetOrCreatePluginItem(relativePath, file.IsSystemVerilog);
            SetPluginItemText(textFile, file.CodeDocumentText);
            // The file's text changed: the per-instance parse results this file
            // produced for its instances are now stale. Drop them so an expand
            // re-parses the source and shows the current instantiations (the
            // editor's re-parse loop does this; the LSP host has none).
            // Through the cache contract: dropping the instance results is a
            // host operation, and a host that drives its own buffer (this one)
            // has no editor re-parse loop to notice the stale entries.
            (textFile as SystemVerilogCore.Documents.IVerilogSourceFileInstanceCache)
                ?.ClearInstanceParsedDocuments();
        }
    }

    /// <summary>
    /// Places <paramref name="file"/> in this project's UI-free item tree.
    ///
    /// <para>
    /// The tree is the project itself (<see cref="SystemVerilogCore.Data.VerilogItemProject"/>)
    /// and the file is a node of it, so this is what makes the hierarchy, the
    /// include factory and the parser's <c>IVerilogItemTree</c> walk ONE
    /// structure instead of three views of the same thing.
    /// </para>
    /// </summary>
    private void RegisterInItemTree(InMemoryFile file, string relativePath)
    {
        SystemVerilogCore.Data.VerilogItem parent = EnsureFolder(relativePath);
        string name = relativePath;
        int slash = name.LastIndexOf('/');
        if (slash >= 0) name = name.Substring(slash + 1);

        file.Name = name;
        file.RelativePath = relativePath;
        file.Project = this;
        parent.Items.AddOrUpdate(name, file);
        RegisterRelativePath(file);
    }

    /// <summary>
    /// The folder item for <paramref name="relativePath"/>'s directory,
    /// creating the intermediate folders on first use.
    /// </summary>
    private SystemVerilogCore.Data.VerilogItem EnsureFolder(string relativePath)
    {
        int slash = relativePath.LastIndexOf('/');
        if (slash < 0) return this;

        SystemVerilogCore.Data.VerilogItem current = this;
        string accumulated = string.Empty;
        foreach (string part in relativePath.Substring(0, slash).Split('/'))
        {
            if (part.Length == 0) continue;
            accumulated = accumulated.Length == 0 ? part : accumulated + "/" + part;

            if (current.Items.TryGetValue(part, out SystemVerilogCore.Data.VerilogItem? found)
                && found != null)
            {
                current = found;
                continue;
            }

            SystemVerilogCore.Data.VerilogItem folder = new()
            {
                Name = part,
                RelativePath = accumulated,
                Project = this,
            };
            current.Items.AddOrUpdate(part, folder);
            current = folder;
        }
        return current;
    }

    /// <summary>
    /// Subscribes <paramref name="item"/> to the data layer's change
    /// notification and forwards it to the client as
    /// <c>rtl/hierarchyInvalidated</c>.
    ///
    /// <para>
    /// This is the language-server counterpart of the editor's
    /// <c>NavigatePanelNode</c> subscription. The data layer
    /// (<see cref="CodeEditor2.Data.Item.PresentationChanged"/>) only announces
    /// "this item changed"; the editor repaints its UI node on the UI thread,
    /// while the server has no UI thread and instead tells the client to
    /// re-fetch the tree. Subscribing here is what keeps the VS Code tree in
    /// sync after a background parse, exactly like the editor's icon refresh.
    /// </para>
    ///
    /// <para>
    /// Subscribed once per item, when the item is first created (see
    /// <see cref="GetOrCreatePluginItem"/>), so no duplicate handlers pile up.
    /// </para>
    /// </summary>
    private void SubscribePluginItemNotifications(CodeEditor2.Data.Item item)
    {
        item.PresentationChanged += OnPluginItemPresentationChanged;
    }

    /// <summary>
    /// Raises <c>rtl/hierarchyInvalidated</c> when a plugin item's parse result
    /// changed. The handler must not throw: it runs inside the parser's
    /// completion path, where an exception would abort the whole parse.
    /// </summary>
    private void OnPluginItemPresentationChanged(CodeEditor2.Data.Item item)
    {
        try
        {
            // The owner holds the host callback (one handler per LSP session);
            // a standalone project (tests) has no owner and drops the event.
            _owner?.PresentationChangedNotification?.Invoke("presentationChanged");
        }
        catch
        {
            // never let a notification failure break parsing
        }
    }

    /// <summary>
    /// Re-registers every known file after the workspace roots changed (a root
    /// inferred from an opened file, or a folder added to the workspace). The
    /// relative path of a file depends on the root, so entries registered
    /// before the root was known must be re-keyed.
    /// </summary>
    internal void RebuildPluginItemTree()
    {
        lock (_pluginItemLock)
        {
            foreach (InMemoryFile file in _files.Values)
            {
                RegisterPluginItem(file);
            }
        }
    }

    /// <summary>
    /// Returns the plugin item for <paramref name="relativePath"/>, creating
    /// the intermediate folders and the file item on first use. The item type
    /// must be a <see cref="pluginVerilog.Data.VerilogFile"/> /
    /// <see cref="pluginVerilog.Data.VerilogHeaderFile"/>: the include parse
    /// snapshots the item's <c>CodeDocument</c> and requires
    /// <c>TextFile as IVerilogRelatedFile</c> to be non-null.
    /// </summary>
    private CodeEditor2.Data.TextFile GetOrCreatePluginItem(string relativePath, bool isSystemVerilog)
    {
        if (_pluginItems.TryGetValue(relativePath, out CodeEditor2.Data.TextFile? existing))
        {
            return existing;
        }

        string name = relativePath;
        string directory = string.Empty;
        int slash = relativePath.LastIndexOf('/');
        if (slash >= 0)
        {
            name = relativePath.Substring(slash + 1);
            directory = relativePath.Substring(0, slash);
        }

        CodeEditor2.Data.Folder parent = EnsurePluginFolder(directory);

        // Ask the project which file type the path is, instead of guessing from
        // the extension: `Project.GetFileType` also applies the project's
        // `.fileClassify` overrides, which is how a workspace declares that
        // "*.inc is a Verilog header". Guessing here made the LSP host ignore
        // that file entirely while the editor honoured it.
        CodeEditor2.Data.TextFile item;
        string? fileTypeId = PluginProject.GetFileType(relativePath)?.ID;
        if (string.Equals(fileTypeId, pluginVerilog.FileTypes.VerilogHeaderFile.TypeID, StringComparison.Ordinal)
            || name.EndsWith(".svh", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".vh", StringComparison.OrdinalIgnoreCase))
        {
            item = new pluginVerilog.Data.VerilogHeaderFile
            {
                Name = name,
                Project = PluginProject,
                RelativePath = relativePath,
            };
        }
        else
        {
            item = new pluginVerilog.Data.VerilogFile
            {
                Name = name,
                Project = PluginProject,
                RelativePath = relativePath,
                SystemVerilog = isSystemVerilog,
            };
        }

        parent.Items.AddOrUpdate(name, item);
        _pluginItems[relativePath] = item;
        // Forward this item's data-layer changes to the client as
        // rtl/hierarchyInvalidated (the LSP counterpart of the editor's
        // NavigatePanelNode subscription). Subscribed once, at creation, so
        // handlers never accumulate.
        SubscribePluginItemNotifications(item);
        return item;
    }

    /// <summary>
    /// Creates the intermediate folders for a workspace-relative directory
    /// ("a/b/c") under the plugin project and returns the deepest one.
    /// </summary>
    private CodeEditor2.Data.Folder EnsurePluginFolder(string directoryRelative)
    {
        if (string.IsNullOrEmpty(directoryRelative)) return PluginProject;

        CodeEditor2.Data.Item current = PluginProject;
        string accumulated = string.Empty;
        foreach (string part in directoryRelative.Split('/'))
        {
            if (part.Length == 0) continue;
            accumulated = accumulated.Length == 0 ? part : accumulated + "/" + part;

            if (current.Items.TryGetValue(part, out CodeEditor2.Data.Item? found) && found != null)
            {
                current = found;
                continue;
            }

            // Folder.Create derives Name from the platform separator, so pass
            // the accumulated path with that separator while keeping the item
            // key (and RelativePath) in the '/' form the include lookup uses.
            CodeEditor2.Data.Folder folder = CodeEditor2.Data.Folder.Create(
                accumulated.Replace('/', Path.DirectorySeparatorChar), PluginProject, current);
            current.Items.AddOrUpdate(part, folder);
            current = folder;
        }
        return (CodeEditor2.Data.Folder)current;
    }

    /// <summary>
    /// Assigns the text to the plugin item's <c>CodeDocument</c>. The setter is
    /// not public in a UI-less host (FileCheckAsync is UI dependent), so
    /// reflection is used — the same approach as the sv-tests harness.
    /// </summary>
    private static void SetPluginItemText(CodeEditor2.Data.TextFile textFile, string text)
    {
        pluginVerilog.CodeEditor.CodeDocument document =
            new pluginVerilog.CodeEditor.CodeDocument(text);

        System.Reflection.PropertyInfo? property = typeof(CodeEditor2.Data.TextFile).GetProperty(
            "CodeDocument",
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic);
        property?.SetValue(textFile, document);
    }

    /// <summary>
    /// Registers a workspace file, keeping the existing entry (and therefore
    /// its parse result) when the text did not change. Used by the workspace
    /// rescan: recreating every InMemoryFile on each refresh discarded the
    /// cached parse of the whole project and made a refresh re-parse
    /// everything.
    /// </summary>
    internal InMemoryFile AddOrUpdateFileIfChanged(string id, string? absolutePath, string text, bool isSystemVerilog)
    {
        if (_files.TryGetValue(id, out InMemoryFile? existing)
            && existing.AbsolutePath == absolutePath
            && existing.IsSystemVerilog == isSystemVerilog
            && existing.CodeDocumentText == text)
        {
            return existing;
        }
        return AddOrUpdateFile(id, absolutePath, text, isSystemVerilog);
    }

    /// <summary>
    /// Project-wide declaration lookup by name (cross-file definition
    /// resolution). Only files with the same language kind participate.
    /// </summary>
    internal InMemoryElement? FindDeclarationProjectWide(string name)
    {
        foreach (InMemoryFile f in _files.Values)
        {
            InMemoryElement? d = f.FindDeclarationByName(name);
            if (d != null) return d;
        }
        return null;
    }

    public void RemoveFile(string id)
    {
        if (_files.TryRemove(id, out InMemoryFile? removed))
        {
            RemovePluginItem(removed);
        }
    }

    /// <summary>
    /// Drops the plugin item tree entry of a file that left the project, so a
    /// later <c>`include</c> does not resolve to a stale item.
    /// </summary>
    private void RemovePluginItem(InMemoryFile file)
    {
        string? relativePath = GetProjectRelativePath(file.AbsolutePath);
        if (string.IsNullOrEmpty(relativePath)) return;

        lock (_pluginItemLock)
        {
            if (!_pluginItems.TryGetValue(relativePath, out CodeEditor2.Data.TextFile? item)) return;
            _pluginItems.Remove(relativePath);
            item.Parent?.Items.TryRemove(item.Name);
        }
    }

    public ISystemVerilogDocument? GetDocument(ISystemVerilogFile file)
    {
        if (file is InMemoryFile mem)
        {
            return mem.GetOrCreateDocument();
        }
        return null;
    }

    public ISystemVerilogNamedElement? FindDefinition(ISystemVerilogFile file, int index)
    {
        if (file is not InMemoryFile mem) return null;
        // manually registered symbols take precedence (test / host use)
        ISystemVerilogNamedElement? manual = mem.FindManualElementAt(index);
        if (manual != null) return manual;
        InMemoryElement? at = mem.FindElementAt(index);
        if (at == null) return null;
        if (!at.IsReference) return at;
        return at.ResolveDeclaration() ?? at;
    }

    public IReadOnlyList<ISystemVerilogNamedElement> FindReferences(ISystemVerilogFile file, int index)
    {
        if (file is not InMemoryFile mem) return System.Array.Empty<ISystemVerilogNamedElement>();
        // manually registered symbols: return the symbol itself only
        ISystemVerilogNamedElement? manual = mem.FindManualElementAt(index);
        if (manual != null) return new[] { manual };
        InMemoryElement? at = mem.FindElementAt(index);
        if (at == null) return System.Array.Empty<ISystemVerilogNamedElement>();

        string name = at.Name;
        List<ISystemVerilogNamedElement> result = new();

        // include the declaration first (project-wide, this-file first)
        ISystemVerilogNamedElement? decl = at.IsReference ? at.ResolveDeclaration() : at;
        var seen = new HashSet<(string, int, int)>();
        if (decl is InMemoryElement d && d.DefinitionRange is { } dr && d.File is InMemoryFile df)
        {
            result.Add(new InMemoryElement(d.Name, d.Kind, dr, df, null));
            seen.Add((df.Id, dr.StartIndex, dr.EndIndex));
        }

        // all same-name elements across the project (skip the already-added declaration)
        foreach (InMemoryFile f in _files.Values)
        {
            foreach (InMemoryElement e in f.GetElementsByName(name))
            {
                if (e.DefinitionRange is { } r && seen.Add((f.Id, r.StartIndex, r.EndIndex)))
                {
                    result.Add(new InMemoryElement(e.Name, e.Kind, r, f, null));
                }
            }
        }
        return result;
    }

    public Task<ISystemVerilogDocument?> GetDocumentAsync(ISystemVerilogFile file, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(GetDocument(file));
    }

    public Task<ISystemVerilogNamedElement?> FindDefinitionAsync(ISystemVerilogFile file, int index, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(FindDefinition(file, index));
    }

    public Task<IReadOnlyList<ISystemVerilogNamedElement>> FindReferencesAsync(ISystemVerilogFile file, int index, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(FindReferences(file, index));
    }

    /// <summary>
    /// LSP textDocument/completion support: forwards to the file's
    /// CompletionContext based autocomplete entries.
    /// </summary>
    public IReadOnlyList<SystemVerilogCore.Completion.CompletionProvider.CompletionEntry>? GetCompletionItems(ISystemVerilogFile file, int index)
    {
        if (file is not InMemoryFile mem) return null;
        return mem.GetCompletionItems(index);
    }
}

// The item-tree node itself: the host's tree is SystemVerilogCore.Data's
// (VerilogItem), so a file IS a node instead of being wrapped by one. That is
// what removes the second tree (InMemoryTreeNode) - the hierarchy and the item
// tree are the same structure.
internal sealed class InMemoryFile : SystemVerilogCore.Data.VerilogItemFile,
    ISystemVerilogFile,
    SystemVerilogCore.Projects.IVerilogItem,
    // The parser-facing identity view: a parse records which file a diagnostic
    // came from, and the buffer has to answer that.
    SystemVerilogCore.Documents.IVerilogDocumentFile,
    // The parser-facing source file. The parse only needs the contract, so the
    // host presents itself as one instead of making every caller fetch the
    // plugin's VerilogFile (which is what kept six parse / provider call sites
    // naming the editor assembly).
    SystemVerilogCore.Documents.IVerilogSourceFile,
    // The write side of the parse result. The UI-free engine stores what it
    // parsed through these contracts (the editor fills the same slots while
    // accepting a parse result); without them the result is discarded and every
    // reader - hierarchy, completion, snippets, diagnostics - sees nothing.
    SystemVerilogCore.Documents.IVerilogSourceFileParseCache,
    SystemVerilogCore.Documents.IVerilogSourceFileInstanceCache,
    // What the project's name spaces need from a file: the declaration lookup
    // that resolves a name to its element. Without this the parse could not
    // register its building blocks (RegisterNameSpace.Register silently skips a
    // file that does not implement it), so the parse had to be handed the
    // plugin's VerilogFile. Implementing it here lets the parse take the
    // contract.
    SystemVerilogCore.Verilog.IVerilogNameSpaceFile,
    // Hands out the instance items this host derives, so the simulation setup
    // can read an instance's parse result without the editor's item tree.
    SystemVerilogCore.Documents.IVerilogInstanceItemSource,
    // The recording side of the same thing: the parser registers an instance it
    // parsed, because this host has no item tree to put a node in.
    SystemVerilogCore.Documents.IVerilogInstanceItemSourceProvider
{
    // ---- SystemVerilogCore.Verilog.IVerilogNameSpaceFile -------------------

    /// <summary>
    /// The root-level element called <paramref name="name"/>, read out of this
    /// file's own parse result. The name space uses it to resolve a name back to
    /// its declaration.
    /// </summary>
    /// <summary>
    /// The instance node called <paramref name="name"/>, derived from this
    /// file's parse result.
    /// </summary>
    /// <remarks>
    /// The editor answers from its item tree. This host has none, so it runs the
    /// same UI-free builder the hierarchy listing uses and hands back the node -
    /// which carries the instance's parameter-overridden parse, exactly what the
    /// simulation setup needs. Returning null means "no such instance", and the
    /// caller falls back to the definition file.
    /// </remarks>
    object? SystemVerilogCore.Documents.IVerilogInstanceItemSource.FindInstanceItem(string name)
    {
        try
        {
            // A parse the parser recorded itself (an instance of a module this
            // host declared) answers first: the builder derives the tree from
            // parse results, and the recorded result IS that instance's parse.
            lock (recordedInstances)
            {
                if (recordedInstances.TryGetValue(name, out var recorded)) return recorded;
            }

            // The builder's nodes do not carry the instance's own parse (it is
            // filled on expansion), so a lookup that must answer "what did this
            // instance parse to" also asks the instance cache - the same table
            // GetInstancedBuildingBlock reads.
            foreach (IVerilogTreeNode child in GetTreeNodeChildren(CreateTreeNode()))
            {
                if (!string.Equals(child.Name, name, StringComparison.Ordinal)) continue;

                // The instance's own parse is what this lookup has to answer
                // with, and an instance is parsed on demand: ask the item to
                // fill in its result before handing the node back.
                if (child is SystemVerilogCore.Data.VerilogItem item)
                {
                    item.ParseIfNeeded?.Invoke(item);
                }
                return child;
            }
        }
        catch (Exception)
        {
            // An unresolved instance must not fail the collection pass.
        }
        return null;
    }

    /// <summary>
    /// Instance parse results the parser recorded through
    /// <see cref="SystemVerilogCore.Documents.IVerilogInstanceItemSourceProvider"/>.
    ///
    /// <para>
    /// The editor keeps these as item-tree nodes; this host has no tree, so the
    /// parse results themselves are what a name lookup answers with. Guarded
    /// because a parse records from the parse thread while the hierarchy / menu
    /// requests read from the message loop.
    /// </para>
    /// </summary>
    private readonly Dictionary<string, SystemVerilogCore.Verilog.ParsedDocument> recordedInstances = new();

    void SystemVerilogCore.Documents.IVerilogInstanceItemSourceProvider.RegisterInstanceItem(
        string instanceName, SystemVerilogCore.Parsing.IParsedDocument parsedDocument)
    {
        if (string.IsNullOrEmpty(instanceName)) return;
        if (parsedDocument is not SystemVerilogCore.Verilog.ParsedDocument parsed) return;
        lock (recordedInstances)
        {
            recordedInstances[instanceName] = parsed;
        }
    }

    object? SystemVerilogCore.Verilog.IVerilogNameSpaceFile.FindRootNamedElement(string name)
    {
        SystemVerilogCore.Verilog.ParsedDocument? parsed = ParsedDocument;
        if (parsed?.Root == null) return null;
        return parsed.Root.NamedElements.TryGetValue(name, out var element) ? element : null;
    }

    string SystemVerilogCore.Verilog.IVerilogNameSpaceFile.Id => Id;

    string SystemVerilogCore.Verilog.IVerilogNameSpaceFile.ProjectName =>
        ProjectOwner?.Id ?? "";

    string SystemVerilogCore.Verilog.IVerilogNameSpaceFile.FileRelativePath =>
        ProjectOwner?.GetProjectRelativePath(AbsolutePath) ?? Id;

    SystemVerilogCore.Parsing.IParsedDocument?
        SystemVerilogCore.Verilog.IVerilogNameSpaceFile.ParsedResult => ParsedDocument;

    // ---- SystemVerilogCore.Documents.IVerilogSourceFileParseCache ----------
    // Forwards to the plugin-side file: the parse result has to land where the
    // editor's Updater reads it (see ParseFile).

    void SystemVerilogCore.Documents.IVerilogSourceFileParseCache.SetVerilogParsedResult(
        SystemVerilogCore.Parsing.IParsedDocument parsedDocument)
    {
        if (ParseFile is SystemVerilogCore.Documents.IVerilogSourceFileParseCache cache)
        {
            cache.SetVerilogParsedResult(parsedDocument);
        }
    }

    /// <summary>
    /// Records an instance parse result.
    ///
    /// <para>
    /// The write goes to <see cref="ParseFile"/> (the plugin-side file), not to
    /// this object. The READER is <c>InstanceTextFile.ParsedDocument</c>, which
    /// asks the plugin source file it wraps for the result - so the entry has to
    /// live in that file's table. Writing it here put it in a different table and
    /// the parameter-overridden result was never found: an instance click showed
    /// the declared parameter values (5 read as 8) and five hierarchy tests
    /// failed.
    /// </para>
    /// </summary>
    void SystemVerilogCore.Documents.IVerilogSourceFileInstanceCache.RegisterInstanceParsedDocument(
        string instanceKey, SystemVerilogCore.Parsing.IParsedDocument parsedDocument)
    {
        if (ParseFile is SystemVerilogCore.Documents.IVerilogSourceFileInstanceCache cache)
        {
            cache.RegisterInstanceParsedDocument(instanceKey, parsedDocument);
        }
    }

    void SystemVerilogCore.Documents.IVerilogSourceFileInstanceCache.ClearInstanceParsedDocuments()
    {
        if (ParseFile is SystemVerilogCore.Documents.IVerilogSourceFileInstanceCache cache)
        {
            cache.ClearInstanceParsedDocuments();
        }
    }

    // ---- SystemVerilogCore.Documents.IVerilogSourceFile --------------------
    //
    // The values come from the plugin-side file, because that is where the
    // parse result and the buffer live: the editor's Updater walks the item
    // tree and reads *that* object's parse result, so the two must be the same
    // store. Delegating here keeps this contract behaviourally identical to
    // handing the plugin file over - it only moves the one place that names
    // the editor type into this file instead of every call site.

    /// <summary>
    /// The plugin-side file this host parses with (the registered item when the
    /// file is in the item tree, otherwise one created on demand).
    /// </summary>
    private SystemVerilogCore.Documents.IVerilogSourceFile ParseFile =>
        _verilogFile ??= CreateVerilogFile();

    SystemVerilogCore.Parsing.IParsedDocument?
        SystemVerilogCore.Documents.IVerilogSourceFile.GetInstancedParsedDocument(string instanceKey) =>
        ParseFile.GetInstancedParsedDocument(instanceKey);

    SystemVerilogCore.Parsing.IParsedDocument?
        SystemVerilogCore.Documents.IVerilogSourceFile.VerilogParsedResult =>
        ParseFile.VerilogParsedResult;

    SystemVerilogCore.Documents.IVerilogTextDocument?
        SystemVerilogCore.Documents.IVerilogSourceFile.VerilogTextDocument =>
        ParseFile.VerilogTextDocument;

    ulong SystemVerilogCore.Documents.IVerilogSourceFile.VerilogTextDocumentVersion =>
        ParseFile.VerilogTextDocumentVersion;

    SystemVerilogCore.Projects.IVerilogProjectSettings?
        SystemVerilogCore.Documents.IVerilogSourceFile.ProjectSettings =>
        ParseFile.ProjectSettings;

    /// <summary>
    /// The project this file belongs to, as the source-file contract.
    ///
    /// <para>
    /// This is the <b>plugin</b> project (the shared stub), not the workspace
    /// project, and it has to stay that way: the instance parse-cache key starts
    /// with this project's <c>Name</c> (<c>ParsedDocument.KeyGenerator</c>), and
    /// the reader (<c>InstanceTextFile</c>) builds its key from its own
    /// <c>Project</c>, which is that same plugin project. Answering with the
    /// workspace project here made the two keys differ, so the
    /// parameter-overridden result was never found and an instance click showed
    /// the declared parameter values (5 read as 8).
    /// </para>
    /// </summary>
    SystemVerilogCore.Projects.IVerilogProject?
        SystemVerilogCore.Documents.IVerilogSourceFile.VerilogProject =>
        ParseFile.VerilogProject;

    string SystemVerilogCore.Documents.IVerilogSourceFile.Id => Id;

    /// <summary>
    /// Project-relative path, taken from the plugin-side file rather than
    /// derived here.
    ///
    /// <para>
    /// This value is part of the instance parse-cache key
    /// (<c>ParsedDocument.KeyGenerator</c>). The reader builds that key from the
    /// instance wrapper, whose path is the plugin item's <c>RelativePath</c>; if
    /// this host derived the path independently the two keys could differ (a
    /// file outside the workspace root falls back to the document URI) and the
    /// parameter-overridden result would never be found - the instance click
    /// then showed the declared parameter values.
    /// </para>
    /// </summary>
    string SystemVerilogCore.Documents.IVerilogSourceFile.FileRelativePath =>
        ParseFile.FileRelativePath;

    bool SystemVerilogCore.Documents.IVerilogSourceFile.IsSystemVerilog => IsSystemVerilog;

    /// <summary>
    /// No children: the language server derives the hierarchy from the parse
    /// results on demand rather than storing a mutable item tree.
    /// </summary>
    SystemVerilogCore.Projects.IVerilogItemList?
        SystemVerilogCore.Documents.IVerilogSourceFile.ChildItems => null;

    void SystemVerilogCore.Documents.IVerilogSourceFile.PrepareVerilogTextDocument(string text) =>
        ParseFile.PrepareVerilogTextDocument(text);

    SystemVerilogCore.Parsing.IVerilogDocumentParser?
        SystemVerilogCore.Documents.IVerilogSourceFile.CreateVerilogDocumentParser(
            SystemVerilogCore.Parsing.VerilogParseMode parseMode,
            System.Threading.CancellationToken? token) =>
        ParseFile.CreateVerilogDocumentParser(parseMode, token);

    System.Threading.Tasks.Task
        SystemVerilogCore.Documents.IVerilogSourceFile.AcceptVerilogParsedDocumentAsync(
            SystemVerilogCore.Parsing.IVerilogDocumentParser parser) =>
        ParseFile.AcceptVerilogParsedDocumentAsync(parser);

    string SystemVerilogCore.Documents.IVerilogDocumentFile.Id => Id;
    string SystemVerilogCore.Documents.IVerilogDocumentFile.RelativePath =>
        ProjectOwner?.GetProjectRelativePath(AbsolutePath) ?? Id;
    string SystemVerilogCore.Documents.IVerilogDocumentFile.Name =>
        System.IO.Path.GetFileName(AbsolutePath ?? Id) ?? Id;
    // ---- SystemVerilogCore.Projects.IVerilogItem ---------------------
    // The parser-facing view of a tree item. AbsolutePath is the identity the
    // language server has; the relative path is derived from the project root.

    string SystemVerilogCore.Projects.IVerilogItem.Name =>
        System.IO.Path.GetFileName(AbsolutePath ?? Id) ?? Id;

    string SystemVerilogCore.Projects.IVerilogItem.RelativePath =>
        ProjectOwner?.GetProjectRelativePath(AbsolutePath) ?? Id;

    /// <summary>
    /// This file's children, or null.
    ///
    /// <para>
    /// The language server has no item tree: its hierarchy is derived from the
    /// parse results on demand, not stored as mutable children. Null is the
    /// correct answer, and the parser simply skips the write.
    /// </para>
    /// </summary>
    SystemVerilogCore.Projects.IVerilogItemList?
        SystemVerilogCore.Projects.IVerilogItem.Items => null;

    private InMemoryDocument? _document;
    private readonly List<InMemoryElement> _allElements = new();
    private readonly Dictionary<string, List<InMemoryElement>> _byName = new();
    private readonly Dictionary<string, ISystemVerilogBuildingBlock> _buildingBlocks = new();
    private readonly List<ISystemVerilogNamedElement> _members = new();
    private readonly List<ISystemVerilogDiagnostic> _diagnostics = new();
    /// <summary>
    /// Guards <see cref="_diagnostics"/>. The list is written by the parse
    /// thread (SetDiagnostics) and read by the hierarchy listing (which runs on
    /// the LSP message loop), so an unguarded enumeration could throw
    /// "Collection was modified" and fail the whole rtl/hierarchy request.
    /// </summary>
    private readonly object _diagnosticsLock = new();
    /// <summary>Manually registered symbols (AddSymbol); take precedence over parser output.</summary>
    private readonly List<ISystemVerilogNamedElement> _manualList = new();
    private bool _manualSymbols;
    private bool _built;

    public InMemoryFile(string id, string? absolutePath, bool isSystemVerilog, string text)
        : this(id, absolutePath, isSystemVerilog, text, 0)
    {
    }

    /// <param name="version">
    /// The client's document version, or 0 to start a fresh buffer's default.
    /// Cached parse results are validated against it.
    /// </param>
    public InMemoryFile(
        string id, string? absolutePath, bool isSystemVerilog, string text, ulong version)
    {
        Id = id;
        AbsolutePath = absolutePath;
        IsSystemVerilog = isSystemVerilog;
        _codeDocument = new InMemoryCodeDocument(text, version) { Owner = this };
    }

    /// <summary>
    /// Lazily runs the lightweight parser on the document text. Skipped when
    /// symbols were registered manually (AddSymbol), so callers that build
    /// the symbol table themselves keep full control.
    /// </summary>
    private void EnsureBuilt()
    {
        // Serialise the build: a large workspace is parsed in the background at
        // initialize, and the hierarchy expand path may call EnsureBuilt on the
        // same file concurrently. Without the lock a second caller could return
        // before BuildSymbols finished (the _built flag is set first), leaving
        // the dependency unregistered and the Updater dropping the instance.
        lock (_buildLock)
        {
            if (_built || _manualSymbols) return;
            _built = true;
            BuildSymbols(((InMemoryCodeDocument)CodeDocument).GetText());
        }
    }

    private readonly object _buildLock = new();

    /// <summary>
    /// Forces the (lazy) symbol build immediately. Called by the LSP host on
    /// didOpen / didChange so queries against the freshly edited text always
    /// see real-parser results instead of a lightweight fallback on the very
    /// first query.
    /// </summary>
    internal void ForceBuild()
    {
        EnsureBuilt();
    }

    /// <summary>
    /// Parses this file if it has not been built yet. Used by the hierarchy
    /// expand path to make sure every instantiated module is registered in the
    /// project name spaces before the Updater walks the instance tree (an
    /// unparsed dependency is silently dropped by the Updater).
    /// </summary>
    internal void EnsureBuiltForResolve()
    {
        EnsureBuilt();
    }

    /// <summary>
    /// True once this file's symbols have been built (i.e. it was parsed at
    /// least once). Used by the workspace rescan to identify the files that
    /// still need a (re-)parse.
    /// </summary>
    internal bool IsBuilt => _built;

    /// <summary>
    /// Current text of the in-memory document.
    /// </summary>
    internal string CodeDocumentText => ((InMemoryCodeDocument)CodeDocument).GetText();

    /// <summary>
    /// Replaces the document text (used by didSave when the saved content
    /// differs from what didChange delivered, e.g. format-on-save).
    /// </summary>
    internal void SetText(string text)
    {
        // Keep the version the previous buffer reported: a new document starts
        // at its own default, so replacing the buffer must carry the client's
        // version forward. Anything that decides "is this cached parse still
        // valid" compares versions, and a reset to 1 would make an edited file
        // look unchanged.
        SetText(text, _codeDocument?.Version ?? 0);
    }

    /// <summary>
    /// Replaces the buffer's text with <paramref name="text"/>, stamped with
    /// <paramref name="version"/> - the client's <c>didChange</c> version, so the
    /// document's version keeps tracking the editor's.
    /// </summary>
    internal void SetText(string text, ulong version)
    {
        // Keep the owner: a parse drops a diagnostic when the buffer belongs to
        // no file, so replacing the document without it silently loses every
        // message for the edited text.
        _codeDocument = new InMemoryCodeDocument(text, version) { Owner = this };
        _document = null;
        _verilogFile = null;

        // The cached parse result describes the OLD text, so it must not be
        // reused: mark the file unbuilt and drop the symbol tables. A fresh
        // InMemoryFile used to provide this implicitly (AddOrUpdateFile created
        // one on every update), but the entry is now reused so that per-document
        // state - SelectedInstance - survives an edit.
        lock (_buildLock)
        {
            _allElements.Clear();
            _byName.Clear();
            _buildingBlocks.Clear();
            _members.Clear();
            lock (_diagnosticsLock) { _diagnostics.Clear(); }
            _parsedDocument = null;
            _document = null;
            _built = false;
            _cachedTokens = null;
        }
    }

    /// <summary>
    /// Re-runs the parse when the previous pass reported at least one error.
    /// Used by the workspace-wide second parse pass: a cross-file reference
    /// cannot resolve while the dependency is still unregistered, so the file
    /// that reported "unfound module" during the first pass is parsed again
    /// after every file has been registered (same idea as the editor's
    /// multi-pass ParseHierarchy).
    /// </summary>
    internal void RebuildIfHasErrors()
    {
        if (_manualSymbols) return;
        if (!_built) return;                 // never parsed: nothing to retry
        if (_parsedDocument == null) return;
        if (!HasErrors()) return;
        Rebuild();
    }

    private bool HasErrors()
    {
        lock (_diagnosticsLock)
        {
            foreach (ISystemVerilogDiagnostic d in _diagnostics)
            {
                if (d.Severity == SystemVerilogSeverity.Error) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Discards the current parse result and parses the current text again.
    /// </summary>
    internal void Rebuild()
    {
        if (_manualSymbols) return;
        // Same lock as EnsureBuilt: a background workspace parse and a didChange
        // rebuild must not interleave (one could clear the lists while the other
        // is still filling them).
        lock (_buildLock)
        {
            _allElements.Clear();
            _byName.Clear();
            _buildingBlocks.Clear();
            _members.Clear();
            lock (_diagnosticsLock) { _diagnostics.Clear(); }
            _parsedDocument = null;
            _document = null;
            _built = false;
            // drop the cached plugin file so the new parse uses a fresh document
            _verilogFile = null;
        }
        EnsureBuilt();
    }

    // ------------------------------------------------------------------
    // RTL hierarchy (NavigatePanel equivalent) for the VS Code tree view
    // ------------------------------------------------------------------


    /// <summary>
    /// Whether expanding this file would show any child node. Used for the
    /// expand arrow in the folder listing, which runs for every file in a
    /// directory: it must stay cheap, so it inspects the parse result directly
    /// instead of running the editor's Updater (which materialises the whole
    /// instance tree).
    /// </summary>
    internal bool HasHierarchyChildren()
    {
        EnsureBuilt();
        if (_parsedDocument?.Root == null) return false;

        foreach (SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock block
                 in _parsedDocument.Root.BuildingBlocks.Values)
        {
            if (block.GetBuildingBlockInstantiations().Count > 0) return true;
        }
        return false;
    }

    /// <summary>
    /// The root node of this file's instance tree.
    ///
    /// <para>
    /// The click path walks the same tree the listing shows, so both start here
    /// instead of from the editor's item tree. Identity is taken from this
    /// in-memory file (the plugin item would give the same values - the item
    /// tree is keyed by this relative path).
    /// </para>
    /// </summary>
    internal SystemVerilogCore.Data.VerilogItem CreateTreeNode() => this;

    /// <summary>
    /// Children of the node addressed by <paramref name="nodePath"/> (an empty
    /// path means the file's first level), produced by the UI-free tree builder
    /// (<see cref="VerilogTreeBuilder"/>) - the same rules the editor's
    /// NavigatePanel applies, so the LSP view and the editor cannot drift apart
    /// (same building-block rules, same instance-array handling, same include /
    /// imported-package children).
    ///
    /// <para>
    /// Like the editor, expansion is lazy: the builder is run for the node being
    /// expanded (the file itself for the first level, the instance for a deeper
    /// level), which is exactly what the editor does when a node is expanded.
    /// Running it for the whole tree up front would parse every instantiated
    /// module eagerly.
    /// </para>
    ///
    /// <para>
    /// The plugin item is the one registered in the shared
    /// <see cref="InMemoryProject.PluginProject"/> item tree (see
    /// <see cref="InMemoryProject.RegisterPluginItem"/>); the Updater runs
    /// UI-free (it only touches <c>Data.Item.Items</c>), which the LSP host
    /// relies on.
    /// </para>
    /// </summary>
    internal List<HierarchyNodeDescriptor> GetHierarchyChildren(IReadOnlyList<string> instancePath)
    {
        EnsureBuilt();
        List<HierarchyNodeDescriptor> result = new();
        if (_parsedDocument?.Root == null) return result;

        // The root node IS this file's item in the project's tree: there is no
        // second tree, so the listing walks the same structure the parser, the
        // include factory and the click path use.
        //
        // The path is a chain of child NAMES, not indexes: an index would point
        // at a different node as soon as a sibling is added or removed between
        // two requests, which is exactly what the opaque expand token has to
        // survive.
        IVerilogTreeNode current = this;
        List<string> parentSegments = new();
        foreach (string segment in instancePath)
        {
            IReadOnlyList<IVerilogTreeNode> children = GetTreeNodeChildren(current);
            IVerilogTreeNode? next = null;
            foreach (IVerilogTreeNode candidate in children)
            {
                if (string.Equals(candidate.Name, segment, StringComparison.Ordinal))
                {
                    next = candidate;
                    break;
                }
            }
            if (next == null) return result;   // stale token: answer with nothing
            current = next;
            parentSegments.Add(next.Name);
        }

        // The instance path accumulates from THIS file's root (the walk above
        // starts at pluginFile), so the chain is only meaningful together with
        // this file as its base. Feeding the immediate parent document instead
        // (current.RelativePath) produced an unresolvable pair for depth >= 2:
        // the chain still carried the ancestors (e.g. ["aaabb", "SS"]) while
        // the base file was the parent (mod2.v), which does not declare
        // "aaabb". Both the expand token and the click's instance path are
        // therefore based on THIS file, and the client simply echoes the chain
        // back (see CreateDescriptor -> ExpandUri / ParentUri).
        foreach (IVerilogTreeNode child in GetTreeNodeChildren(current))
        {
            HierarchyNodeDescriptor descriptor = CreateTreeNodeDescriptor(child);
            descriptor.InstancePathSegments.AddRange(parentSegments);
            descriptor.InstancePathSegments.Add(child.Name);
            descriptor.InstancePath = string.Join(".", descriptor.InstancePathSegments);
            result.Add(descriptor);
        }
        return result;
    }

    /// <summary>
    /// Runs the UI-free tree builder on <paramref name="node"/> and returns its
    /// children.
    ///
    /// <para>
    /// Expansion is lazy, like the editor's: the builder runs for the node being
    /// expanded (the file for the first level, the instance for a deeper one).
    /// Building the whole tree up front would parse every instantiated module
    /// eagerly.
    /// </para>
    /// </summary>
    private IReadOnlyList<IVerilogTreeNode> GetTreeNodeChildren(IVerilogTreeNode node)
    {
        // The node IS an item of the project's tree (SystemVerilogCore.Data),
        // so its children are that item's Items - there is no second tree to
        // keep in step. The updater applies the builder's rules to that one
        // structure and returns what it registered.
        if (node is not SystemVerilogCore.Data.VerilogItem item)
        {
            return Array.Empty<IVerilogTreeNode>();
        }

        InMemoryProject? project = ProjectOwner;
        if (project == null) return Array.Empty<IVerilogTreeNode>();

        try
        {
            EnsureWorkspaceBuilt();

            lock (_hierarchyUpdateSemaphore)
            {
                // A file lists its own building blocks; an instance lists the
                // instantiations of the block it was parsed as (which the item
                // parses on demand through its hook).
                string? buildingBlockName = item is SystemVerilogCore.Data.VerilogInstanceItem instance
                    ? instance.InstancedBuildingBlockName
                    : null;

                return SystemVerilogCore.Data.VerilogTreeUpdater.Update(
                    item,
                    new SystemVerilogCore.Data.VerilogItemFactory(project, ParseInstanceItem),
                    buildingBlockName);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"rtl/hierarchy: tree build failed for {node.Name}: {ex.Message}");
        }
        return item.Items.GetSnapShot();
    }

    /// <summary>
    /// Parses <paramref name="instantiation"/> as an instance of its source
    /// block, with its parameter overrides applied.
    /// </summary>
    private static SystemVerilogCore.Verilog.ParsedDocument? ParseInstanceNode(
        InMemoryFile source,
        SystemVerilogCore.Verilog.Items.IBuildingBlockInstantiation instantiation)
    {
        string? moduleName = instantiation.SourceName;
        Dictionary<string, SystemVerilogCore.Verilog.Expressions.Expression>? overrides =
            instantiation.ParameterOverrides;
        if (string.IsNullOrEmpty(moduleName) || overrides == null) return null;

        // Same reason as ParseSystemVerilog: the instance result is recorded on
        // the plugin file, which is where InstanceTextFile.ParsedDocument reads
        // it back from (keyed by module name + parameter overrides).
        pluginVerilog.Data.VerilogFile? pluginFile = source.GetPluginVerilogFileForParse();
        if (pluginFile == null) return null;

        return SystemVerilogCore.Parsing.ParseEngine.ParseInstanceAsync(
            source.CodeDocumentText,
            pluginFile,
            moduleName,
            overrides,
            null,
            source.CodeDocument as SystemVerilogCore.Documents.IVerilogTextDocument)
            .GetAwaiter().GetResult();
    }

    /// <summary>
    /// Builds the client-facing descriptor for a tree node.
    /// </summary>
    private HierarchyNodeDescriptor CreateTreeNodeDescriptor(IVerilogTreeNode node)
    {
        HierarchyNodeDescriptor descriptor = new()
        {
            Label = node.Name,
            Detail = DescribeTreeNode(node),
            // Clicking the node opens the node's OWN file, exactly like the
            // editor's NavigatePanel: selecting a module instance shows the
            // instantiated module's source, not the file the instantiation is
            // written in.
            Uri = ResolveTreeNodeUri(node),
            // Expanding has to look the node up in the tree that was walked to
            // produce it, and that walk started at THIS file (the node's
            // InstancePathSegments are a chain from this file's root), so the base
            // document is this file - not the immediate parent.
            ExpandUri = Id,
            ParentUri = Id,
            HasChildren = HasTreeNodeChildren(node),
            Icon = ResolveTreeNodeIcon(node),
        };

        // Click-to-jump position: the declaration of the instantiated block in the
        // file the node opens (the instantiation statement's position belongs to
        // the parent document, which is no longer the file being opened).
        if (node is SystemVerilogCore.Data.VerilogInstanceItem instance
            && instance.InstancedBuildingBlock?.NameReference != null)
        {
            SystemVerilogCore.Documents.IVerilogTextDocument? instancedDocument =
                (instance.InstancedBuildingBlock.File as CodeEditor2.Data.TextFile)?.CodeDocument;
            if (instancedDocument != null)
            {
                int index = instance.InstancedBuildingBlock.NameReference.Index;
                descriptor.StartLine = GetLineOfIndex(instancedDocument, index);
                descriptor.StartCharacter = GetCharacterOfIndex(instancedDocument, index);
            }
        }

        // absolute paths for the file operations (Add / Delete / Open in
        // Explorer). The node's RelativePath is workspace-relative, so resolve it
        // against the workspace roots here instead of in the client.
        string? fsPath = ResolveTreeNodeAbsolutePath(node);
        descriptor.FsPath = fsPath;
        if (!string.IsNullOrEmpty(fsPath))
        {
            descriptor.DirPath = Path.GetDirectoryName(fsPath);
        }
        return descriptor;
    }

    /// <summary>
    /// Whether expanding <paramref name="node"/> would show children, so the
    /// client can draw the arrow before the children are requested.
    /// </summary>
    private static bool HasTreeNodeChildren(IVerilogTreeNode node)
    {
        SystemVerilogCore.Tree.VerilogTreeNodeKind kind = node.Kind;

        if (kind == SystemVerilogCore.Tree.VerilogTreeNodeKind.File)
        {
            SystemVerilogCore.Verilog.ParsedDocument? parsed =
                node.ParsedResult as SystemVerilogCore.Verilog.ParsedDocument;
            if (parsed?.Root == null) return false;
            foreach (SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock block
                     in parsed.Root.BuildingBlocks.Values)
            {
                if (block.GetBuildingBlockInstantiations().Count > 0) return true;
            }
            return false;
        }

        if (kind is SystemVerilogCore.Tree.VerilogTreeNodeKind.ImportedPackage
            or SystemVerilogCore.Tree.VerilogTreeNodeKind.Header)
        {
            return false;
        }

        // An instance is expandable when the block it instantiates declares a
        // further instantiation that resolves, which is exactly what the builder
        // will turn into children.
        if (node is SystemVerilogCore.Data.VerilogInstanceItem { InstancedBuildingBlock: { } instanced })
        {
            return HasResolvableChildInstantiation(instanced);
        }
        return false;
    }

    private static string? DescribeTreeNode(IVerilogTreeNode node)
    {
        return node.Kind switch
        {
            SystemVerilogCore.Tree.VerilogTreeNodeKind.ImportedPackage => node.Name,
            SystemVerilogCore.Tree.VerilogTreeNodeKind.Header => node.RelativePath,
            _ => node.Name,
        };
    }

    private static string ResolveTreeNodeIcon(IVerilogTreeNode node)
    {
        // An interface instantiated through the module path still shows the
        // interface icon: the node's kind is derived from the block it resolved.
        return node.Kind switch
        {
            SystemVerilogCore.Tree.VerilogTreeNodeKind.InterfaceInstance => "interface",
            SystemVerilogCore.Tree.VerilogTreeNodeKind.ImportedPackage => "package",
            SystemVerilogCore.Tree.VerilogTreeNodeKind.Header => "header",
            _ => "module",
        };
    }

    private string ResolveTreeNodeUri(IVerilogTreeNode node)
    {
        string? uri = ProjectOwner?.GetUriForRelativePath(node.RelativePath);
        return uri ?? Id;
    }

    private string? ResolveTreeNodeAbsolutePath(IVerilogTreeNode node)
    {
        string? relativePath = node.RelativePath;
        if (string.IsNullOrEmpty(relativePath)) return null;

        InMemoryProject? project = ProjectOwner;
        if (project == null) return null;

        string normalized = relativePath.Replace('\\', '/').TrimStart('/');
        foreach (string root in project.WorkspaceRoots)
        {
            string candidate = Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>
    /// Runs the editor's NavigatePanel update code on <paramref name="item"/>
    /// and returns its (now populated) children.
    ///
    /// <para>
    /// An instance (module / interface) is parsed on demand first, exactly like
    /// the editor: expanding a node parses the instantiated module (with the
    /// instance's parameter overrides) and then runs the Updater. Without the
    /// parse the instance has no <c>VerilogParsedDocument</c> and the Updater
    /// would leave <c>Items</c> empty.
    /// </para>
    ///
    /// <para>
    /// Everything here is UI-free: <c>CreateDocumentParser</c> /
    /// <c>ParseAsync</c> / <c>AcceptParsedDocumentAsync</c> only touch the
    /// plugin data model (the editor-side colour/refresh step is guarded by the
    /// headless checks in those methods).
    /// </para>
    /// </summary>
    /// <summary>
    /// Builds every workspace file that has not been parsed yet, so the editor's
    /// Updater can resolve the instantiations of the module being expanded.
    ///
    /// <para>
    /// The Updater silently drops an instantiation whose source module is not
    /// parsed yet (the DefinitionNameSpace has no entry for it), so expanding a
    /// file before its dependencies were parsed showed an empty level - which
    /// happens on a large workspace, where initialize parses in the background
    /// and the user expands a node before the background pass reaches the
    /// dependency. Building the remaining files here keeps the level complete.
    /// </para>
    ///
    /// <para>
    /// Cheap after the first expand: every file is flagged built, so subsequent
    /// calls are a no-op loop. The parse is synchronous and UI-free.
    /// </para>
    /// </summary>
    private void EnsureWorkspaceBuilt()
    {
        EnsureProjectBuilt(ProjectOwner);
    }

    /// <summary>
    /// Builds every file of <paramref name="project"/> that has not been parsed
    /// yet, so code that resolves cross-file references (the editor's Updater,
    /// <c>SimulationSetup</c>) sees the whole workspace instead of only the
    /// documents that happen to be open.
    ///
    /// <para>
    /// <c>initialize</c> only scans the file list; parsing is lazy (and happens
    /// in the background on a large workspace). A request that walks
    /// instantiations - the hierarchy tree, the node menu's simulation setup -
    /// therefore has to finish the parse first, otherwise the dependencies are
    /// missing from the definition namespace and the collected list is
    /// incomplete.
    /// </para>
    /// </summary>
    internal static void EnsureProjectBuilt(InMemoryProject? project)
    {
        if (project == null) return;
        foreach (ISystemVerilogFile file in project.Files)
        {
            if (file is InMemoryFile mem) mem.EnsureBuiltForResolve();
        }
    }

    /// <summary>
    /// Parses an instance whose <c>VerilogParsedDocument</c> is still missing
    /// (an instance is parsed lazily on expand, like the editor). The file root
    /// itself is already parsed by <see cref="EnsureBuilt"/>.
    /// </summary>
    private static void EnsureInstanceParsed(SystemVerilogCore.Documents.IVerilogSourceFile item)
    {
        // Re-parse when the parse result is stale: an instance caches the
        // ParsedDocument produced from its source file (keyed by module +
        // parameter overrides). When that source file is edited (didChange)
        // the instance's cached parse still reflects the old text, so the
        // hierarchy under a parent would keep showing the previous
        // instantiations. CheckDirty() compares the document version and sets
        // ReparseRequested, exactly like the editor; both are host concerns, so
        // they stay behind the editor's file type.
        if (item is not pluginVerilog.Data.IVerilogRelatedFile editorFile) return;
        editorFile.CheckDirty();
        if (editorFile.VerilogParsedDocument != null && !editorFile.ReparseRequested) return;

        SystemVerilogCore.Parsing.IVerilogDocumentParser? parser =
            item.CreateVerilogDocumentParser(
                SystemVerilogCore.Parsing.VerilogParseMode.BackgroundParse, null);
        if (parser == null) return;

        parser.ParseAsync().GetAwaiter().GetResult();
        item.AcceptVerilogParsedDocumentAsync(parser).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Serialises the editor's Updater runs. The Updater swaps
    /// <c>Data.Item.Items</c> under its own semaphore; sharing one instance
    /// across files keeps concurrent hierarchy requests from interleaving.
    /// </summary>
    private static readonly SemaphoreSlim _hierarchyUpdateSemaphore = new(1, 1);

    /// <summary>
    /// Fills in an instance item's parse result so its children can be listed.
    ///
    /// <para>
    /// Installed on every instance node the factory creates
    /// (<see cref="SystemVerilogCore.Data.VerilogItemFactory"/>), so the tree
    /// walker can ask the NODE to become expandable instead of this host keeping
    /// a second tree that knows how. The instance is parsed AS ITSELF (with the
    /// parameter overrides written at the instantiation), because a
    /// <c>generate if</c> branch depends on them.
    /// </para>
    ///
    /// <para>
    /// The node names the file to parse through its relative path, which is the
    /// instantiated module's source - the file whose plain parse already exists,
    /// and whose parameter-overridden variant this produces.
    /// </para>
    /// </summary>
    private void ParseInstanceItem(SystemVerilogCore.Data.VerilogItem item)
    {
        if (item is not SystemVerilogCore.Data.VerilogInstanceItem instance) return;

        // The block's own file parse is enough when the node only stands for a
        // building block a multi-block file lists (it carries no instantiation).
        if (instance.InstantiatingItem is not { } instantiating)
        {
            instance.ParsedResult = instance.InstancedBuildingBlock?.File?.VerilogParsedResult;
            return;
        }

        InMemoryFile? source = ProjectOwner?.GetFileForRelativePath(instance.RelativePath);
        if (source == null)
        {
            // Not a loaded file (an unresolved cross-project instance): fall
            // back to the definition's plain parse so the node is not left
            // unexpandable for a reason the tree cannot express.
            instance.ParsedResult = instance.InstancedBuildingBlock?.File?.VerilogParsedResult;
            return;
        }

        source.EnsureBuiltForResolve();

        // Re-parse when the source changed after this instance was parsed.
        //
        // The instance cache is keyed by module name and parameter overrides,
        // which do not change when the TEXT does, and the node keeps its own
        // result - so without this an edit under a dependency would keep listing
        // the old instantiations. The versions are the data: the instance's
        // parse carries the source version it was parsed from, and the file's
        // current parse carries the text's version.
        // The instance's cached result is only valid while the SOURCE it was
        // parsed from is unchanged. The cache key (module name + parameter
        // overrides) does not include the text, so an edited dependency would
        // otherwise keep listing its previous instantiations under every parent.
        // The document version is the client's didChange version (see SetText),
        // so comparing it is what detects the edit.
        if (IsInstanceParseCurrent(instance, source)) return;

        SystemVerilogCore.Verilog.ParsedDocument? parsed = null;
        try
        {
            parsed = ParseInstanceNode(source, instantiating);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"rtl/hierarchy: instance parse failed for {item.Name}: {ex.Message}");
        }

        instance.ParsedResult = parsed ?? source.ParsedDocument;
        instanceParseVersion.AddOrUpdate(
            instance, new InstanceParseStamp { Version = source.DocumentVersion });
    }

    /// <summary>
    /// Whether <paramref name="instance"/>'s cached parse still describes
    /// <paramref name="source"/>.
    ///
    /// <para>
    /// The instance cache is keyed by module name and parameter overrides,
    /// neither of which changes when the TEXT does, and the node keeps its own
    /// result - so an edit under a dependency would otherwise keep listing the
    /// previous instantiations under every parent. The source's document version
    /// is the client's <c>didChange</c> version (see <see cref="SetText"/>), so
    /// comparing it detects the edit.
    /// </para>
    /// </summary>
    private bool IsInstanceParseCurrent(
        SystemVerilogCore.Data.VerilogInstanceItem instance, InMemoryFile source)
    {
        if (instance.ParsedResult == null) return false;
        return instanceParseVersion.TryGetValue(instance, out InstanceParseStamp? stamp)
            && stamp.Version == source.DocumentVersion;
    }

    /// <summary>
    /// The source version each instance node was parsed from. Held weakly so a
    /// node dropped by a tree update does not stay alive here.
    /// </summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        SystemVerilogCore.Data.VerilogInstanceItem, InstanceParseStamp> instanceParseVersion = new();

    /// <summary>
    /// The source version an instance node was parsed from. A class because a
    /// weak table's value cannot be a bare value type.
    /// </summary>
    private sealed class InstanceParseStamp
    {
        public ulong Version;
    }

    /// <summary>
    /// The plugin-side <see cref="pluginVerilog.Data.VerilogFile"/> for this
    /// in-memory file (the item the editor's NavigatePanel update code
    /// operates on). Null when the file is not registered in the plugin item
    /// tree (no workspace root yet).
    /// </summary>
    private pluginVerilog.Data.VerilogFile? GetPluginVerilogFile()
    {
        string? relativePath = ProjectOwner?.GetProjectRelativePath(AbsolutePath);
        if (string.IsNullOrEmpty(relativePath)) return null;
        return ProjectOwner?.GetPluginItem(relativePath) as pluginVerilog.Data.VerilogFile;
    }

    /// <summary>
    /// The plugin item for another file of the project, addressed by its
    /// document URI. Used to walk the instance tree of the file an
    /// instantiation is written in (which is not this file when the node being
    /// opened is the instantiated module).
    /// </summary>
    private pluginVerilog.Data.VerilogFile? GetPluginFileForUri(string? uri)
    {
        if (string.IsNullOrEmpty(uri)) return null;
        InMemoryProject? project = ProjectOwner;
        if (project == null) return null;
        if (project.FindFile(uri) is not InMemoryFile file) return null;
        string? relativePath = project.GetProjectRelativePath(file.AbsolutePath);
        if (string.IsNullOrEmpty(relativePath)) return null;
        return project.GetPluginItem(relativePath) as pluginVerilog.Data.VerilogFile;
    }

    /// <summary>
    /// Converts one NavigatePanel <see cref="CodeEditor2.Data.Item"/> (a
    /// module / interface instance, an imported package, an include header
    /// instance, ...) into a hierarchy node descriptor. Children are resolved
    /// lazily on expansion (see <see cref="GetHierarchyChildren"/>), so only
    /// the expandability is recorded here.
    /// </summary>
    private HierarchyNodeDescriptor CreateDescriptor(CodeEditor2.Data.Item item)
    {
        HierarchyNodeDescriptor node = new()
        {
            Label = item.Name,
            Detail = DescribeItem(item),
            // Clicking the node opens the item's OWN file, exactly like the
            // editor's NavigatePanel: selecting a module instance calls
            // SetTextFileAsync(instance) and shows the instantiated module's
            // source, not the file the instantiation is written in. (Opening
            // the parent file here was the bug: clicking "AAA" under
            // PartialAssign.sv opened PartialAssign.sv instead of
            // moduleSample.v.)
            Uri = ResolveItemUri(item),
            // Expanding has to look the instance up in the item tree that was
            // walked to produce it. That walk started at THIS file and the
            // node's InstancePathSegments are a chain from this file's root, so
            // the base document is this file - not the immediate parent
            // (current.RelativePath). With the parent as base, a depth-2 node
            // carried the ancestors in its chain ("aaabb/SS") while being
            // resolved in mod2.v, which does not declare "aaabb": expansion
            // returned nothing and, worse, clicking it fell back to a plain
            // file parse (parameter defaults instead of the instance's
            // overrides).
            ExpandUri = Id,
            // The client echoes this back in rtl/reparse so the server can walk
            // the instance tree of THIS file and parse the document AS this
            // instance (parameter overrides applied). Same base as the path.
            ParentUri = Id,
            HasChildren = CanExpand(item),
            Icon = ResolveItemIcon(item),
            Badge = ResolveItemBadge(item),
            IconColor = ResolveItemIconColor(item),
        };

        // Click-to-jump position, resolved against the file the node OPENS (the
        // instantiated module's own source), so the caret lands on the module
        // declaration there. The instantiation statement's position belongs to
        // the parent document, which is no longer the file being opened.
        SystemVerilogCore.Verilog.Items.IBuildingBlockInstantiation? inst = GetInstantiatingItem(item);
        SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock? instanced = null;
        try
        {
            instanced = inst?.GetInstancedBuildingBlock();
        }
        catch (Exception)
        {
            // an unresolved cross-project instance may throw; the position is
            // cosmetic, so never fail the listing over it
        }
        if (instanced?.NameReference != null
            && instanced.File is CodeEditor2.Data.TextFile instancedFile
            // The parser contract already exposes Length / GetLineAt /
            // GetLineStartIndex, so the position can be resolved without the
            // editor's concrete CodeDocument.
            && instancedFile.CodeDocument is SystemVerilogCore.Documents.IVerilogTextDocument instancedDocument)
        {
            node.StartLine = GetLineOfIndex(instancedDocument, instanced.NameReference.Index);
            node.StartCharacter = GetCharacterOfIndex(instancedDocument, instanced.NameReference.Index);
        }

        // absolute paths for the file operations (Add / Delete / Open in
        // Explorer). The item's RelativePath is workspace-relative, so resolve
        // it against the workspace roots here instead of in the client.
        string? fsPath = ResolveItemAbsolutePath(item);
        node.FsPath = fsPath;
        if (!string.IsNullOrEmpty(fsPath))
        {
            node.DirPath = Path.GetDirectoryName(fsPath);
        }
        return node;
    }

    /// <summary>
    /// Absolute path of the file behind a NavigatePanel item, or null when it
    /// cannot be resolved (no workspace root yet). Used for the file operations
    /// so the client never has to join paths itself.
    /// </summary>
    private string? ResolveItemAbsolutePath(CodeEditor2.Data.Item item)
    {
        string? relativePath = item.RelativePath;
        if (string.IsNullOrEmpty(relativePath)) return null;

        InMemoryProject? project = ProjectOwner;
        if (project == null) return null;

        string normalized = relativePath.Replace('\\', '/').TrimStart('/');
        foreach (string root in project.WorkspaceRoots)
        {
            string candidate = Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>
    /// Whether expanding <paramref name="item"/> would show children, so the
    /// client can draw the expand arrow before the children are requested.
    ///
    /// <para>
    /// An instance is expandable when the module / interface it instantiates
    /// declares further instantiations. The instance's own parse result is not
    /// available yet (it is parsed lazily on expansion, like the editor), so
    /// the check resolves the instantiated building block from the parse of its
    /// source file — which is already loaded for the workspace.
    /// </para>
    /// </summary>
    private static bool CanExpand(CodeEditor2.Data.Item item)
    {
        // module / interface instance: look at the instantiated building block
        SystemVerilogCore.Verilog.Items.IBuildingBlockInstantiation? inst = GetInstantiatingItem(item);
        SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock? instanced = inst?.GetInstancedBuildingBlock();
        if (instanced != null)
        {
            return HasResolvableChildInstantiation(instanced);
        }

        // imported package / include header (or an instance whose source could
        // not be resolved): fall back to the item's own parse result
        if (item is not SystemVerilogCore.Documents.IVerilogSourceFile verilogItem) return false;
        SystemVerilogCore.Verilog.ParsedDocument? parsed =
            verilogItem.VerilogParsedResult as SystemVerilogCore.Verilog.ParsedDocument;
        if (parsed?.Root == null) return false;

        foreach (SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock block
                 in parsed.Root.BuildingBlocks.Values)
        {
            if (block.GetBuildingBlockInstantiations().Count > 0) return true;
        }
        return false;
    }

    /// <summary>
    /// The instantiating item behind a NavigatePanel item, used for the
    /// click-to-jump position. Module / interface instances keep a weak
    /// reference to the instantiation they were created from.
    /// </summary>
    /// <summary>
    /// True when an instantiated building block declares at least one further
    /// instantiation that the editor's Updater will actually materialise (a
    /// module or interface instance whose source resolves). Only instantiations
    /// the Updater turns into child items count, so the expand arrow never
    /// appears for a node that would expand to nothing (e.g. an instance of an
    /// undefined module, which the Updater silently skips).
    /// </summary>
    private static bool HasResolvableChildInstantiation(
        SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock block)
    {
        foreach (SystemVerilogCore.Verilog.Items.IBuildingBlockInstantiation inst
                 in block.GetBuildingBlockInstantiations())
        {
            // The Updater only creates child items for module / interface
            // instantiations; program / udp / bind instantiations have no
            // navigate-node children.
            if (inst is not (SystemVerilogCore.Verilog.Items.ModuleInstantiation
                             or SystemVerilogCore.Verilog.Items.InterfaceInstance)) continue;

            if (inst.GetInstancedBuildingBlock() != null) return true;
        }
        return false;
    }

    private static SystemVerilogCore.Verilog.Items.IBuildingBlockInstantiation? GetInstantiatingItem(
        CodeEditor2.Data.Item item)
    {
        // The node contract answers this for every instance kind, so the
        // hierarchy no longer names the editor's node classes.
        return (item as SystemVerilogCore.Documents.IVerilogHierarchyNode)?.InstantiatingItem;
    }

    /// <summary>
    /// Short description shown next to the node label: the instantiated type
    /// for instances, the package name for imported packages, the file path for
    /// include headers.
    /// </summary>
    private static string? DescribeItem(CodeEditor2.Data.Item item)
    {
        // A hierarchy node answers with its own readable name (instance name /
        // package name / header path); anything else is a plain file, whose
        // relative path is the useful detail.
        if (item is SystemVerilogCore.Documents.IVerilogHierarchyNode node)
        {
            return node.HierarchyNodeName;
        }
        return item.RelativePath;
    }

    /// <summary>
    /// Icon name for a NavigatePanel item, decided from what the item
    /// represents: a module instance, an interface instance, an imported
    /// package or an include header.
    ///
    /// <para>
    /// The name is a stable token, not a VS Code codicon id: the client maps it
    /// onto the plugin's own SVG assets (shipped in the extension's icons/
    /// folder, light + dark variants) so the tree matches the desktop editor's
    /// NavigatePanel. Unknown names fall back to a codicon on the client.
    /// </para>
    /// </summary>
    private static string? ResolveItemIcon(CodeEditor2.Data.Item item)
    {
        if (item is not SystemVerilogCore.Documents.IVerilogHierarchyNode node) return "module";

        switch (node.HierarchyNodeKind)
        {
            case SystemVerilogCore.Documents.VerilogHierarchyNodeKind.ModuleInstance:
                // the instantiated building block decides the icon, so an
                // interface instantiated through the module path still shows
                // the interface icon. Resolving it can throw (the project
                // property is missing while a cross-project instance is still
                // unresolved), and an icon must never fail the tree listing.
                try
                {
                    return node.InstantiatingItem?.GetInstancedBuildingBlock()
                        is SystemVerilogCore.Verilog.BuildingBlocks.Interface
                        ? "interface"
                        : "module";
                }
                catch (Exception)
                {
                    return "module";
                }
            case SystemVerilogCore.Documents.VerilogHierarchyNodeKind.InterfaceInstance:
                return "interface";
            case SystemVerilogCore.Documents.VerilogHierarchyNodeKind.ImportedPackage:
                return "package";
            case SystemVerilogCore.Documents.VerilogHierarchyNodeKind.IncludeHeader:
                return "header";
            default:
                return "module";
        }
    }

    /// <summary>
    /// Badge to composite onto the node's icon, mirroring the editor's
    /// NavigatePanel node badges. Null when the node has nothing to flag.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The editor draws two overlays on top of the file icon (see
    /// <c>VerilogFileNode.GetIcon</c>): an exclamation triangle at the
    /// bottom-left when the parsed document has errors (red) or warnings
    /// (yellow), and a shine at the top-right when the document has unsaved
    /// edits. At most one badge is drawn, in the priority order
    /// error &gt; warning &gt; dirty, exactly like the editor's if/else-if chain.
    /// </para>
    /// <para>
    /// The badge is a name rather than a colour because VS Code's
    /// <c>TreeItem.iconPath</c> can only carry one icon and one theme colour, so
    /// the overlay has to be composited into the SVG asset
    /// (<c>icons/{icon}-{badge}.svg</c>).
    /// </para>
    /// </remarks>
    private static string? ResolveItemBadge(CodeEditor2.Data.Item item)
    {
        if (item is not SystemVerilogCore.Documents.IVerilogSourceFile file) return null;

        try
        {
            SystemVerilogCore.Verilog.ParsedDocument? parsed =
                file.VerilogParsedResult as SystemVerilogCore.Verilog.ParsedDocument;
            if (parsed != null)
            {
                if (parsed.ErrorCount > 0) return "error";
                if (parsed.WarningCount > 0) return "warning";
            }
        }
        catch (Exception)
        {
            // an unresolved instance may not have a parse result yet; the
            // badge is cosmetic, so never fail the listing over it
        }

        // Unsaved edits. InstanceTextFile shares the SOURCE file's CodeDocument,
        // so an edited instance reports the same IsDirty as its source file -
        // exactly what the editor's node icons show. The buffer is read through
        // the editor's text-file contract because "is dirty" is a host concern
        // that the parser contract does not carry.
        try
        {
            if ((item as CodeEditor2.Data.ITextFile)?.CodeDocument?.IsDirty == true) return "dirty";
        }
        catch (Exception)
        {
            // IsDirty touches the document; never let it break the listing
        }

        return null;
    }

    /// <summary>
    /// VS Code theme colour id used to flag a node whose file has errors or
    /// warnings. Kept as a fallback for clients that do not ship the
    /// badge-composited assets; the tree prefers
    /// <see cref="ResolveItemBadge"/>.
    /// </summary>
    private static string? ResolveItemIconColor(CodeEditor2.Data.Item item)
    {
        if (item is not SystemVerilogCore.Documents.IVerilogSourceFile file) return null;
        try
        {
            SystemVerilogCore.Verilog.ParsedDocument? parsed =
                file.VerilogParsedResult as SystemVerilogCore.Verilog.ParsedDocument;
            if (parsed == null) return null;
            if (parsed.ErrorCount > 0) return "errorForeground";
            if (parsed.WarningCount > 0) return "editorWarning.foreground";
        }
        catch (Exception)
        {
            // an unresolved instance may not have a parse result yet; the
            // colour is cosmetic, so never fail the listing over it
        }
        return null;
    }

    /// <summary>
    /// URI of the file the node OPENS when clicked: the item's own file. For a
    /// module / interface instance that is the instantiated module's source
    /// (the editor's NavigatePanel opens the instance's source file too), for
    /// an imported package / include header it is the package / header file.
    ///
    /// <para>
    /// This is deliberately NOT the file the instantiation is written in: that
    /// one is only used to build the expand token (see
    /// <see cref="HierarchyNodeDescriptor.ExpandUri"/>). Opening the parent
    /// file here was the bug where clicking an instance under PartialAssign.sv
    /// opened PartialAssign.sv instead of the instantiated moduleSample.v.
    /// </para>
    /// </summary>
    private string? ResolveItemUri(CodeEditor2.Data.Item item)
    {
        string? relativePath = item.RelativePath;
        string? uri = ProjectOwner?.GetUriForRelativePath(relativePath);
        // Fall back to this file's own URI when the item's file is not loaded
        // (an include that was never opened): better to open something than to
        // leave the click without a target.
        return uri ?? Id;
    }

    /// <summary>
    /// 0-based line of <paramref name="index"/> in <paramref name="doc"/>.
    ///
    /// <para>
    /// <c>CodeDocument.GetLineAt</c> returns AvaloniaEdit's 1-based
    /// <c>LineNumber</c>, while LSP positions are 0-based, so the value is
    /// converted here. Returning the raw 1-based number put every hierarchy
    /// node one line below its declaration.
    /// </para>
    /// </summary>
    /// <summary>
    /// Zero-based line containing <paramref name="index"/>.
    ///
    /// <para>
    /// Resolved through <see cref="SystemVerilogCore.Documents.IVerilogTextDocument"/>
    /// so this does not depend on the editor's concrete CodeDocument. That
    /// contract's <c>GetLineAt</c> is 0-based (the editor's own is 1-based via
    /// AvaloniaEdit's LineNumber), which is why the conversion lives in the
    /// implementation rather than here.
    /// </para>
    /// </summary>
    private static int? GetLineOfIndex(SystemVerilogCore.Documents.IVerilogTextDocument? doc, int index)
    {
        if (doc == null || index < 0 || index > doc.Length) return null;
        return doc.GetLineAt(index);
    }

    private static int? GetCharacterOfIndex(SystemVerilogCore.Documents.IVerilogTextDocument? doc, int index)
    {
        if (doc == null || index < 0 || index > doc.Length) return null;
        int line = doc.GetLineAt(index);
        return index - doc.GetLineStartIndex(line);
    }



    /// <summary>
    /// LSP textDocument/completion support: runs the plugin's
    /// CompletionContext (partial parse driven autocomplete) on the current
    /// parse result at the given index and returns plain label/kind entries.
    /// Returns null when completion is unavailable (no real-parser result).
    /// </summary>
    internal IReadOnlyList<SystemVerilogCore.Completion.CompletionProvider.CompletionEntry>? GetCompletionItems(int index)
    {
        EnsureBuilt();
        if (_parsedDocument == null) return null;
        // The provider takes the contract, so this host can present itself
        // instead of handing over the plugin's file.
        SystemVerilogCore.Documents.IVerilogSourceFile sourceFile =
            (SystemVerilogCore.Documents.IVerilogSourceFile)this;
        return SystemVerilogCore.Completion.CompletionProvider.GetCompletionItems(
            sourceFile, _parsedDocument, index);
    }

    /// <summary>
    /// The plugin-side file for this document (parse result included), built on
    /// demand. Exposed so requests that work on the plugin model directly (the
    /// RTL Hierarchy node menu: simulation setup, node properties) can reach it
    /// without going through the core adapters.
    /// </summary>
    internal pluginVerilog.Data.VerilogFile? GetPluginVerilogFilePublic()
    {
        EnsureBuilt();
        if (_parsedDocument == null) return null;
        return _verilogFile ??= CreateVerilogFile();
    }

    /// <summary>
    /// Runs the editor's NavigatePanel update code on this file so its item tree
    /// (<c>Data.Item.Items</c>) reflects the current parse result.
    ///
    /// <para>
    /// Requests that walk the hierarchy through the plugin data model - the node
    /// menu's simulation setup - read <c>file.Items</c> to find the instantiated
    /// building blocks. That collection is only populated by the editor's
    /// <c>VerilogCommon.Updater</c> (which applies
    /// <see cref="VerilogTreeBuilder"/>'s children to the item tree); without it
    /// the tree is empty and a collection pass silently reports only the top file.
    /// </para>
    /// </summary>
    internal void PrepareItemTree()
    {
        EnsureBuilt();

        // The host's item tree IS the hierarchy (there is no second tree): the
        // editor's Updater applies VerilogTreeBuilder's children to
        // Data.Item.Items, which is what the listing, the click path and the
        // simulation setup all walk. Running it here keeps that one tree
        // populated for a request that did not come through an expand.
        // Nothing to prepare: the host's tree is the UI-free one and the
        // hierarchy is derived from the parse results (see GetHierarchyChildren),
        // so no editor item tree has to be filled first.
    }

    /// <summary>
    /// LSP textDocument/formatting support: the edits that reformat every
    /// module instantiation in the document (the same scope as the editor's
    /// "autoFormat" tool). Empty when there is nothing to format.
    /// </summary>
    internal IReadOnlyList<SystemVerilogCore.Completion.FormattingProvider.TextEditEntry> GetFormattingEdits()
    {
        EnsureBuilt();
        if (_parsedDocument == null) return Array.Empty<SystemVerilogCore.Completion.FormattingProvider.TextEditEntry>();
        return SystemVerilogCore.Completion.FormattingProvider.GetFormattingEdits(_parsedDocument);
    }

    /// <summary>
    /// LSP textDocument/signatureHelp support: the argument hint the editor
    /// would pop up at the given index (the port / parameter label of the
    /// argument being typed), produced by the plugin's partial parse. Returns
    /// null when there is no hint at the caret.
    /// </summary>
    internal IReadOnlyList<SystemVerilogCore.Completion.SignatureHelpProvider.SignatureEntry>? GetSignatures(int index)
    {
        EnsureBuilt();
        if (_parsedDocument == null) return null;
        SystemVerilogCore.Documents.IVerilogSourceFile sourceFile =
            (SystemVerilogCore.Documents.IVerilogSourceFile)this;
        return SystemVerilogCore.Completion.SignatureHelpProvider.GetSignatures(
            sourceFile, _parsedDocument, index);
    }

    /// <summary>
    /// LSP textDocument/foldingRange support: the fold regions the parser
    /// recorded on the document (begin/end, module/endmodule, ...). Returned as
    /// (startLine, endLine) pairs so the LSP layer does not need the editor's
    /// folding types. Empty when the file has not been parsed yet.
    /// </summary>
    internal IReadOnlyList<(int StartLine, int EndLine, string? Name)> GetFoldingRanges()
    {
        EnsureBuilt();
        List<(int, int, string?)> result = new();
        // Through the document contract: the parse result no longer names the
        // editor's document type, and the fold regions are on the contract.
        SystemVerilogCore.Documents.IVerilogTextDocument? doc = _parsedDocument?.VerilogDocument;
        if (doc == null) return result;

        foreach (SystemVerilogCore.Documents.VerilogFoldRegion folding in doc.GetFoldRegions())
        {
            int startLine = doc.GetLineAt(folding.StartIndex);
            // the fold ends on the line of the last character inside the region
            int endIndex = folding.LastIndex;
            if (endIndex < folding.StartIndex) endIndex = folding.StartIndex;
            if (endIndex > doc.Length) endIndex = doc.Length;
            int endLine = doc.GetLineAt(endIndex);
            if (endLine <= startLine) continue;   // single-line region: nothing to fold
            result.Add((startLine, endLine, string.IsNullOrEmpty(folding.Name) ? null : folding.Name));
        }
        return result;
    }

    /// <summary>
    /// rtl/snippet support: the text the editor's snippet would insert at the
    /// given index (module instantiation, alwaysFF, autoFormat, modport, port
    /// inversion, port connection fill). The decision of <b>what</b> to insert
    /// lives in the plugin's UI-free <c>CoreBridge.SnippetAdapter</c>; the host
    /// only applies the returned text.
    ///
    /// <para>
    /// An unknown <paramref name="name"/> is answered with
    /// "unknown snippet: &lt;name&gt;" rather than an error. That message also
    /// appears when the <b>server binary is older than the client</b> (a stale
    /// publish bundled into vscode-extension/server), so the client shows a
    /// "republish the server" hint for it; see
    /// <c>memory/vscode_extension_debugging.md</c>.
    /// </para>
    /// </summary>
    internal SystemVerilogCore.Snippets.SnippetProvider.SnippetResult? GetSnippets(
        int index,
        string name,
        string? argument,
        int selectionStart,
        int selectionEnd)
    {
        EnsureBuilt();
        if (_parsedDocument == null) return null;
        SystemVerilogCore.Documents.IVerilogSourceFile sourceFile =
            (SystemVerilogCore.Documents.IVerilogSourceFile)this;
        return SystemVerilogCore.Snippets.SnippetProvider.GetSnippets(
            sourceFile, _parsedDocument, index, name, argument, selectionStart, selectionEnd);
    }

    /// <summary>
    /// rtl/toolMenu support: the tool menu (the desktop editor's Shift+Space
    /// list) as data, with each row's availability decided by
    /// <c>SystemVerilogCore.Snippets.ToolMenuBuilder</c>. The catalog itself
    /// lives in the same assembly, so the editor and the extension never drift
    /// apart.
    /// </summary>
    internal SystemVerilogCore.Snippets.ToolMenuBuilder.ToolMenuResult? GetToolMenu(
        int index,
        int selectionStart,
        int selectionEnd)
    {
        EnsureBuilt();
        if (_parsedDocument == null) return null;
        SystemVerilogCore.Documents.IVerilogSourceFile sourceFile =
            (SystemVerilogCore.Documents.IVerilogSourceFile)this;
        return SystemVerilogCore.Snippets.ToolMenuBuilder.Build(
            sourceFile, _parsedDocument, index, selectionStart, selectionEnd);
    }

    /// <summary>
    /// rtl/autoConnect support: the auto-connect form for the module
    /// instantiation at <paramref name="index"/> (one row per port with the
    /// signal the editor would connect). The decision of <b>which signal
    /// matches a port</b> lives in the UI-free
    /// <see cref="SystemVerilogCore.AutoConnect.AutoConnectBuilder"/>; the host
    /// only renders the rows.
    /// </summary>
    internal SystemVerilogCore.AutoConnect.AutoConnectModel? GetAutoConnectModel(int index)
    {
        EnsureBuilt();
        if (_parsedDocument == null) return null;
        return SystemVerilogCore.AutoConnect.AutoConnectBuilder.Build(_parsedDocument, index);
    }

    /// <summary>
    /// rtl/autoConnectApply support: rebuilds the instantiation text with the
    /// chosen connections. Returns null when the instantiation cannot be
    /// rebuilt (the caller then reports "nothing to apply").
    /// </summary>
    internal string? ApplyAutoConnect(
        int index,
        IReadOnlyDictionary<string, string?> selections,
        string indent)
    {
        EnsureBuilt();
        if (_parsedDocument == null) return null;
        return SystemVerilogCore.AutoConnect.AutoConnectBuilder.Apply(
            _parsedDocument, index, selections, indent);
    }

    /// <summary>
    /// Runs the real Verilog parser through the UI-free
    /// <c>SystemVerilogCore.Parsing.ParseEngine</c> and materialises
    /// declarations and references as InMemoryElements so definition /
    /// references / outline queries have real data to work with.
    /// </summary>
    private void BuildSymbols(string text)
    {
        // The real parser is async but free of UI dependencies; the query
        // path is synchronous, so block here (no dispatcher => no deadlock).
        SystemVerilogCore.Verilog.ParsedDocument? parsedDoc = ParseSystemVerilog(text).GetAwaiter().GetResult();
        if (parsedDoc == null || parsedDoc.Root == null)
        {
            // fall back to the lightweight parser when the real parser could
            // not run (e.g. file object not usable in this host)
            BuildSymbolsLightweight(text);
            return;
        }
        _parsedDocument = parsedDoc;
        BuildSymbolsFromParsedDocument(parsedDoc, text);
        // collect parse messages (errors / warnings / notices) as LSP
        // diagnostics; PushDiagnostics publishes them to the client
        SetDiagnostics(CollectDiagnostics(parsedDoc));
    }

    /// <summary>
    /// Converts the parser's message list (parse errors, warnings, notices,
    /// hints) into ISystemVerilogDiagnostic entries. The message Index/Length
    /// are document-relative so they map directly to LSP ranges.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The range must be the SAME span the editor marks for the message
    /// (<c>ParsedDocument.AddWarning</c> calls
    /// <c>document.Marks.SetMarkAt(index, length, ...)</c> with exactly these
    /// values). It is not always a single token: a <c>floating input</c>
    /// warning covers the whole empty port connection <c>(  )</c> and a
    /// <c>bit width mismatch</c> covers the whole assignment expression.
    /// </para>
    /// <para>
    /// This used to re-scan the identifier at <c>Message.Index</c> and ignore
    /// <c>Message.Length</c> entirely, because the plugin's
    /// <c>WordReference.Length</c> is the distance to the *next* token. That is
    /// a property of <c>WordReference</c>, not of <c>Message.Length</c>: the
    /// plugin builds the message length from the mark range it wants (measured
    /// over the whole sv_tests corpus: 5075 of 5175 messages are exactly the
    /// token width, and the rest are intentionally wider spans such as
    /// <c>(  )</c> or <c>b || fun(c)</c>). Narrowing to the first token made
    /// VS Code underline only <c>(</c> where the editor marks <c>(  )</c>.
    /// </para>
    /// </remarks>
    private static IEnumerable<ISystemVerilogDiagnostic> CollectDiagnostics(SystemVerilogCore.Verilog.ParsedDocument parsedDoc)
    {
        List<ISystemVerilogDiagnostic> result = new();
        // Through the document contract: the parse result no longer names the
        // editor's document type.
        SystemVerilogCore.Documents.IVerilogTextDocument? doc = parsedDoc.VerilogDocument;
        // Messages are the parser's own type now (they used to be the editor's
        // base-class Message, which forced a downcast here).
        foreach (SystemVerilogCore.Verilog.ParsedDocument.Message message in parsedDoc.Messages)
        {
            SystemVerilogSeverity severity = message.Type switch
            {
                SystemVerilogCore.Verilog.ParsedDocument.Message.MessageType.Error => SystemVerilogSeverity.Error,
                SystemVerilogCore.Verilog.ParsedDocument.Message.MessageType.Warning => SystemVerilogSeverity.Warning,
                SystemVerilogCore.Verilog.ParsedDocument.Message.MessageType.Notice => SystemVerilogSeverity.Information,
                SystemVerilogCore.Verilog.ParsedDocument.Message.MessageType.Hint => SystemVerilogSeverity.Hint,
                _ => SystemVerilogSeverity.Error,
            };
            string code = SystemVerilogCore.Diagnostics.DiagnosticCodeMap.FromMessage(message.Text);
            int start = message.Index;
            if (start < 0) continue; // skip messages without a document position

            int length = GetDiagnosticLength(doc, start, message.Length);
            result.Add(new InMemoryDiagnostic(
                severity,
                code,
                message.Text,
                new SystemVerilogRange(start, length)));
        }
        return result;
    }

    /// <summary>
    /// Length of the diagnostic range: the span the editor marks for the same
    /// message (<c>Message.Length</c>), clamped to the document and to a single
    /// line so an LSP underline never spans lines.
    /// </summary>
    /// <param name="doc">The parsed document (null in a fallback host).</param>
    /// <param name="start">Document offset of the message.</param>
    /// <param name="messageLength">The plugin's mark length.</param>
    /// <remarks>
    /// <c>Message.Length</c> can legitimately be 0 (messages created without a
    /// span, e.g. the "&gt;100 errors" summary at offset 0) and can end on a
    /// line break (the <c>`unconnected_drive</c> argument check reports the
    /// trailing newline). Both cases are repaired here: a zero length becomes
    /// one character, and a span that reaches a line break is cut before it.
    /// </remarks>
    private static int GetDiagnosticLength(
        SystemVerilogCore.Documents.IVerilogTextDocument? doc, int start, int messageLength)
    {
        if (doc == null || start >= doc.Length) return 1;

        int length = messageLength;
        int available = doc.Length - start;
        if (length > available) length = available;
        if (length <= 0) return 1;

        for (int i = 0; i < length; i++)
        {
            char c = doc.GetCharAt(start + i);
            if (c == '\r' || c == '\n')
            {
                // stop before the line break; keep at least one character
                length = i > 0 ? i : 1;
                break;
            }
        }
        return length;
    }

    private sealed class InMemoryDiagnostic : ISystemVerilogDiagnostic
    {
        public InMemoryDiagnostic(SystemVerilogSeverity severity, string code, string message, SystemVerilogRange range)
        {
            Severity = severity;
            Code = code;
            Message = message;
            Range = range;
        }
        public SystemVerilogSeverity Severity { get; }
        public string Code { get; }
        public string Message { get; }
        public SystemVerilogRange Range { get; }
    }

    private SystemVerilogCore.Verilog.ParsedDocument? _parsedDocument;

    /// <summary>
    /// The version of the current buffer: the client's <c>didChange</c> version,
    /// so it tracks the editor's document version (see <see cref="SetText"/>).
    /// Cached parse results compare against it to tell fresh from stale.
    /// </summary>
    internal ulong DocumentVersion => _codeDocument?.Version ?? 0;

    /// <summary>
    /// The real parser's result for this file (null until it has been parsed).
    /// Exposed so the LSP handlers can walk the parse tree (e.g. the
    /// auto-connect form needs the instantiation's source range).
    /// </summary>
    internal SystemVerilogCore.Verilog.ParsedDocument? ParsedDocument
    {
        get
        {
            EnsureBuilt();
            return _parsedDocument;
        }
    }

    /// <summary>
    /// The tree node's parse result: the same object as
    /// <see cref="ParsedDocument"/>, so the item tree and the buffer cannot
    /// disagree about what was parsed.
    ///
    /// <para>
    /// Overriding (rather than letting the base keep a copy) is what lets this
    /// host hold ONE parse result per file: the hierarchy walks the item tree,
    /// the LSP handlers walk <see cref="ParsedDocument"/>, and both see the same
    /// instance.
    /// </para>
    /// </summary>
    public override SystemVerilogCore.Parsing.IParsedDocument? ParsedResult
    {
        get => ParsedDocument;
        set => _parsedDocument = value as SystemVerilogCore.Verilog.ParsedDocument;
    }

    /// <summary>
    /// Drives the plugin ParseEngine on an in-memory VerilogFile.
    /// </summary>
    private System.Threading.Tasks.Task<SystemVerilogCore.Verilog.ParsedDocument?> ParseSystemVerilog(string text)
    {
        // create / reuse a plugin-side VerilogFile for this in-memory file
        pluginVerilog.Data.VerilogFile verilogFile = _verilogFile ??= CreateVerilogFile();

        // Parse through the UI-free engine, handing it THIS host's document.
        //
        // The file argument must stay the plugin file, and the reason is now
        // exactly ONE thing: `ModuleInstantiation.ParseAsync` calls
        // `CreateInstanceItem` (the parser's hook that asks the host for an
        // instance item) and the editor's implementation wraps the declaring
        // file in a `TextFile`. Registering this host object makes that wrap
        // impossible, so the instance item is never created: the include inside
        // a module body stops resolving, the simulation setup misses the
        // instantiated module, and the parameter override is not applied during
        // the parent's re-parse (6 tests).
        //
        // Everything ELSE is contract-based already (name-space registration,
        // the parse-result / instance caches, the parameter-overridden lookup,
        // the instance tree for listing AND click, and the simulation setup's
        // instance items). Removing this last argument needs
        // `CreateInstanceItem` to stop producing editor items - see
        // memory/state.md, Stage H (21).
        return SystemVerilogCore.Parsing.ParseEngine.ParseSystemVerilogAsync(
            text, verilogFile, null,
            _codeDocument as SystemVerilogCore.Documents.IVerilogTextDocument);
    }

    /// <summary>
    /// The instance this document was last opened AS (clicked in the RTL
    /// Hierarchy), so edits keep parsing it with the same parameter overrides.
    /// Null for a plain file that was never opened as an instance.
    /// </summary>
    internal InstanceSelection? SelectedInstance { get; private set; }

    /// <summary>
    /// An instance a document is displayed as: the file the instantiation is
    /// written in, the instantiated building-block name and the parameter
    /// overrides written there.
    /// </summary>
    internal sealed class InstanceSelection
    {
        public string? ParentUri { get; set; }
        public required string ModuleName { get; set; }
        public required Dictionary<string, SystemVerilogCore.Verilog.Expressions.Expression> ParameterOverrides { get; set; }
    }

    /// <summary>
    /// Re-parses the current text AS the instance that was last selected, so an
    /// edit does not silently drop the parameter overrides: the editor keeps
    /// editing the INSTANCE, not the file, so its parse result must stay the
    /// parameter-overridden one for every subsequent edit.
    /// </summary>
    /// <returns>
    /// True when the document was re-parsed as an instance; false when there is
    /// no instance selection (the caller then does a plain file parse).
    /// </returns>
    internal bool RebuildAsSelectedInstance()
    {
        InstanceSelection? selection = SelectedInstance;
        if (selection == null) return false;
        return ParseAndApplyInstance(selection.ParentUri, selection.ModuleName, selection.ParameterOverrides);
    }

    /// <summary>
    /// Re-parses this file AS the instance addressed by
    /// <paramref name="instancePath"/> (a chain of child names from the file
    /// root), so the parameter overrides written at the instantiation are
    /// applied to the parse result.
    ///
    /// <para>
    /// The editor opens the INSTANCE, not the file: selecting a module instance
    /// calls <c>SetTextFileAsync(instance)</c>, and the instance's parser is
    /// created with the instantiation's parameter overrides
    /// (<c>VerilogModuleInstance.CreateDocumentParser</c>). A plain file parse
    /// uses the declared defaults, so a module instantiated with
    /// <c>#(.P_WIDTH(5))</c> would still be shown with <c>P_WIDTH = 8</c> and
    /// every width derived from it would be wrong. This method reproduces the
    /// editor's behaviour for the LSP host.
    /// </para>
    ///
    /// <para>
    /// The chain is resolved first (it may address a nested instance), then the
    /// parse itself is delegated to <see cref="ParseAndApplyInstance"/>, which is
    /// shared with the re-parse-after-edit path.
    /// </para>
    ///
    /// <para>
    /// Returns false when the path does not resolve to an instance (a plain
    /// file, a stale token, or an instance whose source could not be resolved);
    /// the caller then keeps the plain file parse.
    /// </para>
    /// </summary>
    internal bool RebuildAsInstance(string? parentUri, IReadOnlyList<string> instancePath)
    {
        if (instancePath.Count == 0) return false;
        if (_manualSymbols) return false;

        // The path is a chain that starts at the file the expansion request was
        // made on (the node chain's ROOT, sent as parentUri), not at this file
        // and not at the immediate parent. GetHierarchyChildren walks from the
        // expanded file and accumulates names from its root, so a depth-2 node
        // carries its ancestors ("aaabb", "SS"): resolving that chain in the
        // immediate parent (mod2.v, which does not declare "aaabb") fails and
        // the click silently degraded to a plain file parse - the parameter
        // overrides were then ignored, which is the reported symptom.
        InMemoryFile? baseFile = GetFileForUri(parentUri);
        if (baseFile == null) return false;

        // Walk the same tree the listing shows. This used to go through the
        // editor's Updater so each level's Items collection was populated; the
        // builder produces the identical children (it IS the rule the Updater
        // applies), and using it here means the click path no longer needs the
        // editor item tree at all.
        IVerilogTreeNode current = baseFile.CreateTreeNode();
        foreach (string segment in instancePath)
        {
            IVerilogTreeNode? next = null;
            foreach (IVerilogTreeNode candidate in GetTreeNodeChildren(current))
            {
                if (string.Equals(candidate.Name, segment, StringComparison.Ordinal))
                {
                    next = candidate;
                    break;
                }
            }
            if (next == null) return false;
            current = next;
        }

        // The target must be an instance (module / interface): only those carry
        // parameter overrides and a target building-block name.
        if (current is SystemVerilogCore.Data.VerilogInstanceItem { InstantiatingItem: { } instantiating }
            && current.Kind is SystemVerilogCore.Tree.VerilogTreeNodeKind.ModuleInstance
                or SystemVerilogCore.Tree.VerilogTreeNodeKind.InterfaceInstance)
        {
            return ParseAndApplyInstance(
                parentUri, instantiating.SourceName, instantiating.ParameterOverrides);
        }
        return false;
    }

    /// <summary>
    /// The in-memory file a document URI addresses, or null.
    /// </summary>
    private InMemoryFile? GetFileForUri(string? uri)
    {
        if (string.IsNullOrEmpty(uri)) return null;
        return ProjectOwner?.FindFile(uri) as InMemoryFile;
    }

    /// <summary>
    /// Parses this document with the given instance's parameter overrides and
    /// replaces the current parse result. Shared by the click path
    /// (<see cref="RebuildAsInstance"/>) and the re-parse-after-edit path
    /// (<see cref="RebuildAsSelectedInstance"/>).
    /// </summary>
    private bool ParseAndApplyInstance(
        string? parentUri,
        string moduleName,
        Dictionary<string, SystemVerilogCore.Verilog.Expressions.Expression> overrides)
    {
        if (_manualSymbols) return false;
        if (string.IsNullOrEmpty(moduleName)) return false;

        // The tree is walked on the BASE file (by the caller when the chain is
        // resolved), while the document that gets parsed is THIS file (the
        // instantiated module's source).
        pluginVerilog.Data.VerilogFile? basePluginFile = GetPluginFileForUri(parentUri);
        pluginVerilog.Data.VerilogFile? pluginFile = GetPluginVerilogFile() ?? basePluginFile;
        if (pluginFile == null || basePluginFile == null) return false;

        SystemVerilogCore.Verilog.ParsedDocument? parsed;
        try
        {
            // The document being parsed is THIS file, not the base (parent) file
            // the instance path was resolved in: passing the base file made the
            // parser build the ParsedDocument (and its CodeDocument) on the
            // WRONG file (its TextFile / SystemVerilog flag / colour table), so
            // only part of the opened text ended up coloured - the syntax
            // highlighting collapsed after the instance was clicked.
            // Same engine as ParseSystemVerilog: the UI-free one, so this host
            // no longer needs the plugin assembly to parse.
            //
            // THIS host's buffer is handed over for the same reason: the buffer
            // reports the file, and a parse drops every message whose buffer
            // belongs to no file. Without it the instance parse produced no
            // diagnostics at all (the "override <value>" hint included).
            // Same reason as ParseSystemVerilog: the instance node the click path
            // walks is an editor item built from the plugin file, so the parse has
            // to register that file (see the note there).
            parsed = SystemVerilogCore.Parsing.ParseEngine.ParseInstanceAsync(
                CodeDocumentText, pluginFile, moduleName, overrides, null,
                _codeDocument as SystemVerilogCore.Documents.IVerilogTextDocument)
                .GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"rtl/reparse: instance parse failed for {moduleName}: {ex.Message}");
            return false;
        }
        if (parsed?.Root == null) return false;

        // Remember WHICH instance this document is now showing, so later edits
        // keep parsing it as that instance.
        //
        // The overrides are kept as the parsed Expression objects themselves:
        // they belong to the PARENT file's parse (which the user is not
        // editing), so they stay valid, and reusing the identical expressions
        // keeps ParsedDocument.KeyGenerator stable - that is what makes the
        // re-parse after an edit produce the parameter-overridden result again
        // instead of falling back to the declared defaults.
        SelectedInstance = new InstanceSelection
        {
            ParentUri = parentUri,
            ModuleName = moduleName,
            ParameterOverrides = overrides,
        };

        lock (_buildLock)
        {
            _allElements.Clear();
            _byName.Clear();
            _buildingBlocks.Clear();
            _members.Clear();
            lock (_diagnosticsLock) { _diagnostics.Clear(); }
            _parsedDocument = parsed;
            _document = null;
            _built = true;
            _cachedTokens = null;
        }
        BuildSymbolsFromParsedDocument(parsed, CodeDocumentText);
        SetDiagnostics(CollectDiagnostics(parsed));

        // The instance's own result is not the only entry that must exist: the
        // EDITOR reads the opened document through
        //   InstanceTextFile.ParsedDocument
        //     -> source.GetInstancedParsedDocument(KeyGenerator(source, name, overrides))
        // (see Data/InstanceTextFile.cs and Data/VerilogModuleInstance.cs).
        // Parsing just THIS instance registers THIS instance's key only, so an
        // instance node clicked under another parent (e.g. moduleSample's
        // parameter-overridden instance under mod2.v, or the file's own base
        // entry) still resolved to nothing and the editor showed the plain,
        // un-overridden declaration. Make sure every instance reachable from
        // this file's item tree has a registered parse result, building it with
        // the instance's own parameter overrides.
        //
        // The tree to walk is the BASE file's (the parent the path was resolved
        // in): nested instances live under it, not under the instantiated
        // module's own file.
        EnsureInstanceTreeParsed(basePluginFile);

        return true;
    }

    /// <summary>
    /// Parses (with its parameter overrides) every instance under
    /// <paramref name="root"/> that has no registered parse result yet, so
    /// <c>InstanceTextFile.ParsedDocument</c> resolves for all of them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An instance's parse result is stored on the source file, keyed by
    /// <c>ParsedDocument.KeyGenerator(source, instanceName, parameterOverrides)</c>.
    /// The editor fills those entries through
    /// <c>VerilogFile.AcceptParsedDocumentAsync</c>. A UI-less host only walks
    /// the tree for the hierarchy view, so the entries stayed empty: clicking a
    /// node then opened the source with its DECLARED parameters instead of the
    /// overrides written at the instantiation.
    /// </para>
    /// <para>
    /// Uses <see cref="EnsureInstanceParsed"/> (the editor's lazy per-instance
    /// parse) and recurses into the children it just materialised, so nested
    /// instances are covered too. Depth is bounded to keep a pathological
    /// (recursive) instance chain from running away.
    /// </para>
    /// </remarks>
    private void EnsureInstanceTreeParsed(CodeEditor2.Data.Item root, int depth = 0)
    {
        if (depth > 32) return;

        foreach (CodeEditor2.Data.Item child in root.Items.GetSnapShot())
        {
            if (child is not SystemVerilogCore.Documents.IVerilogSourceFile verilogChild) continue;

            EnsureInstanceParsed(verilogChild);
            EnsureInstanceTreeParsed(child, depth + 1);
        }
    }

    private pluginVerilog.Data.VerilogFile? _verilogFile;

    /// <summary>
    /// The plugin-side file this host parses instances with (the same object
    /// <see cref="GetPluginVerilogFile"/> returns, created on demand when the file
    /// was not registered in the item tree).
    /// </summary>
    internal pluginVerilog.Data.VerilogFile GetPluginVerilogFileForParse()
    {
        return _verilogFile ??= CreateVerilogFile();
    }

    private pluginVerilog.Data.VerilogFile CreateVerilogFile()
    {
        // Share the single plugin-side Project owned by the InMemoryProject.
        // A per-file Project would give every file its own ProjectProperty and
        // therefore its own DefinitionNameSpace / PackageNameSpace /
        // UnitNameSpace, so modules declared in other files of the same
        // workspace would never resolve ("unfound module").
        CodeEditor2.Data.Project project = ProjectOwner?.PluginProject
            ?? throw new InvalidOperationException(
                "InMemoryFile must be created through InMemoryProject.AddOrUpdateFile");

        // Prefer the plugin item registered in the shared item tree: the
        // editor's NavigatePanel update code (VerilogCommon.Updater) reads the
        // parse result from *that* item's ParsedDocument, so parsing a
        // throw-away VerilogFile would leave the tree empty. Reusing the
        // registered item keeps the parse result and the hierarchy in sync.
        if (GetPluginVerilogFile() is pluginVerilog.Data.VerilogFile registered)
        {
            return registered;
        }

        // RelativePath must be the workspace-relative path, not the document
        // URI: WordScanner.parseInclude derives the include target's
        // same-folder path from the including file's RelativePath and compares
        // it against the plugin item tree's RelativePath values. With a URI
        // ("file:///d%3A/...") the same-folder lookup never matched and only
        // the project-wide name fallback could resolve an include (which picks
        // the wrong file when two folders hold the same header name).
        string relativePath = ProjectOwner?.GetProjectRelativePath(AbsolutePath) ?? Id;

        pluginVerilog.Data.VerilogFile file = new pluginVerilog.Data.VerilogFile()
        {
            Name = System.IO.Path.GetFileName(relativePath),
            Project = project,
            RelativePath = relativePath,
        };
        file.SystemVerilog = IsSystemVerilog;
        return file;
    }

    /// <summary>
    /// Builds symbols from the real parser's ParsedDocument: building blocks
    /// (module/interface/...) become InMemoryBlocks, data objects / functions
    /// / tasks become declaration elements, WordReferences become references.
    /// </summary>
    private void BuildSymbolsFromParsedDocument(SystemVerilogCore.Verilog.ParsedDocument parsedDoc, string text)
    {
        var blockByBuildingBlock = new Dictionary<SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock, InMemoryBlock>();

        void AppendBuildingBlocks(SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock bb, InMemoryBlock? parent)
        {
            if (bb == null || string.IsNullOrEmpty(bb.Name)) return;

            SystemVerilogBuildingBlockKind kind = MapBuildingBlockKind(bb);
            var block = new InMemoryBlock(bb.Name, kind, this);
            blockByBuildingBlock[bb] = block;

            if (parent != null) parent.AddNestedBlock(block);
            else _buildingBlocks[block.Name] = block;

            // declaration element for the block itself
            int nameStart = FindNameStart(text, bb.Name);
            if (nameStart >= 0)
            {
                var declElement = new InMemoryElement(bb.Name, MapNamedElementType(bb),
                    new SystemVerilogRange(nameStart, bb.Name.Length), this, parent)
                {
                    Detail = BuildElementDetail(bb),
                    Source = bb,
                };
                block.SelfElement = declElement;
                RegisterElement(declElement);
            }

            // members declared inside the block
            foreach (SystemVerilogCore.Verilog.INamedElement element in bb.NamedElements)
            {
                if (element == null || string.IsNullOrEmpty(element.Name)) continue;

                // nested building blocks are appended recursively (below)
                if (element is SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock nested)
                {
                    AppendBuildingBlocks(nested, block);
                    continue;
                }

                int start = FindNameStart(text, element.Name);
                if (start < 0) continue;
                var memberElement = new InMemoryElement(element.Name, MapNamedElementType(element),
                    new SystemVerilogRange(start, element.Name.Length), this, block)
                {
                    Detail = BuildElementDetail(element),
                    Source = element,
                };
                RegisterElement(memberElement);
                block.AddMember(memberElement);
            }
        }

        if (parsedDoc.Root is SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock rootBlock)
        {
            // root is a synthetic block; append it without registering itself
            foreach (SystemVerilogCore.Verilog.INamedElement element in rootBlock.NamedElements)
            {
                if (element is SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock nested)
                {
                    AppendBuildingBlocks(nested, null);
                }
            }
        }

        // collect references (use / assign sites) reported by the real parser
        AppendReferences(parsedDoc.Root, new HashSet<SystemVerilogCore.Verilog.DataObjects.DataObject>());
    }

    /// <summary>
    /// Builds the hover detail lines for a parser element: its data type, bit
    /// width, port direction / port list, function / task signature, ...
    ///
    /// <para>
    /// The editor's mouse-over hint shows this (it renders the element's
    /// <c>AppendLabel</c>); the language server has to state it as text. Only
    /// information the parser actually has is reported - anything that cannot
    /// be resolved is skipped rather than guessed.
    /// </para>
    /// </summary>
    private static string? BuildElementDetail(SystemVerilogCore.Verilog.INamedElement element)
    {
        try
        {
            List<string> lines = new();

            if (element is SystemVerilogCore.Verilog.DataObjects.Port port)
            {
                string direction = port.Direction switch
                {
                    SystemVerilogCore.Verilog.DataObjects.Port.DirectionEnum.Input => "input",
                    SystemVerilogCore.Verilog.DataObjects.Port.DirectionEnum.Output => "output",
                    SystemVerilogCore.Verilog.DataObjects.Port.DirectionEnum.Inout => "inout",
                    SystemVerilogCore.Verilog.DataObjects.Port.DirectionEnum.Ref => "ref",
                    _ => "",
                };
                if (direction.Length > 0) lines.Add("direction: " + direction);
            }

            if (element is SystemVerilogCore.Verilog.DataObjects.DataObject dataObject)
            {
                string? typeName = DescribeDataType(dataObject.DataType);
                if (typeName != null) lines.Add("type: " + typeName);

                int? bitWidth = dataObject.BitWidth;
                if (bitWidth != null) lines.Add("bit width: " + bitWidth.Value);
            }

            if (element is SystemVerilogCore.Verilog.Function function)
            {
                List<string> ports = new();
                foreach (SystemVerilogCore.Verilog.DataObjects.Port p in function.PortsList)
                {
                    ports.Add(DescribePort(p));
                }
                if (ports.Count > 0) lines.Add("arguments: " + string.Join(", ", ports));
            }

            if (element is SystemVerilogCore.Verilog.Task_ task)
            {
                List<string> ports = new();
                foreach (SystemVerilogCore.Verilog.DataObjects.Port p in task.PortsList)
                {
                    ports.Add(DescribePort(p));
                }
                if (ports.Count > 0) lines.Add("arguments: " + string.Join(", ", ports));
            }

            if (element is SystemVerilogCore.Verilog.IPortNameSpace portNameSpace
                && portNameSpace.PortsList.Count > 0)
            {
                List<string> ports = new();
                foreach (SystemVerilogCore.Verilog.DataObjects.Port p in portNameSpace.PortsList)
                {
                    ports.Add(DescribePort(p));
                }
                lines.Add("ports: " + string.Join(", ", ports));
            }

            if (element is SystemVerilogCore.Verilog.DataObjects.Constants.Constants constants
                && constants.Expression != null)
            {
                string? value = constants.Expression.CreateString();
                if (!string.IsNullOrEmpty(value)) lines.Add("value: " + value);
            }

            if (lines.Count == 0) return null;
            return string.Join("\n", lines);
        }
        catch
        {
            // Hover must never fail the request: an unresolved cross-project
            // element can throw while describing itself.
            return null;
        }
    }

    private static string DescribePort(SystemVerilogCore.Verilog.DataObjects.Port port)
    {
        string direction = port.Direction switch
        {
            SystemVerilogCore.Verilog.DataObjects.Port.DirectionEnum.Input => "input ",
            SystemVerilogCore.Verilog.DataObjects.Port.DirectionEnum.Output => "output ",
            SystemVerilogCore.Verilog.DataObjects.Port.DirectionEnum.Inout => "inout ",
            SystemVerilogCore.Verilog.DataObjects.Port.DirectionEnum.Ref => "ref ",
            _ => "",
        };
        string? type = DescribeDataType(port.DataObject?.DataType);
        return direction + (type == null ? "" : type + " ") + port.Name;
    }

    private static string? DescribeDataType(
        SystemVerilogCore.Verilog.DataObjects.DataTypes.IDataType? dataType)
    {
        if (dataType == null) return null;
        try
        {
            string? text = dataType.CreateString();
            if (!string.IsNullOrEmpty(text)) return text;
        }
        catch
        {
            // fall through to the enum name
        }
        return dataType.Type.ToString();
    }

    /// <summary>
    /// Walks the parsed building-block tree and registers every reference
    /// site reported by the real parser (DataObject.DefinedReference /
    /// UsedReferences / AssignedReferences) as InMemoryElements, so the LSP
    /// references / definition queries work on real parser data.
    /// </summary>
    private void AppendReferences(SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock? block, HashSet<SystemVerilogCore.Verilog.DataObjects.DataObject> visited)
    {
        if (block == null) return;
        foreach (SystemVerilogCore.Verilog.INamedElement element in block.NamedElements)
        {
            if (element is SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock nested)
            {
                AppendReferences(nested, visited);
                continue;
            }
            if (element is SystemVerilogCore.Verilog.DataObjects.DataObject dataObject)
            {
                AppendReferences(dataObject, visited);
            }
        }
    }

    private void AppendReferences(SystemVerilogCore.Verilog.DataObjects.DataObject dataObject, HashSet<SystemVerilogCore.Verilog.DataObjects.DataObject> visited)
    {
        if (dataObject == null || !visited.Add(dataObject)) return;

        // declaration site
        if (dataObject.DefinedReference is { } definedRef && definedRef.Length > 0)
        {
            RegisterReference(dataObject.Name, definedRef.Index, definedRef.Length, isDeclaration: true);
        }

        // use sites
        AppendReferenceList(dataObject.Name, dataObject.UsedReferences);
        AppendReferenceList(dataObject.Name, dataObject.AssignedReferences);

        // members of struct / class objects carry their own references
        if (dataObject.NamedElements != null)
        {
            foreach (SystemVerilogCore.Verilog.INamedElement member in dataObject.NamedElements)
            {
                if (member is SystemVerilogCore.Verilog.DataObjects.DataObject memberDataObject)
                {
                    AppendReferences(memberDataObject, visited);
                }
            }
        }
    }

    private void AppendReferenceList(string name, List<SystemVerilogCore.Verilog.WordReference>? references)
    {
        if (references == null) return;
        foreach (SystemVerilogCore.Verilog.WordReference reference in references)
        {
            if (reference == null || reference.Length <= 0) continue;
            RegisterReference(name, reference.Index, reference.Length, isDeclaration: false);
        }
    }

    private void RegisterReference(string name, int index, int length, bool isDeclaration)
    {
        // The plugin's WordReference.Length is the distance to the *next* token
        // (an editor mark convention that also covers the whitespace and
        // comments in between), not the token width. Using it directly made
        // every LSP range (documentHighlight / references / rename) span from
        // the identifier to the following token, so clicking a symbol
        // highlighted far more than the word. Re-derive the width with the
        // plugin's own tokenizer, which is what the editor's
        // CodeDocument.GetWord returns for the same position.
        int tokenLength = GetTokenLength(index, length);
        var element = new InMemoryElement(name, SystemVerilogNamedElementKind.Unknown,
            new SystemVerilogRange(index, tokenLength), this, null, isReference: !isDeclaration);
        _allElements.Add(element);
        if (!_byName.TryGetValue(name, out var list))
        {
            list = new List<InMemoryElement>();
            _byName[name] = list;
        }
        list.Add(element);
    }

    /// <summary>
    /// Length of the token that starts at <paramref name="index"/>, using the
    /// plugin's own tokenizer so the range matches what the editor's
    /// <c>CodeDocument.GetWord</c> returns for the same position (identifiers,
    /// sized literals like <c>1'b0</c>, multi-character operators, ...).
    /// <paramref name="fallbackLength"/> is only used when the tokenizer cannot
    /// run (no parse result yet).
    /// </summary>
    private int GetTokenLength(int index, int fallbackLength)
    {
        // See the note in GetFoldingRanges: the parse result exposes only the
        // UI-free document contract, and the tokenizer is a static helper on the
        // editor's document type.
        CodeEditor2.CodeEditor.CodeDocument? doc =
            _parsedDocument?.VerilogDocument as CodeEditor2.CodeEditor.CodeDocument;
        if (doc != null && index >= 0 && index < doc.Length)
        {
            int tokenIndex = index;
            string sectionName = "";
            SystemVerilogCore.Verilog.WordPointer.FetchNext(
                doc, ref tokenIndex, out int length, out _, out _, ref sectionName);
            // FetchNext skips leading blanks; the caller always passes a token
            // start, so tokenIndex stays put and length is the token width.
            if (length > 0 && tokenIndex == index) return length;
        }
        return fallbackLength > 0 ? fallbackLength : 1;
    }

    private void RegisterElement(InMemoryElement element)
    {
        _allElements.Add(element);
        if (!_byName.TryGetValue(element.Name, out var list))
        {
            list = new List<InMemoryElement>();
            _byName[element.Name] = list;
        }
        list.Add(element);
    }

    private static SystemVerilogNamedElementKind MapBuildingBlockKindToNamed(SystemVerilogBuildingBlockKind kind) => kind switch
    {
        SystemVerilogBuildingBlockKind.Module => SystemVerilogNamedElementKind.Module,
        SystemVerilogBuildingBlockKind.Interface => SystemVerilogNamedElementKind.Interface,
        SystemVerilogBuildingBlockKind.Package => SystemVerilogNamedElementKind.Package,
        SystemVerilogBuildingBlockKind.Program => SystemVerilogNamedElementKind.Program,
        SystemVerilogBuildingBlockKind.Checker => SystemVerilogNamedElementKind.Checker,
        SystemVerilogBuildingBlockKind.Primitive => SystemVerilogNamedElementKind.Primitive,
        SystemVerilogBuildingBlockKind.Class => SystemVerilogNamedElementKind.Class,
        _ => SystemVerilogNamedElementKind.Unknown,
    };

    private static SystemVerilogNamedElementKind MapNamedElementType(SystemVerilogCore.Verilog.INamedElement element)
    {
        if (element is SystemVerilogCore.Verilog.DataObjects.Nets.Net) return SystemVerilogNamedElementKind.Net;
        if (element is SystemVerilogCore.Verilog.DataObjects.Port) return SystemVerilogNamedElementKind.Port;
        if (element is SystemVerilogCore.Verilog.DataObjects.Constants.Parameter) return SystemVerilogNamedElementKind.Parameter;
        if (element is SystemVerilogCore.Verilog.DataObjects.Constants.Localparam) return SystemVerilogNamedElementKind.LocalParameter;
        if (element is SystemVerilogCore.Verilog.DataObjects.Typedef) return SystemVerilogNamedElementKind.Typedef;
        if (element is SystemVerilogCore.Verilog.Function) return SystemVerilogNamedElementKind.Function;
        if (element is SystemVerilogCore.Verilog.Task_) return SystemVerilogNamedElementKind.Task;
        if (element is SystemVerilogCore.Verilog.BuildingBlocks.Module) return SystemVerilogNamedElementKind.Module;
        if (element is SystemVerilogCore.Verilog.BuildingBlocks.Interface) return SystemVerilogNamedElementKind.Interface;
        if (element is SystemVerilogCore.Verilog.BuildingBlocks.Package) return SystemVerilogNamedElementKind.Package;
        if (element is SystemVerilogCore.Verilog.BuildingBlocks.Class) return SystemVerilogNamedElementKind.Class;
        return SystemVerilogNamedElementKind.Variable;
    }

    private static SystemVerilogBuildingBlockKind MapBuildingBlockKind(SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock bb) => bb switch
    {
        SystemVerilogCore.Verilog.BuildingBlocks.Module => SystemVerilogBuildingBlockKind.Module,
        SystemVerilogCore.Verilog.BuildingBlocks.Interface => SystemVerilogBuildingBlockKind.Interface,
        SystemVerilogCore.Verilog.BuildingBlocks.Package => SystemVerilogBuildingBlockKind.Package,
        SystemVerilogCore.Verilog.BuildingBlocks.Program => SystemVerilogBuildingBlockKind.Program,
        SystemVerilogCore.Verilog.BuildingBlocks.Checker => SystemVerilogBuildingBlockKind.Checker,
        SystemVerilogCore.Verilog.BuildingBlocks.Primitive => SystemVerilogBuildingBlockKind.Primitive,
        SystemVerilogCore.Verilog.BuildingBlocks.Class => SystemVerilogBuildingBlockKind.Class,
        _ => SystemVerilogBuildingBlockKind.Unknown,
    };

    /// <summary>
    /// Finds the start index of the given identifier in the text (first
    /// whole-word occurrence after line starts). Good enough for range
    /// anchoring; the real parser does not expose declaration offsets here.
    /// </summary>
    private static int FindNameStart(string text, string name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        int searchFrom = 0;
        while (searchFrom <= text.Length - name.Length)
        {
            int idx = text.IndexOf(name, searchFrom, StringComparison.Ordinal);
            if (idx < 0) return -1;
            bool wordStart = idx == 0 || !(char.IsLetterOrDigit(text[idx - 1]) || text[idx - 1] == '_' || text[idx - 1] == '$');
            int end = idx + name.Length;
            bool wordEnd = end >= text.Length || !(char.IsLetterOrDigit(text[end]) || text[end] == '_' || text[end] == '$');
            if (wordStart && wordEnd) return idx;
            searchFrom = idx + 1;
        }
        return -1;
    }

    /// <summary>
    /// Original lightweight-parser based symbol build; kept as fallback.
    /// </summary>
    private void BuildSymbolsLightweight(string text)
    {
        ParseResult parsed = LightweightParser.Parse(text);

        // Create an InMemoryBlock per scope, keyed by the Scope instance.
        var blockByScope = new Dictionary<Scope, InMemoryBlock>();
        foreach (Scope scope in parsed.Scopes)
        {
            var block = new InMemoryBlock(scope.Name, KindToBuildingBlockKind(scope.Kind), this);
            blockByScope[scope] = block;
        }

        foreach (SymbolInfo sym in parsed.Symbols)
        {
            InMemoryBlock? owner = (sym.Owner != null && blockByScope.TryGetValue(sym.Owner, out var b))
                ? b : null;
            // SymbolInfo.End is an exclusive end index; SystemVerilogRange
            // takes a length.
            var element = new InMemoryElement(sym.Name, KindToNamedElementKind(sym.Kind),
                new SystemVerilogRange(sym.Start, sym.End - sym.Start), this, owner);
            _allElements.Add(element);
            if (!_byName.TryGetValue(sym.Name, out var list))
            {
                list = new List<InMemoryElement>();
                _byName[sym.Name] = list;
            }
            list.Add(element);

            if (owner != null)
            {
                owner.AddMember(element);
            }
            else
            {
                _members.Add(element);
            }
        }

        // Register blocks: top-level ones in the file table, nested ones on
        // their owner block.
        foreach (var pair in blockByScope)
        {
            Scope s = pair.Key;
            InMemoryBlock b = pair.Value;
            // attach the declaration element (same name, same range) to the block
            foreach (InMemoryElement e in _allElements)
            {
                if (e.Name == s.Name && e.DefinitionRange is { } r &&
                    r.StartIndex == s.NameStart)
                {
                    b.SelfElement = e;
                    break;
                }
            }
            if (s.Owner != null && blockByScope.TryGetValue(s.Owner, out var parent))
            {
                parent.AddNestedBlock(b);
            }
            else
            {
                _buildingBlocks[b.Name] = b;
            }
        }

        foreach (ReferenceInfo rf in parsed.References)
        {
            // ReferenceInfo.End is an exclusive end index; SystemVerilogRange
            // takes a length.
            var element = new InMemoryElement(rf.Name, SystemVerilogNamedElementKind.Unknown,
                new SystemVerilogRange(rf.Start, rf.End - rf.Start), this, null, isReference: true);
            _allElements.Add(element);
            if (!_byName.TryGetValue(rf.Name, out var list))
            {
                list = new List<InMemoryElement>();
                _byName[rf.Name] = list;
            }
            list.Add(element);
        }
    }

    private static SystemVerilogNamedElementKind KindToNamedElementKind(SystemVerilogNamedElementKindLocal kind) => kind switch
    {
        SystemVerilogNamedElementKindLocal.Module => SystemVerilogNamedElementKind.Module,
        SystemVerilogNamedElementKindLocal.Interface => SystemVerilogNamedElementKind.Interface,
        SystemVerilogNamedElementKindLocal.Package => SystemVerilogNamedElementKind.Package,
        SystemVerilogNamedElementKindLocal.Program => SystemVerilogNamedElementKind.Program,
        SystemVerilogNamedElementKindLocal.Checker => SystemVerilogNamedElementKind.Checker,
        SystemVerilogNamedElementKindLocal.Primitive => SystemVerilogNamedElementKind.Primitive,
        SystemVerilogNamedElementKindLocal.Class => SystemVerilogNamedElementKind.Class,
        SystemVerilogNamedElementKindLocal.Function => SystemVerilogNamedElementKind.Function,
        SystemVerilogNamedElementKindLocal.Task => SystemVerilogNamedElementKind.Task,
        SystemVerilogNamedElementKindLocal.Parameter => SystemVerilogNamedElementKind.Parameter,
        SystemVerilogNamedElementKindLocal.LocalParameter => SystemVerilogNamedElementKind.LocalParameter,
        SystemVerilogNamedElementKindLocal.Port => SystemVerilogNamedElementKind.Port,
        SystemVerilogNamedElementKindLocal.Net => SystemVerilogNamedElementKind.Net,
        SystemVerilogNamedElementKindLocal.Typedef => SystemVerilogNamedElementKind.Typedef,
        _ => SystemVerilogNamedElementKind.Variable,
    };

    private static SystemVerilogBuildingBlockKind KindToBuildingBlockKind(ScopeKind kind) => kind switch
    {
        ScopeKind.Module => SystemVerilogBuildingBlockKind.Module,
        ScopeKind.Interface => SystemVerilogBuildingBlockKind.Interface,
        ScopeKind.Package => SystemVerilogBuildingBlockKind.Package,
        ScopeKind.Program => SystemVerilogBuildingBlockKind.Program,
        ScopeKind.Checker => SystemVerilogBuildingBlockKind.Checker,
        ScopeKind.Primitive => SystemVerilogBuildingBlockKind.Primitive,
        ScopeKind.Class => SystemVerilogBuildingBlockKind.Class,
        _ => SystemVerilogBuildingBlockKind.Unknown,
    };

    public string Id { get; }
    public string? AbsolutePath { get; }
    public bool IsSystemVerilog { get; }
    private ISystemVerilogCodeDocument _codeDocument;
    public ISystemVerilogCodeDocument CodeDocument => _codeDocument;

    /// <summary>Project this file belongs to (set by the project on add).</summary>
    internal InMemoryProject? ProjectOwner;

    public IReadOnlyList<ISystemVerilogBuildingBlock> TopLevelBlocks =>
        new List<ISystemVerilogBuildingBlock>(_buildingBlocks.Values);

    public void AddSymbol(ISystemVerilogNamedElement symbol)
    {
        _manualSymbols = true;
        _manualList.Add(symbol);
        if (symbol is InMemoryElement e)
        {
            _allElements.Add(e);
            if (!_byName.TryGetValue(e.Name, out var list))
            {
                list = new List<InMemoryElement>();
                _byName[e.Name] = list;
            }
            list.Add(e);
        }
    }

    /// <summary>
    /// Registers a top-level building block so the documentSymbol
    /// provider can list it. Re-adding the same name replaces the
    /// previous block.
    /// </summary>
    public void AddBuildingBlock(ISystemVerilogBuildingBlock block) =>
        _buildingBlocks[block.Name] = block;

    /// <summary>
    /// Registers a directly-declared named element of the file (e.g. a
    /// package-level typedef or constant). These are exposed through the
    /// root's <c>Members</c> collection.
    /// </summary>
    public void AddMember(ISystemVerilogNamedElement member) => _members.Add(member);

    internal IReadOnlyList<ISystemVerilogNamedElement> Members => _members;

    public ISystemVerilogDocument GetOrCreateDocument() => _document ??= new InMemoryDocument(this);

    /// <summary>
    /// Finds the element whose range covers the index (declaration or
    /// reference). If the index is on a reference, the resolved declaration
    /// (same name, first declaration in any file) is returned.
    /// </summary>
    public ISystemVerilogNamedElement? FindDefinition(int index)
    {
        InMemoryElement? at = FindElementAt(index);
        if (at == null) return null;
        if (!at.IsReference) return at;
        return at.ResolveDeclaration() ?? (ISystemVerilogNamedElement?)at;
    }

    public InMemoryElement? FindElementAt(int index)
    {
        EnsureBuilt();
        foreach (InMemoryElement e in _allElements)
        {
            if (e.DefinitionRange is { } r && r.Contains(index)) return e;
        }
        return null;
    }

    /// <summary>
    /// Manual symbols (registered via AddSymbol) take precedence over
    /// parser-produced elements for the definition / references queries.
    /// </summary>
    /// <summary>Colouring tokens for the document (lazily parsed).</summary>
    internal List<TokenInfo> GetTokens()
    {
        EnsureBuilt();
        // Prefer tokens derived from the real parser's color segments when
        // available (editor-identical coloring); fall back to the lightweight
        // scanner for files the real parser could not handle.
        List<TokenInfo>? parserTokens = GetParserColorTokens();
        if (parserTokens != null && parserTokens.Count > 0)
        {
            parserTokens = NormalizeTokens(parserTokens);
            _cachedTokens = parserTokens;
            return parserTokens;
        }
        return _cachedTokens ??= NormalizeTokens(
            LightweightParser.Parse(((InMemoryCodeDocument)CodeDocument).GetText()).Tokens);
    }

    /// <summary>
    /// Make a token list a valid LSP semantic-token stream: strictly
    /// increasing start offsets, no duplicates and no overlaps.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The real parser writes the same span more than once. A module instance
    /// port connection such as <c>.AA ( aaaa )</c> gets both the generic
    /// reference colour and the data-object colour for <c>AA</c> / <c>aaaa</c>
    /// (observed on <c>verilog_sample/mySample/mod2.v</c>: <c>AA</c> as
    /// Identifier + Net and <c>aaaa</c> as Net + Identifier at the exact same
    /// offset), and declarations are coloured by both the declaration path and
    /// the identifier path.
    /// </para>
    /// <para>
    /// Emitting them all breaks two rules VS Code enforces on semantic tokens:
    /// the stream must be sorted, and a token must not overlap the previous
    /// one. VS Code logs <c>Overlapping semantic tokens detected at
    /// lineNumber N, column M</c> and drops the offending token, so the span
    /// silently loses its colour. Folding the duplicates here keeps the most
    /// specific type (register / net / parameter ... over the generic
    /// "identifier") and makes the rest of the stream valid.
    /// </para>
    /// </remarks>
    internal static List<TokenInfo> NormalizeTokens(List<TokenInfo> tokens)
    {
        if (tokens.Count <= 1) return tokens;

        List<TokenInfo> sorted = new(tokens);
        sorted.Sort((a, b) =>
        {
            int byStart = a.Start.CompareTo(b.Start);
            if (byStart != 0) return byStart;
            // same start: most specific type first, then the longest span
            int byPriority = TokenTypePriority(a.Type).CompareTo(TokenTypePriority(b.Type));
            if (byPriority != 0) return byPriority;
            return b.End.CompareTo(a.End);
        });

        List<TokenInfo> result = new(sorted.Count);
        foreach (TokenInfo token in sorted)
        {
            if (token.End <= token.Start) continue;     // empty span

            // A comment ANNOTATION is painted on top of the comment that
            // contains it (`// @sync:clk`: Comment over the whole line,
            // Annotation over "@sync:clk"). Dropping it as an overlap - which
            // is what the plain "skip anything that starts before the last end"
            // rule did - made annotations the same colour as the comment.
            // Emit it instead, splitting the covering token around it so the
            // stream still never overlaps.
            if (IsNestedHighlight(token, result))
            {
                SplitAround(result, token);
                continue;
            }

            if (result.Count > 0 && token.Start < result[result.Count - 1].End)
            {
                continue;                               // overlaps an emitted token
            }
            result.Add(token);
        }
        return result;
    }

    /// <summary>
    /// True when <paramref name="token"/> sits INSIDE the last emitted token and
    /// is a comment annotation, i.e. the parser deliberately re-coloured part of
    /// a comment.
    /// </summary>
    private static bool IsNestedHighlight(TokenInfo token, List<TokenInfo> emitted)
    {
        if (token.Type != TokenTypes.Annotation) return false;
        if (emitted.Count == 0) return false;
        TokenInfo last = emitted[emitted.Count - 1];
        if (last.Type != TokenTypes.Comment) return false;
        return token.Start >= last.Start && token.End <= last.End;
    }

    /// <summary>
    /// Replaces the last emitted token with the parts of it that do not overlap
    /// <paramref name="inner"/>, then appends <paramref name="inner"/>. Used to
    /// punch an annotation out of the comment that covers it.
    /// </summary>
    private static void SplitAround(List<TokenInfo> emitted, TokenInfo inner)
    {
        TokenInfo outer = emitted[emitted.Count - 1];
        emitted.RemoveAt(emitted.Count - 1);

        // leading part (before the annotation)
        if (inner.Start > outer.Start)
        {
            emitted.Add(new TokenInfo { Start = outer.Start, End = inner.Start, Type = outer.Type });
        }
        emitted.Add(inner);
        // trailing part (after the annotation)
        if (inner.End < outer.End)
        {
            emitted.Add(new TokenInfo { Start = inner.End, End = outer.End, Type = outer.Type });
        }
    }

    /// <summary>
    /// Ranking used by <see cref="NormalizeTokens"/> when two tokens start at
    /// the same offset: a smaller value wins. A concrete data type
    /// (register / net / parameter / variable) is more informative than the
    /// generic "identifier" the reference path emits.
    /// </summary>
    private static int TokenTypePriority(TokenTypes type) => type switch
    {
        TokenTypes.Register => 0,
        TokenTypes.Property => 1,   // net
        TokenTypes.Parameter => 2,
        TokenTypes.Variable => 3,
        TokenTypes.Type => 4,
        TokenTypes.Function => 5,
        TokenTypes.Macro => 6,
        TokenTypes.Keyword => 7,
        TokenTypes.Number => 8,
        TokenTypes.String => 9,
        TokenTypes.Comment => 10,
        TokenTypes.Annotation => 10,  // re-coloured part of a comment
        TokenTypes.Identifier => 11,  // declared name (module / instance / port label)
        _ => 12,                    // reference (generic fallback)
    };

    /// <summary>
    /// Builds tokens from the real parser's colour spans through the UI-free
    /// <c>ColorSegmentReader</c>. Returns null when no parsed document is
    /// available (e.g. the real parser was skipped).
    /// </summary>
    private List<TokenInfo>? GetParserColorTokens()
    {
        try
        {
            SystemVerilogCore.Verilog.ParsedDocument? parsed = _parsedDocument;
            if (parsed == null) return null;

            List<SystemVerilogCore.Diagnostics.ColorSegmentReader.Segment> segments =
                SystemVerilogCore.Diagnostics.ColorSegmentReader.GetSegments(parsed.VerilogDocument);
            if (segments.Count == 0) return null;

            List<TokenInfo> tokens = new(segments.Count);
            foreach (var s in segments)
            {
                tokens.Add(new TokenInfo { Start = s.Index, End = s.Index + s.Length, Type = ColorTypeToTokenType(s.Type) });
            }
            return tokens;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Maps the parser's palette slot to the LSP token type legend (keyword,
    /// comment, string, number, macro, function, type, variable, property,
    /// parameter, register, identifier).
    /// </summary>
    /// <remarks>
    /// Takes the contract enum <see cref="SystemVerilogCore.Documents.VerilogColorType"/>
    /// rather than the plugin's alias of it, so this mapping does not name the
    /// editor assembly.
    /// </remarks>
    private static TokenTypes ColorTypeToTokenType(
        SystemVerilogCore.Documents.VerilogColorType colorType) => colorType switch
    {
        SystemVerilogCore.Documents.VerilogColorType.Keyword => TokenTypes.Keyword,
        SystemVerilogCore.Documents.VerilogColorType.Comment => TokenTypes.Comment,
        // Comment annotations (`@sync`, `@clock`, `@scope ...`) are painted
        // INSIDE the comment with HighLightedComment / CommentAnnotation.
        // Reporting them as "comment" made them the same colour as the
        // surrounding comment text, i.e. invisible as annotations.
        SystemVerilogCore.Documents.VerilogColorType.HighLightedComment => TokenTypes.Annotation,
        SystemVerilogCore.Documents.VerilogColorType.CommentAnnotation => TokenTypes.Annotation,
        SystemVerilogCore.Documents.VerilogColorType.Number => TokenTypes.Number,
        // Identifier is the parser's "declared name" colour: the module name of
        // an instantiation, the instance name, a named port label, a function /
        // task name. It must map to the "identifier" token type (teal), which
        // is what the editor shows.
        SystemVerilogCore.Documents.VerilogColorType.Identifier => TokenTypes.Identifier,
        SystemVerilogCore.Documents.VerilogColorType.Register => TokenTypes.Register,
        SystemVerilogCore.Documents.VerilogColorType.Net => TokenTypes.Property,
        SystemVerilogCore.Documents.VerilogColorType.Variable => TokenTypes.Variable,
        SystemVerilogCore.Documents.VerilogColorType.Parameter => TokenTypes.Parameter,
        // Anything else (Normal / Inactivated) is a plain reference: the
        // default foreground, never teal.
        _ => TokenTypes.Reference,
    };

    private List<TokenInfo>? _cachedTokens;

    internal ISystemVerilogNamedElement? FindManualElementAt(int index)
    {
        foreach (ISystemVerilogNamedElement e in _manualList)
        {
            if (e.DefinitionRange is { } r && r.Contains(index)) return e;
        }
        return null;
    }

    /// <summary>All elements sharing a name (declarations + references), across the project.</summary>
    internal List<InMemoryElement> GetElementsByName(string name)
    {
        EnsureBuilt();
        return _byName.TryGetValue(name, out var list) ? list : new List<InMemoryElement>();
    }

    /// <summary>
    /// Every declaration element in this file (references excluded), for
    /// workspace/symbol. Empty until the file has been parsed.
    /// </summary>
    internal List<InMemoryElement> GetDeclarationElements()
    {
        EnsureBuilt();
        List<InMemoryElement> result = new();
        foreach (List<InMemoryElement> list in _byName.Values)
        {
            foreach (InMemoryElement e in list)
            {
                if (!e.IsReference) result.Add(e);
            }
        }
        return result;
    }

    /// <summary>First declaration element with the given name in this file (project fallback handled by the project).</summary>
    internal InMemoryElement? FindDeclarationByName(string name)
    {
        EnsureBuilt();
        if (_byName.TryGetValue(name, out var list))
        {
            foreach (InMemoryElement e in list)
            {
                if (!e.IsReference) return e;
            }
        }
        return null;
    }

    public IReadOnlyList<ISystemVerilogNamedElement> FindReferences(int index)
    {
        InMemoryElement? at = FindElementAt(index);
        if (at == null) return System.Array.Empty<ISystemVerilogNamedElement>();
        List<ISystemVerilogNamedElement> result = new();
        string name = at.Name;
        // same-name elements in this file
        if (_byName.TryGetValue(name, out var list))
        {
            foreach (InMemoryElement e in list) result.Add(e);
        }
        return result;
    }

    /// <summary>
    /// Snapshot of the current diagnostics. Returns a copy so callers can
    /// enumerate it while the parse thread replaces the list (the hierarchy
    /// listing reads this for every file in a directory).
    /// </summary>
    internal IReadOnlyList<ISystemVerilogDiagnostic> Diagnostics
    {
        get
        {
            lock (_diagnosticsLock)
            {
                return _diagnostics.ToArray();
            }
        }
    }

    /// <summary>Replaces the diagnostic list after a (re)parse.</summary>
    internal void SetDiagnostics(IEnumerable<ISystemVerilogDiagnostic> diags)
    {
        lock (_diagnosticsLock)
        {
            _diagnostics.Clear();
            _diagnostics.AddRange(diags);
        }
    }

    /// <summary>
    /// Highest severity present in the current diagnostics, or null when the
    /// file is clean. Used by the hierarchy listing to colour the file icon
    /// without copying the whole diagnostic list.
    /// </summary>
    internal SystemVerilogSeverity? HighestDiagnosticSeverity()
    {
        lock (_diagnosticsLock)
        {
            SystemVerilogSeverity? highest = null;
            foreach (ISystemVerilogDiagnostic d in _diagnostics)
            {
                if (d.Severity == SystemVerilogSeverity.Error) return SystemVerilogSeverity.Error;
                if (d.Severity == SystemVerilogSeverity.Warning) highest = SystemVerilogSeverity.Warning;
                else if (highest == null) highest = d.Severity;
            }
            return highest;
        }
    }

    /// <summary>
    /// True when the in-memory text differs from what was last saved. The LSP
    /// host keeps the editor's text in memory, so the editor's "unsaved edits"
    /// shine badge has to come from tracking didChange / didSave here.
    /// </summary>
    internal bool IsDirty => _dirty;

    /// <summary>Marks the buffer as edited (didChange) or saved (didSave).</summary>
    internal void SetDirty(bool dirty) => _dirty = dirty;

    private volatile bool _dirty;
}

/// <summary>A named element (declaration or reference) produced by the lightweight parser.</summary>
internal sealed class InMemoryElement : ISystemVerilogNamedElement
{
    private readonly InMemoryFile _file;
    private readonly InMemoryBlock? _ownerBlock;

    public InMemoryElement(string name, SystemVerilogNamedElementKind kind,
        SystemVerilogRange range, InMemoryFile file, InMemoryBlock? owner, bool isReference = false)
    {
        Name = name;
        Kind = kind;
        Range = range;
        _file = file;
        _ownerBlock = owner;
        IsReference = isReference;
    }

    public string Name { get; }
    public SystemVerilogNamedElementKind Kind { get; }
    public SystemVerilogRange Range { get; }
    public bool IsReference { get; }

    /// <summary>
    /// Declaration detail lines (data type, bit width, port direction, port
    /// list, ...) captured from the parser element this was built from.
    ///
    /// <para>
    /// The parser knows these but <see cref="ISystemVerilogNamedElement"/> does
    /// not carry them (it is the narrow, UI-free view every host shares). They
    /// are captured here at build time so the hover response can show the same
    /// detail the editor's mouse-over hint does. Null when the element had
    /// nothing extra to report.
    /// </para>
    /// </summary>
    internal string? Detail { get; init; }

    /// <summary>
    /// The parser element this was built from, when there is one.
    ///
    /// <para>
    /// The hover response needs the element's own declaration label (the same
    /// runs the editor's mouse-over hint paints) and
    /// <see cref="ISystemVerilogNamedElement"/> cannot carry it. Keeping the
    /// parser element here lets the server ask the plugin adapter for that
    /// label without duplicating the parser's formatting rules. Null for
    /// elements the lightweight scanner produced and for reference sites.
    /// </para>
    /// </summary>
    internal SystemVerilogCore.Verilog.INamedElement? Source { get; init; }

    public SystemVerilogRange? DefinitionRange => Range;

    public ISystemVerilogBuildingBlock? Owner => _ownerBlock;

    public ISystemVerilogFile? File => _file;

    /// <summary>
    /// Resolves this reference to its declaration: first a declaration of
    /// the same name in the same file, otherwise a project-wide lookup.
    /// </summary>
    public ISystemVerilogNamedElement? ResolveDeclaration()
    {
        InMemoryElement? local = _file.FindDeclarationByName(Name);
        if (local != null) return local;
        return _file.ProjectOwner?.FindDeclarationProjectWide(Name);
    }
}

/// <summary>A building block (module / interface / package / class ...) extracted by the parser.</summary>
internal sealed class InMemoryBlock : ISystemVerilogBuildingBlock
{
    private readonly Dictionary<string, ISystemVerilogBuildingBlock> _nested = new();
    private readonly List<ISystemVerilogNamedElement> _members = new();

    public InMemoryBlock(string name, SystemVerilogBuildingBlockKind kind, InMemoryFile file)
    {
        Name = name;
        Kind = kind;
        File = file;
    }

    public string Name { get; }
    public SystemVerilogBuildingBlockKind Kind { get; }
    public ISystemVerilogFile? File { get; }

    /// <summary>Declaration element for this block (set after parsing).</summary>
    internal InMemoryElement? SelfElement;

    public SystemVerilogRange? DefinitionRange => SelfElement?.DefinitionRange;

    // ISystemVerilogBuildingBlock.Kind (new) shadows the inherited
    // ISystemVerilogNamedElement.Kind; expose the named-element kind
    // through an explicit interface implementation.
    SystemVerilogNamedElementKind ISystemVerilogNamedElement.Kind => Kind switch
    {
        SystemVerilogBuildingBlockKind.Module => SystemVerilogNamedElementKind.Module,
        SystemVerilogBuildingBlockKind.Interface => SystemVerilogNamedElementKind.Interface,
        SystemVerilogBuildingBlockKind.Package => SystemVerilogNamedElementKind.Package,
        SystemVerilogBuildingBlockKind.Program => SystemVerilogNamedElementKind.Program,
        SystemVerilogBuildingBlockKind.Checker => SystemVerilogNamedElementKind.Checker,
        SystemVerilogBuildingBlockKind.Primitive => SystemVerilogNamedElementKind.Primitive,
        SystemVerilogBuildingBlockKind.Class => SystemVerilogNamedElementKind.Class,
        _ => SystemVerilogNamedElementKind.Unknown,
    };

    public IReadOnlyDictionary<string, ISystemVerilogBuildingBlock> BuildingBlocks => _nested;

    public IReadOnlyList<ISystemVerilogNamedElement> Members => _members;

    internal void AddMember(ISystemVerilogNamedElement member) => _members.Add(member);

    internal void AddNestedBlock(InMemoryBlock block) => _nested[block.Name] = block;

    public IReadOnlyList<ISystemVerilogAutocompleteItem> AutocompleteItems
    {
        get
        {
            List<ISystemVerilogAutocompleteItem> items = new();
            foreach (ISystemVerilogNamedElement member in _members)
            {
                items.Add(new SystemVerilogAutocompleteItem(
                    member.Name,
                    member.Kind switch
                    {
                        SystemVerilogNamedElementKind.Module => SystemVerilogAutocompleteItemKind.Module,
                        SystemVerilogNamedElementKind.Interface => SystemVerilogAutocompleteItemKind.Interface,
                        SystemVerilogNamedElementKind.Package => SystemVerilogAutocompleteItemKind.Package,
                        SystemVerilogNamedElementKind.Program => SystemVerilogAutocompleteItemKind.Program,
                        SystemVerilogNamedElementKind.Checker => SystemVerilogAutocompleteItemKind.Checker,
                        SystemVerilogNamedElementKind.Primitive => SystemVerilogAutocompleteItemKind.Primitive,
                        SystemVerilogNamedElementKind.Class => SystemVerilogAutocompleteItemKind.Class,
                        SystemVerilogNamedElementKind.Function => SystemVerilogAutocompleteItemKind.Function,
                        SystemVerilogNamedElementKind.Task => SystemVerilogAutocompleteItemKind.Task,
                        SystemVerilogNamedElementKind.Typedef => SystemVerilogAutocompleteItemKind.Typedef,
                        SystemVerilogNamedElementKind.Net => SystemVerilogAutocompleteItemKind.Net,
                        SystemVerilogNamedElementKind.Port => SystemVerilogAutocompleteItemKind.Port,
                        SystemVerilogNamedElementKind.Parameter => SystemVerilogAutocompleteItemKind.Parameter,
                        SystemVerilogNamedElementKind.LocalParameter => SystemVerilogAutocompleteItemKind.LocalParameter,
                        _ => SystemVerilogAutocompleteItemKind.Variable,
                    }));
            }
            return items;
        }
    }

    public ISystemVerilogBuildingBlock? Owner => null;
}

internal sealed class InMemoryCodeDocument : ISystemVerilogCodeDocument,
    SystemVerilogCore.Documents.IVerilogTextDocument
{
    private string _text;
    private int[] _lineStarts;

    public InMemoryCodeDocument(string text)
        : this(text, 1)
    {
    }

    /// <summary>
    /// Creates a buffer stamped with <paramref name="version"/>.
    ///
    /// <para>
    /// The host passes the client's <c>didChange</c> version here, so the
    /// document's <see cref="Version"/> tracks the editor's document version
    /// instead of restarting at 1 whenever the buffer is replaced. Readers use it
    /// to tell a cached parse result from a stale one, so a reset would make an
    /// edited file look unchanged.
    /// </para>
    /// </summary>
    public InMemoryCodeDocument(string text, ulong version)
    {
        _text = text ?? string.Empty;
        _lineStarts = ComputeLineStarts(_text);
        Version = version == 0 ? 1 : version;
    }

    public int Length => _text.Length;
    public int LineCount => _lineStarts.Length;
    public ulong Version { get; private set; }

    // ---- IVerilogTextDocument --------------------------------------------
    // The parser writes colour spans, diagnostic marks and fold regions into
    // the buffer it tokenises. This host reads the colours back (semantic
    // tokens) and ignores the marks / foldings (it reports diagnostics and
    // folding ranges from the parse result instead), so those are no-ops here.

    /// <summary>Colour spans, in document order, as (index, length, palette).</summary>
    internal List<SystemVerilogCore.Documents.VerilogColorSpan> Colors { get; } = new();

    void SystemVerilogCore.Documents.IVerilogTextDocument.SetColorAt(int index, byte colorIndex, int length)
    {
        if (length <= 0) return;
        Colors.Add(new SystemVerilogCore.Documents.VerilogColorSpan(index, length, colorIndex));
    }

    /// <summary>The colour spans the parser painted into this buffer.</summary>
    IReadOnlyList<SystemVerilogCore.Documents.VerilogColorSpan>
        SystemVerilogCore.Documents.IVerilogTextDocument.GetColorSpans() => Colors;

    /// <summary>No-op: this host reports diagnostics from the parse result.</summary>
    void SystemVerilogCore.Documents.IVerilogTextDocument.SetMarkAt(int index, int length, byte markIndex)
    {
    }

    /// <summary>Fold regions the parser recorded on this buffer.</summary>
    internal List<SystemVerilogCore.Documents.VerilogFoldRegion> FoldRegions { get; } = new();

    void SystemVerilogCore.Documents.IVerilogTextDocument.AppendBlock(int startIndex, int lastIndex) =>
        FoldRegions.Add(new SystemVerilogCore.Documents.VerilogFoldRegion(startIndex, lastIndex, null));

    void SystemVerilogCore.Documents.IVerilogTextDocument.AppendBlock(
        int startIndex, int lastIndex, string name, bool defaultClose) =>
        FoldRegions.Add(new SystemVerilogCore.Documents.VerilogFoldRegion(startIndex, lastIndex, name));

    /// <summary>The fold regions the parser recorded on this buffer.</summary>
    IReadOnlyList<SystemVerilogCore.Documents.VerilogFoldRegion>
        SystemVerilogCore.Documents.IVerilogTextDocument.GetFoldRegions() => FoldRegions;

    string SystemVerilogCore.Documents.IVerilogTextDocument.CreateString() => _text;

    string SystemVerilogCore.Documents.IVerilogTextDocument.CreateString(int startIndex, int length) =>
        GetText(startIndex, length);

    int SystemVerilogCore.Documents.IVerilogTextDocument.GetLineLength(int line) => GetLineText(line).Length;

    /// <summary>A fresh buffer with the same text; colours are not carried over.</summary>
    SystemVerilogCore.Documents.IVerilogTextDocument
        SystemVerilogCore.Documents.IVerilogTextDocument.CreateSnapshot() =>
        new InMemoryCodeDocument(_text);

    /// <summary>
    /// The file this buffer belongs to, so a parse can attach diagnostics to it.
    ///
    /// <para>
    /// A parse drops a message when the buffer belongs to no file (there would be
    /// nothing to attach it to), so this must be set for the host's diagnostics
    /// to survive.
    /// </para>
    /// </summary>
    internal SystemVerilogCore.Documents.IVerilogDocumentFile? Owner { get; set; }

    SystemVerilogCore.Documents.IVerilogDocumentFile?
        SystemVerilogCore.Documents.IVerilogTextDocument.File => Owner;

    public char GetCharAt(int index) => index < 0 || index >= _text.Length ? '\0' : _text[index];

    public string GetText(int startIndex, int length)
    {
        if (startIndex < 0) startIndex = 0;
        if (startIndex >= _text.Length) return string.Empty;
        if (startIndex + length > _text.Length) length = _text.Length - startIndex;
        return _text.Substring(startIndex, length);
    }

    public string GetText() => _text;

    public string GetLineText(int line)
    {
        if (line < 0 || line >= _lineStarts.Length) return string.Empty;
        int start = _lineStarts[line];
        int end = line + 1 < _lineStarts.Length ? _lineStarts[line + 1] : _text.Length;
        while (end > start && (_text[end - 1] == '\n' || _text[end - 1] == '\r'))
        {
            end--;
        }
        return _text.Substring(start, end - start);
    }

    public int GetLineAt(int index)
    {
        if (_lineStarts.Length == 0) return 0;
        int lo = 0, hi = _lineStarts.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (_lineStarts[mid] <= index) lo = mid; else hi = mid - 1;
        }
        return lo;
    }

    public int GetLineStartIndex(int line)
    {
        if (line < 0) return 0;
        if (line >= _lineStarts.Length) return _text.Length;
        return _lineStarts[line];
    }

    public int GetLineLength(int line) => GetLineText(line).Length;

    public bool TryGetWord(int index, out int wordStart, out int wordLength)
    {
        wordStart = 0;
        wordLength = 0;
        if (index < 0 || index >= _text.Length) return false;
        char c = _text[index];
        if (!IsWordChar(c)) return false;

        int s = index;
        while (s > 0 && IsWordChar(_text[s - 1])) s--;
        int e = index;
        while (e < _text.Length && IsWordChar(_text[e])) e++;
        wordStart = s;
        wordLength = e - s;
        return true;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$';

    private static int[] ComputeLineStarts(string text)
    {
        if (text.Length == 0) return new[] { 0 };
        int count = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') count++;
        }
        int[] starts = new int[count];
        starts[0] = 0;
        int idx = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' && idx < count)
            {
                starts[idx++] = i + 1;
            }
        }
        return starts;
    }
}

internal sealed class InMemoryDocument : ISystemVerilogDocument
{
    public InMemoryDocument(InMemoryFile file)
    {
        File = file;
        Root = new RootBlock(file);
    }

    public ISystemVerilogFile File { get; }
    public ISystemVerilogBuildingBlock Root { get; }

    public IReadOnlyList<ISystemVerilogDiagnostic> Diagnostics =>
        ((InMemoryFile)File).Diagnostics;

    public ISystemVerilogNamedElement? FindElementAt(int index) =>
        ((InMemoryFile)File).FindElementAt(index);
}

/// <summary>
/// Adapts an <see cref="InMemoryProject"/>'s item table to the parser-facing
/// <see cref="SystemVerilogCore.Projects.IVerilogItemTree"/> surface.
///
/// <para>
/// The parser resolves <c>`include</c> targets by asking two questions: "is
/// there a file at this project-relative path" and "is there a file with this
/// name anywhere". Both are answered over the project's own file table, so the
/// language server no longer has to fake an editor item tree.
/// </para>
/// </summary>
internal sealed class InMemoryItemTree : SystemVerilogCore.Projects.IVerilogItemTree
{
    private readonly InMemoryProject project;

    public InMemoryItemTree(InMemoryProject project)
    {
        this.project = project;
    }

    /// <summary>
    /// Returns the file at <paramref name="relativePath"/>, or null. Paths are
    /// compared '/'-normalised and case-insensitively.
    /// </summary>
    public SystemVerilogCore.Projects.IVerilogItem? FindByRelativePath(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath)) return null;
        string target = Normalize(relativePath);
        foreach (InMemoryFile file in project.FilesInternal)
        {
            if (Normalize(project.GetProjectRelativePath(file.AbsolutePath)) == target) return file;
        }
        return null;
    }

    /// <summary>
    /// Returns a file whose name matches <paramref name="fileName"/>, or null.
    /// Any directory prefix is stripped first, because the caller may pass
    /// "include_directory/defs.sv" while the table is keyed by "defs.sv".
    /// </summary>
    public SystemVerilogCore.Projects.IVerilogItem? FindByName(string fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return null;
        string name = fileName;
        int slash = name.LastIndexOf('/');
        if (slash >= 0) name = name.Substring(slash + 1);

        foreach (InMemoryFile file in project.FilesInternal)
        {
            string? relativePath = project.GetProjectRelativePath(file.AbsolutePath);
            string candidate = relativePath == null ? "" : Normalize(relativePath);
            int candidateSlash = candidate.LastIndexOf('/');
            string candidateName = candidateSlash >= 0 ? candidate.Substring(candidateSlash + 1) : candidate;
            if (string.Equals(candidateName, name, StringComparison.OrdinalIgnoreCase)) return file;
        }
        return null;
    }

    private static string Normalize(string? path) => (path ?? "").Replace('\\', '/');
}

internal sealed class RootBlock : ISystemVerilogBuildingBlock
{
    public RootBlock(InMemoryFile file)
    {
        File = file;
    }

    public string Name => "$root";
    public SystemVerilogBuildingBlockKind Kind => SystemVerilogBuildingBlockKind.Root;
    public SystemVerilogRange? DefinitionRange => null;
    public ISystemVerilogFile? File { get; }

    public IReadOnlyDictionary<string, ISystemVerilogBuildingBlock> BuildingBlocks
    {
        get
        {
            // The RootBlock forwards to the file's building-block table so
            // LSP consumers see the same blocks the editor would render.
            // A small wrapper dictionary is allocated on every access to
            // keep the surface immutable; the in-memory core is only used
            // for tests and the simple language server, so the cost is
            // negligible.
            InMemoryFile mem = (InMemoryFile)File!;
            return new Dictionary<string, ISystemVerilogBuildingBlock>(mem.TopLevelBlocks
                .ToDictionary(b => b.Name, b => b));
        }
    }

    public IReadOnlyList<ISystemVerilogNamedElement> Members
    {
        get
        {
            InMemoryFile mem = (InMemoryFile)File!;
            return mem.Members;
        }
    }

    public ISystemVerilogBuildingBlock? Owner => null;

    SystemVerilogNamedElementKind ISystemVerilogNamedElement.Kind => SystemVerilogNamedElementKind.Unknown;

    public IReadOnlyList<ISystemVerilogAutocompleteItem> AutocompleteItems
    {
        get
        {
            InMemoryFile mem = (InMemoryFile)File!;
            List<ISystemVerilogAutocompleteItem> items = new();
            foreach (ISystemVerilogNamedElement member in mem.Members)
            {
                items.Add(new SystemVerilogAutocompleteItem(member.Name, SystemVerilogAutocompleteItemKind.Unknown));
            }
            return items;
        }
    }
}
