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
    /// Called with each project's parser settings right after they are created,
    /// or null when the host configures nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why the core holds it rather than the handler.</b> The settings object
    /// is created by the PROJECT (lazily, inside its
    /// <c>IVerilogProject.Settings</c> getter), and a project can be created from
    /// several places - the workspace scan, a hierarchy request, a document open.
    /// Installing the hook on the core is what makes every one of them see it,
    /// instead of only the path that happened to run first.
    /// </para>
    /// <para>
    /// <b>It runs before the settings are published</b>, so the tables it writes
    /// are in place before the first parse reads them. See
    /// <see cref="InMemoryProject.ParserSettings"/>.
    /// </para>
    /// </remarks>
    internal Action<
        SystemVerilogCore.Verilog.VerilogProjectSettings,
        SystemVerilogCore.Data.ProjectSettingsContext>? ConfigureProjectSettings { get; set; }

    /// <summary>
    /// Set by the LSP host so a data-layer change can be pushed to the client
    /// (as <c>rtl/hierarchyInvalidated</c>). Null in tests / headless runs,
    /// where the callback is simply not invoked.
    ///
    /// <para>
    /// Lives on the core rather than on a project because the host owns one
    /// handler for the whole session, while items live in per-project trees.
    /// </para>
    /// </summary>
    internal Action<string, string?, string?>? PresentationChangedNotification { get; set; }

    /// <summary>
    /// Subscribed to every item's <see cref="SystemVerilogCore.Data.VerilogItem.PresentationChanged"/>,
    /// so a level that lands during a walk reaches the client.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Synchronous, on the thread that announced the change.</b> The push
    /// has always been called from the thread doing the work (the message loop
    /// for didSave, a walk's task for a parsed level), and
    /// <c>LspStreamWriter</c> serialises its own frames, so no extra thread is
    /// needed - and adding one would break the callers that collect
    /// notifications into a plain list.
    /// </para>
    /// <para>
    /// <b>Why the client can take a burst.</b> A walk announces one node per
    /// instance, so a click on a deep design produces many of these. Each is a
    /// tiny frame ("something changed, ask again"), and the client coalesces the
    /// redraw itself (VS Code batches tree-change events). Dropping the
    /// announcements instead would be the bug this method exists to fix.
    /// </para>
    /// </remarks>
    internal void NotifyItemPresentationChanged(SystemVerilogCore.Data.VerilogItem item)
    {
        // <b>The push names the branch, not just "something changed".</b>
        //
        // The client used to redraw the ROOT and every expanded node for any
        // push, so a level landing deep in one branch made the whole visible tree
        // re-fetch - and it could not tell the node the server had just finished
        // from the rest. Two tokens are reported because they answer different
        // questions:
        //
        //   expandToken       the node whose CHILDREN are now materialised
        //   parentExpandToken the node whose CHILD LIST changed (a sibling
        //                     appeared or disappeared under it)
        //
        // Both come from the tree's own addressing, so the client compares
        // opaque tokens instead of re-deriving an instance path.
        (string? expandToken, string? parentExpandToken) = PresentationTokensOf(item);
        PresentationChangedNotification?.Invoke(
            "hierarchyChanged", expandToken, parentExpandToken);
    }

    /// <summary>
    /// The <c>expandToken</c> / <c>parentExpandToken</c> a change to
    /// <paramref name="item"/> should carry, or nulls when the node has no
    /// addressable ancestor (the workspace root, or a file not yet placed).
    /// </summary>
    /// <remarks>
    /// <b>Derived from the item chain, which is the tree's own identity.</b> A
    /// node's chain of instance names from its FILE is exactly what an expand
    /// token encodes, so this walks up to the file node and reuses the same
    /// encoding <c>rtl/hierarchy</c> uses. Re-deriving it in the handler would be
    /// a second opinion about which node the level belongs to.
    /// </remarks>
    private static (string? ExpandToken, string? ParentExpandToken) PresentationTokensOf(
        SystemVerilogCore.Data.VerilogItem item)
    {
        // Only an INSTANCE carries a chain. A file node's token names the file,
        // and a level landing under it is that file's first instance level.
        SystemVerilogCore.Data.VerilogItem? fileItem = null;
        List<string> path = new();
        for (SystemVerilogCore.Data.VerilogItem? current = item;
             current != null;
             current = current.Parent)
        {
            if (current is SystemVerilogCore.Data.VerilogItemFile fileNode)
            {
                fileItem = fileNode;
                break;
            }
            // The chain is names from the FILE down, so it is built leaf-first
            // and reversed below.
            path.Add(current.Name);
        }

        if (fileItem == null) return (null, null);
        path.Reverse();

        string expandToken = path.Count == 0
            ? ExpandToken.ForFile(fileItem.ID)
            : ExpandToken.ForInstance(fileItem.ID, path);

        // The node that OWNS this one had its child list changed. A file node's
        // owner is the folder / project, which has no expand token, so there is
        // nothing to name - the file's own token already covers the case the
        // client cares about (the level under the file).
        string? parentToken = path.Count <= 1
            ? null
            : ExpandToken.ForInstance(fileItem.ID, path.GetRange(0, path.Count - 1));

        return (expandToken, parentToken);
    }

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
                string normalizedRoot = TrimRootPath(root);
                if (normalizedRoot.Length <= bestLength) continue;

                // The root itself belongs to the project too, not just what is
                // below it: a hierarchy node for a workspace folder addresses
                // the root, and asking "which project owns this folder" has to
                // answer with the project whose root it is.
                string prefix = normalizedRoot + Path.DirectorySeparatorChar;
                if (string.Equals(absolutePath, normalizedRoot, StringComparison.OrdinalIgnoreCase)
                    || absolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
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
    /// <remarks>
    /// The id is checked first, so a caller that already holds a project id
    /// (a hierarchy expand token) reaches exactly that project even when two
    /// open folders happen to share a name. The name lookup is what the
    /// annotation uses.
    /// </remarks>
    internal InMemoryProject? FindProjectByName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;

        foreach (InMemoryProject project in _projects.Values)
        {
            if (string.Equals(project.Id, name, StringComparison.OrdinalIgnoreCase)) return project;
        }
        foreach (InMemoryProject project in _projects.Values)
        {
            if (string.Equals(project.Name, name, StringComparison.OrdinalIgnoreCase)) return project;
        }
        return null;
    }

    /// <summary>
    /// Returns the project that owns <paramref name="rootPath"/>, creating it
    /// on first use.
    ///
    /// <para>
    /// <b>One project per workspace folder.</b> A project IS the name space:
    /// its <c>DefinitionNameSpace</c> / <c>PackageNameSpace</c> /
    /// <c>UnitNameSpace</c> hold only the declarations of the files below its
    /// own root. Two workspaces can therefore declare the same module name
    /// without colliding, and a module of another workspace is <b>not</b>
    /// visible here unless the instantiation says
    /// <c>// @project &lt;folder name&gt;</c>.
    /// </para>
    ///
    /// <para>
    /// The dictionary key is the root path, not the folder name: two open
    /// folders can share a name (<c>a/rtl</c> and <c>b/rtl</c>), and keying by
    /// name would silently merge their name spaces - which is exactly the
    /// cross-workspace leak this type has to prevent. A project that already
    /// owns the root (a "default" project that adopted it from an opened file)
    /// is reused rather than duplicated.
    /// </para>
    /// </summary>
    internal InMemoryProject GetOrCreateProjectForRoot(string? rootPath)
    {
        if (string.IsNullOrEmpty(rootPath)) return GetOrCreateProject("default");

        string normalized = TrimRootPath(rootPath);

        foreach (InMemoryProject project in _projects.Values)
        {
            if (project.OwnsRoot(normalized)) return project;
        }

        // Deliberately no adoption of a rootless project. A rootless project
        // holds the documents that live OUTSIDE every workspace folder (an
        // untitled buffer, a file opened from another directory); letting the
        // first root adopt it would put those files into that workspace's name
        // space, which is exactly the cross-workspace leak this is preventing.
        return _projects.GetOrAdd(normalized, id =>
        {
            InMemoryProject created = new(id, this);
            created.WorkspaceRoots.Add(id);
            return created;
        });
    }

    /// <summary>
    /// Drops a workspace root: the project that owned it disappears when it
    /// has no other root.
    /// </summary>
    internal void RemoveProjectRoot(string? rootPath)
    {
        if (string.IsNullOrEmpty(rootPath)) return;

        string normalized = TrimRootPath(rootPath);
        foreach (InMemoryProject project in _projects.Values)
        {
            if (!project.OwnsRoot(normalized)) continue;

            project.WorkspaceRoots.RemoveAll(
                root => string.Equals(TrimRootPath(root), normalized, StringComparison.OrdinalIgnoreCase));

            // A project with no root has no files and no name to resolve
            // `// @project` by; keeping it would leave an empty name space that
            // `FindProjectByName` could still answer with.
            if (project.WorkspaceRoots.Count == 0) _projects.TryRemove(project.Id, out _);
            return;
        }
    }

    /// <summary>
    /// A root path without its trailing separator, so two spellings of the
    /// same folder compare equal.
    /// </summary>
    internal static string TrimRootPath(string rootPath) =>
        rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    internal InMemoryProject GetOrCreateProject(string projectId)
    {
        // Existing callers (and the test suite) still ask for the historical
        // single project id "default". Resolve that to the one project when
        // there is exactly one, instead of creating a second, empty project
        // next to it.
        if (string.Equals(projectId, "default", StringComparison.Ordinal)
            && _projects.Count == 1)
        {
            foreach (InMemoryProject only in _projects.Values) return only;
        }
        return _projects.GetOrAdd(projectId, id => new InMemoryProject(id, this));
    }

    /// <summary>
    /// The project that holds documents living OUTSIDE every workspace folder
    /// (an untitled buffer, a file opened from another directory).
    ///
    /// <para>
    /// A distinct, permanently rootless project rather than one of the
    /// workspace projects: a project IS a name space, so putting a foreign file
    /// into a workspace project would make its modules visible from that
    /// workspace without <c>// @project</c> - exactly the cross-workspace leak
    /// the per-project name spaces exist to prevent. Such a file is still
    /// parsed, so diagnostics, colours and definition keep working.
    /// </para>
    /// </summary>
    internal InMemoryProject GetOrphanProject() =>
        _projects.GetOrAdd(OrphanProjectId, id => new InMemoryProject(id, this));

    /// <summary>
    /// Id of the project that owns documents outside every workspace folder.
    /// Starts with <c>$</c> so it can never collide with a root path.
    /// </summary>
    private const string OrphanProjectId = "$no-workspace";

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

    // ------------------------------------------------------------------
    // Hierarchy walk (the background parse below a clicked node)
    // ------------------------------------------------------------------

    /// <summary>
    /// Cancels the running hierarchy walk. Only one runs at a time: a click
    /// starts a walk, and a second click abandons the first (see
    /// <see cref="StartHierarchyWalk"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The parse is the expensive part, so the token travels into it
    /// (<c>WordScanner.CheckCancelToken</c> reads it while scanning) instead of
    /// only being checked between files: an abandoned walk of a large subtree
    /// stops within a few tokens rather than finishing a tree nobody will read.
    /// </para>
    /// <para>
    /// Guarded by <see cref="_hierarchyWalkLock"/> rather than being a field
    /// read across threads: the message loop starts walks while a background
    /// task finishes them.
    /// </para>
    /// </remarks>
    /// <summary>
    /// The running background walks, keyed by what supersedes what (see
    /// <see cref="StartHierarchyWalk"/>).
    /// </summary>
    /// <remarks>
    /// Several may run at once: a walk of one subtree must not stop a walk of
    /// an unrelated one. Only the entries sharing a key supersede each other.
    /// </remarks>
    private readonly System.Collections.Generic.Dictionary<
        string, System.Threading.CancellationTokenSource> _hierarchyWalkCancellations =
        new(StringComparer.Ordinal);
    private readonly object _hierarchyWalkLock = new();

    /// <summary>
    /// The cancellation token of the hierarchy walk running on the CURRENT
    /// execution context, or null when the caller is not a walk.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why an async-local and not a field.</b> The same per-instance parse
    /// entry point (<see cref="InMemoryFile.ParseInstanceItem"/>) serves the
    /// background walk AND the foreground requests (the click's own parse, an
    /// expand). A plain field would make a foreground parse inherit the walk's
    /// token and abort the very parse the user is waiting for. An async-local
    /// flows only into the walk's own task, so exactly the walk's parses are
    /// cancellable and a foreground parse always runs to completion.
    /// </para>
    /// <para>
    /// This is what makes "a newer click cancels the previous walk" stop
    /// <b>inside</b> a module parse instead of after it: the parser reads the
    /// token while scanning (<c>WordScanner.CheckCancelToken</c>), so an
    /// abandoned walk of a large module stops within a few tokens.
    /// </para>
    /// </remarks>
    private readonly AsyncLocal<CancellationToken?> _walkToken = new();

    /// <summary>
    /// The walk token of the calling execution context, or null outside a walk.
    /// </summary>
    internal CancellationToken? CurrentWalkToken => _walkToken.Value;

    /// <summary>
    /// How many client <c>rtl/hierarchy</c> requests are being answered right
    /// now, and an event that fires when that count changes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why the walk must wait for this.</b> Both the walk and a listing
    /// request go through <c>InMemoryFile.GetTreeNodeChildren</c>, which takes
    /// one process-wide semaphore (<c>_hierarchyUpdateSemaphore</c>) because the
    /// Updater swaps <c>Data.Item.Items</c> underneath. The semaphore is
    /// <b>not fair</b>: a walk that asks for it again immediately - it does so
    /// once per instance, thousands of times - keeps winning against the
    /// client's one request. That is the reported symptom exactly: the
    /// notification arrives, the client asks for the children, and the answer
    /// queues behind an unbounded number of background instance parses (the
    /// "wait spinner sits there for a long time").
    /// </para>
    /// <para>
    /// So the walk parks here while a request is in flight. It is a one-way
    /// priority: only the walk yields, a request never waits for a walk. The
    /// walk also yields before it starts an instance parse, which is the long
    /// part, so a request that arrives mid-walk is answered promptly.
    /// </para>
    /// </remarks>
    private int _foregroundHierarchyRequests;
    private readonly object _foregroundHierarchyLock = new();
    private System.Threading.ManualResetEventSlim? _foregroundHierarchyIdle;

    /// <summary>
    /// Marks the start of a client <c>rtl/hierarchy</c> request, so the
    /// background walk yields until the matching <see cref="EndForegroundHierarchy"/>.
    /// </summary>
    internal void BeginForegroundHierarchy()
    {
        lock (_foregroundHierarchyLock)
        {
            _foregroundHierarchyRequests++;
            _foregroundHierarchyIdle ??= new System.Threading.ManualResetEventSlim(true);
            _foregroundHierarchyIdle.Reset();
        }
    }

    /// <summary>Marks the end of a client <c>rtl/hierarchy</c> request.</summary>
    internal void EndForegroundHierarchy()
    {
        lock (_foregroundHierarchyLock)
        {
            if (_foregroundHierarchyRequests > 0) _foregroundHierarchyRequests--;
            if (_foregroundHierarchyRequests == 0) _foregroundHierarchyIdle?.Set();
        }
    }

    /// <summary>
    /// Blocks the calling walk until no <c>rtl/hierarchy</c> request is being
    /// answered, or throws when <paramref name="token"/> is cancelled first.
    /// </summary>
    /// <remarks>
    /// Called from the walk only. The wait is bounded (200 ms) so a cancelled
    /// walk notices quickly even while a request is in flight, and so a request
    /// that never calls <see cref="EndForegroundHierarchy"/> cannot park the
    /// walk forever.
    /// </remarks>
    internal void WaitForForegroundHierarchy(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();

            System.Threading.ManualResetEventSlim? idle;
            lock (_foregroundHierarchyLock)
            {
                if (_foregroundHierarchyRequests == 0) return;
                idle = _foregroundHierarchyIdle;
            }
            if (idle == null) return;
            idle.Wait(200, token);
        }
    }

    /// <summary>
    /// Where a hierarchy walk starts: the file the user clicked, plus the chain
    /// of instance names that led to the node.
    /// </summary>
    /// <remarks>
    /// The same addressing the tree itself uses (<c>parentUri</c> plus
    /// <c>instancePathSegments</c>), so the walk resolves the node exactly the
    /// way the listing does and cannot end up on a different one.
    /// </remarks>
    internal sealed class HierarchyWalkRoot
    {
        /// <summary>
        /// URI of the file the instance chain starts at: the file the expansion
        /// request was made on, which is the chain's base - not the immediate
        /// parent of the deepest node.
        /// </summary>
        public required string Uri { get; init; }

        /// <summary>
        /// Instance names below <see cref="Uri"/>. Empty means "the file's own
        /// first level", which is the case for a file node click.
        /// </summary>
        public IReadOnlyList<string> InstancePath { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// Starts the background walk that parses the instance tree below the node
    /// the user just clicked, cancelling any walk still running.
    /// </summary>
    /// <param name="root">
    /// The node whose subtree is walked: the file the click resolved to, with
    /// the chain of instance names below it.
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>Why a walk exists.</b> The hierarchy's first load index-parses every
    /// file (names only, bodies skipped), so the tree shows what each file
    /// declares and nothing deeper. Clicking a node is the point where the user
    /// asked for its children, so that is when the bodies are parsed: the
    /// click's own parse covers one level, and this fills in everything below
    /// it in the background.
    /// </para>
    /// <para>
    /// <b>Why only one.</b> Two walks would parse the same modules twice and
    /// race on the shared name spaces, and the older one's tree is already
    /// stale. Starting a walk therefore cancels the previous one first, which
    /// also makes a user who clicks along a tree cheap: each click abandons the
    /// walk it superseded.
    /// </para>
    /// <para>
    /// The walk announces each level as it lands
    /// (<see cref="SystemVerilogCore.Data.VerilogItem.PresentationChanged"/>),
    /// so the client redraws what became known instead of waiting for the whole
    /// subtree.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Whether the background hierarchy walk may run. Turned on by the LSP
    /// host once a real client session is up.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why it is opt-in.</b> The walk parses the design below a clicked node
    /// in the background, so it mutates parse results while other queries read
    /// them. That is exactly right for a client that redraws as the levels
    /// land, and exactly wrong for a host that is asserting on a fixed parse
    /// result (the test suite, a one-shot command-line run), where it would only
    /// introduce races.
    /// </para>
    /// <para>
    /// Nothing is lost by leaving it off: the walk only fills in levels EARLIER
    /// than the user would otherwise reach them. Every level is still parsed on
    /// demand when it is expanded
    /// (<see cref="InMemoryFile.GetHierarchyChildren"/>).
    /// </para>
    /// </remarks>
    internal bool BackgroundHierarchyWalkEnabled { get; set; }

    /// <summary>
    /// Starts the background walk below <paramref name="root"/>.
    /// </summary>
    /// <param name="root">The node whose subtree is walked.</param>
    /// <param name="cancelKey">
    /// Which walks supersede which. <b>Null (the click path) means "a newer
    /// click supersedes the walk it replaced", whatever file that walk was
    /// for.</b> A non-null key groups walks: a new one cancels only the walks
    /// registered under the same key.
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>A click abandons the walk it replaced.</b> The user is looking at ONE
    /// node; the walk started for the node they clicked before is now work
    /// nobody is waiting for, and letting it run competes with the new one for
    /// the parse semaphore - which is what makes clicking along a tree feel
    /// like it never finishes. So the default (null) cancels everything that is
    /// still running before starting.
    /// </para>
    /// <para>
    /// <b>Why a key still exists.</b> There used to be a single global CTS with
    /// no way out, so two UNRELATED walks killed each other in the cases where
    /// that is wrong: a measured walk of <c>a0 -&gt; ... -&gt; a149</c> stopped
    /// part-way when an unrelated <c>b0 -&gt; ... -&gt; b149</c> started. The key
    /// is how a caller that genuinely wants both (the tests, a whole-design
    /// pass) says so.
    /// </para>
    /// <para>
    /// Note that a whole-design re-parse
    /// (<see cref="WalkAllHierarchiesToLeaves"/>) does not go through here at
    /// all: it runs synchronously to completion, so it is never cancelled
    /// mid-way.
    /// </para>
    /// </remarks>
    internal void StartHierarchyWalk(HierarchyWalkRoot root, string? cancelKey = null)
    {
        if (!BackgroundHierarchyWalkEnabled) return;

        System.Threading.CancellationTokenSource cancellation;
        lock (_hierarchyWalkLock)
        {
            if (string.IsNullOrEmpty(cancelKey))
            {
                // A click: abandon whatever is still running. The user is
                // waiting for the node they just clicked, not for the subtree of
                // the one before it.
                CancelAllHierarchyWalksLocked();
            }
            else if (_hierarchyWalkCancellations.TryGetValue(cancelKey, out var previous))
            {
                // A keyed group: only the walks this one supersedes.
                previous.Cancel();
                previous.Dispose();
                _hierarchyWalkCancellations.Remove(cancelKey);
            }

            cancellation = new System.Threading.CancellationTokenSource();
            // One registration per key: a keyed walk keeps its own slot, and a
            // click (no key) gets the empty key, which is also how the "is any
            // walk running" count stays meaningful.
            _hierarchyWalkCancellations[cancelKey ?? string.Empty] = cancellation;
        }

        // The slot this walk registered under, so its own `finally` can remove
        // exactly that entry and never a newer walk's.
        string slot = cancelKey ?? string.Empty;

        System.Threading.CancellationToken token = cancellation.Token;
        _ = Task.Run(() =>
        {
            // Publish the walk's token to everything this task calls, so the
            // parses it triggers can be cancelled mid-module. Without this the
            // token stopped at the level boundary: a click during a large module
            // parse waited for that whole module before the walk noticed it had
            // been superseded (the reported "long wait before the children
            // appear"). See CurrentWalkToken.
            _walkToken.Value = token;
            try
            {
                WalkHierarchy(root, token);
            }
            catch (OperationCanceledException)
            {
                // superseded by a newer walk (or by an edit): nothing to report
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"rtl/hierarchy: walk failed for {root.Uri}: {ex.Message}");
            }
            finally
            {
                lock (_hierarchyWalkLock)
                {
                    // Remove only OUR entry: a newer walk in the same slot has
                    // already replaced it, and removing that one would leave a
                    // running walk with no handle to cancel.
                    if (_hierarchyWalkCancellations.TryGetValue(slot, out var current)
                        && ReferenceEquals(current, cancellation))
                    {
                        _hierarchyWalkCancellations.Remove(slot);
                    }
                }
                cancellation.Dispose();
            }
        }, token);
    }

    /// <summary>
    /// The loaded file with <paramref name="uri"/>, from whichever project
    /// holds it, or null.
    /// </summary>
    /// <remarks>
    /// A file can be addressed from OUTSIDE its own project: an instance opened
    /// through <c>// @project &lt;name&gt;</c> carries the instantiating file's
    /// URI as its <c>parentUri</c>, and that file lives in the other project.
    /// Resolving the instance therefore has to look across every project.
    /// </remarks>
    internal InMemoryFile? FindFileByUri(string? uri)
    {
        if (string.IsNullOrEmpty(uri)) return null;

        // <b>The project that OWNS the path wins.</b> A URI should exist in
        // exactly one project, but the table is per project and a stale entry can
        // outlive a move, so "first project that has it" made the answer depend
        // on dictionary order - the reported "the same relative path resolves to
        // a different route in another project". The owner is decided by the
        // longest matching workspace root (the same rule every other lookup
        // uses), and a project that merely still holds a copy cannot win.
        string? absolutePath = null;
        try { absolutePath = new Uri(uri).LocalPath; } catch { /* not a file URI */ }

        InMemoryProject? owner = FindProjectForPath(absolutePath);
        if (owner?.FindFile(uri) is InMemoryFile owned) return owned;

        foreach (InMemoryProject project in _projects.Values)
        {
            if (project.FindFile(uri) is InMemoryFile file) return file;
        }
        return null;
    }

    /// <summary>
    /// Parses the level <paramref name="root"/> addresses and pushes the result,
    /// for the expand path that already answered from the previous parse.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why the expand is two steps.</b> Listing a level can require parsing
    /// the instantiated module (its children come from its own
    /// parameter-overridden parse), which on a large module takes long enough
    /// that the user sees nothing happen. So the request lists what the item
    /// already has and answers at once, and this runs afterwards: it parses, the
    /// updater rebuilds the level, and
    /// <see cref="SystemVerilogCore.Data.VerilogItem.PresentationChanged"/>
    /// pushes <c>rtl/hierarchyInvalidated</c> so the client re-asks and sees the
    /// real children.
    /// </para>
    /// <para>
    /// It goes through <see cref="MaterializeHierarchyLevel"/>, i.e. the same
    /// builder the listing uses, so it cannot invent a level the tree would not
    /// show. Failures are logged and swallowed: the request already answered, and
    /// a background failure must not surface as an error the user cannot act on.
    /// </para>
    /// <para>
    /// It is registered under the same cancellation key as the walk, so a newer
    /// click supersedes it instead of letting the two race on one level.
    /// </para>
    /// </remarks>
    internal void ReparseLevelInBackground(
        InMemoryFile file, HierarchyWalkRoot root, System.Threading.CancellationToken token)
    {
        Task task = Task.Run(() =>
        {
            _walkToken.Value = token;
            try
            {
                MaterializeHierarchyLevel(file, root, token);
            }
            catch (OperationCanceledException)
            {
                // superseded by a newer click / an edit: the newer pass wins
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(
                    $"rtl/hierarchy: level parse failed for {root.Uri}: {ex.Message}");
            }
        }, token);

        lock (_levelParseLock) _pendingLevelParses.Add(task);
    }

    /// <summary>
    /// Parses the level <paramref name="root"/> addresses in the background and
    /// pushes the result - the non-blocking form of the click's phase 1.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why the click path does not do this inline.</b> Phase 1 materialises
    /// one level, which on a large module is a full parameter-overridden parse.
    /// Doing it on the request thread stopped the LSP message loop for that
    /// long, so no other command was accepted - the reported "it does not take
    /// other commands while parsing".
    /// </para>
    /// <para>
    /// The reply does not need the level: the client asks for it with its own
    /// <c>rtl/hierarchy</c> request. So this runs detached and the push tells
    /// the client when the level landed.
    /// </para>
    /// </remarks>
    internal void ReparseLevelInBackgroundFor(HierarchyWalkRoot root)
    {
        InMemoryFile? file = FindFileByUri(root.Uri);
        if (file == null) return;
        ReparseLevelInBackground(file, root, System.Threading.CancellationToken.None);
    }

    /// <summary>The level parses started by <see cref="ReparseLevelInBackground"/>.</summary>
    private readonly List<Task> _pendingLevelParses = new();
    private readonly object _levelParseLock = new();

    /// <summary>
    /// Waits until every level parse started so far has finished (for the tests).
    /// </summary>
    /// <remarks>
    /// <b>Why this is needed.</b> The expand answers from the previous parse and
    /// parses afterwards, so a test that expands and asserts immediately would be
    /// asserting on the FIRST half. The real client does not have this problem -
    /// it re-asks when <c>rtl/hierarchyInvalidated</c> arrives - but a test has no
    /// notification sender, so it waits here instead. A level parse that is still
    /// running when this is called is awaited, and one started while waiting is
    /// picked up on the next loop, so a chain of them is covered too.
    /// </remarks>
    internal void WaitForPendingLevelParses()
    {
        while (true)
        {
            Task[] pending;
            lock (_levelParseLock)
            {
                _pendingLevelParses.RemoveAll(t => t.IsCompleted);
                if (_pendingLevelParses.Count == 0) return;
                pending = _pendingLevelParses.ToArray();
            }
            Task.WaitAll(pending, TimeSpan.FromSeconds(30));
        }
    }

    /// <summary>
    /// Stops the running hierarchy walk, if any.
    /// </summary>
    /// <remarks>
    /// Called when an edit makes the walked tree stale: the walk's parse results
    /// describe the previous text, so finishing it would only publish stale
    /// nodes.
    /// </remarks>
    internal void CancelHierarchyWalk()
    {
        lock (_hierarchyWalkLock)
        {
            // Every walk, not just one: an edit invalidates whatever any walk is
            // doing, whatever key it was started under.
            CancelAllHierarchyWalksLocked();
        }
    }

    /// <summary>
    /// Cancels and forgets every registered walk. The caller must hold
    /// <c>_hierarchyWalkLock</c>.
    /// </summary>
    /// <remarks>
    /// Shared by an edit (nothing a walk is doing is still valid) and by a
    /// CLICK: the user is waiting for the node they just clicked, so the walk
    /// started for the previous node is work nobody wants any more - and
    /// letting it run makes the two compete for the parse semaphore, which is
    /// what makes clicking along a tree feel like it never finishes.
    /// </remarks>
    private void CancelAllHierarchyWalksLocked()
    {
        foreach (var cancellation in _hierarchyWalkCancellations.Values)
        {
            cancellation.Cancel();
            cancellation.Dispose();
        }
        _hierarchyWalkCancellations.Clear();
    }

    /// <summary>How many background walks are running right now (for tests).</summary>
    internal int RunningHierarchyWalkCount
    {
        get
        {
            lock (_hierarchyWalkLock) return _hierarchyWalkCancellations.Count;
        }
    }

    /// <summary>
    /// Parses the instance tree below <paramref name="root"/> in TWO phases:
    /// first the one level the user just asked for, then everything down to the
    /// leaves.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why two phases.</b> The click only needs the clicked node's children.
    /// Walking depth-first from there (what this used to do) made the client's
    /// own <c>rtl/hierarchy</c> request queue behind a parse of some unrelated
    /// deep module, which is the reported "the wait spinner sits there for a
    /// long time before the children appear". Phase 1 materialises the level the
    /// user is looking at - through the same builder the listing uses
    /// (<see cref="InMemoryFile.GetTreeNodeChildrenPublic"/>), so it fills in
    /// exactly the nodes the tree will ask for - and announces it. Phase 2 then
    /// fills in the rest in the background, where nobody is waiting for it.
    /// </para>
    /// <para>
    /// <b>Foreground wins.</b> Phase 2 yields to every client
    /// <c>rtl/hierarchy</c> request (see <see cref="WaitForForegroundHierarchy"/>),
    /// so the answer to the click is never queued behind the background work.
    /// The token is checked between levels AND inside the parses (see
    /// <see cref="CurrentWalkToken"/>), so a newer click abandons this walk
    /// instead of waiting for it.
    /// </para>
    /// </remarks>
    private void WalkHierarchy(HierarchyWalkRoot root, System.Threading.CancellationToken token)
    {
        InMemoryFile? file = FindFileByUri(root.Uri);
        if (file == null) return;

        // ---- phase 1: the ONE level the click asked for -------------------
        // Phase 1 already ran on the request thread (see
        // LspHandler.HandleReparse) so the reply carried it; running it again
        // here is cheap - the builder reuses the nodes it made, and every
        // instance parse is skipped by IsInstanceParseCurrent - and it covers a
        // walk started from anywhere else.
        //
        // This is also the "cancel the old walk" boundary: a newer click has
        // already cancelled this token, and phase 1 checks it before touching
        // the tree, so an abandoned walk costs nothing here.
        IReadOnlyList<IVerilogTreeNode> level = MaterializeHierarchyLevel(file, root, token);
        if (level.Count == 0) return;

        // ---- phase 2: everything below, depth first -----------------------
        foreach (IVerilogTreeNode child in level)
        {
            token.ThrowIfCancellationRequested();

            // Only instances nest: an include header and an imported package
            // are leaves in the tree, so descending into them would parse
            // nothing and only cost a lookup.
            if (child.Kind is not (SystemVerilogCore.Tree.VerilogTreeNodeKind.ModuleInstance
                or SystemVerilogCore.Tree.VerilogTreeNodeKind.InterfaceInstance))
            {
                continue;
            }
            WalkBelow(file, child, token);
        }
    }

    /// <summary>
    /// Phase 1: materialises the children of the node
    /// <paramref name="root"/> addresses and announces the level, so the client
    /// can draw it before any deeper parse starts.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is the level the user is waiting for.</b> The click only asked
    /// for the clicked node's children; everything below is speculative. Doing
    /// this first - and on the request thread from the click path - is what
    /// removes the reported "spinner sits there for a long time before the
    /// children appear": previously the depth-first walk started with an
    /// unrelated deep module and the client's own <c>rtl/hierarchy</c> request
    /// queued behind it.
    /// </para>
    /// <para>
    /// Through the same builder the listing uses
    /// (<see cref="InMemoryFile.GetTreeNodeChildrenPublic"/>), so the walk fills
    /// in exactly the nodes the tree will ask for - it does not invent a second
    /// traversal.
    /// </para>
    /// </remarks>
    internal IReadOnlyList<IVerilogTreeNode> MaterializeHierarchyLevel(
        InMemoryFile file, HierarchyWalkRoot root, System.Threading.CancellationToken token)
    {
        // The file itself needs its bodies before anything below it exists: an
        // index parse registered the block names and stopped.
        file.EnsureBuiltForResolve();
        token.ThrowIfCancellationRequested();

        IVerilogTreeNode current = file.CreateTreeNode();
        foreach (string segment in root.InstancePath)
        {
            token.ThrowIfCancellationRequested();
            IVerilogTreeNode? next = null;
            foreach (IVerilogTreeNode candidate in file.GetTreeNodeChildrenPublic(current))
            {
                if (string.Equals(candidate.Name, segment, StringComparison.Ordinal))
                {
                    next = candidate;
                    break;
                }
            }
            if (next == null) return Array.Empty<IVerilogTreeNode>();  // stale chain
            current = next;
        }

        // <b>The REQUESTED node is parsed unconditionally.</b>
        //
        // The click asks for this level, so it is re-parsed whether or not the
        // node's stamp still looks current: "I clicked it and the tree did not
        // change" is indistinguishable from a broken view. Deeper levels keep
        // the stamp check (they were not asked for), but the walk still descends
        // into them either way - see ParseInstanceItem, which returns without
        // parsing while letting the descent continue.
        //
        // RequestReparse() is the existing "this node is stale" flag, so the
        // parse path itself needs no special case: ParseInstanceItem already
        // honours it and bypasses the stamp.
        if (current is SystemVerilogCore.Data.VerilogItem requested) requested.RequestReparse();

        IReadOnlyList<IVerilogTreeNode> children = file.GetTreeNodeChildrenPublic(current);

        // The level just landed: let the client draw it. This is the push that
        // makes the children appear, and it happens BEFORE any deeper parse.
        if (current is SystemVerilogCore.Data.VerilogItem item)
        {
            item.NotifyPresentationChanged();
        }
        return children;
    }

    /// <summary>
    /// Parses every instance reachable below <paramref name="node"/>, announcing
    /// each level as it becomes known.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Depth first, and each instance is parsed BEFORE its children are asked
    /// for: an instance's children come from its own parameter-overridden parse,
    /// so a node that has not been parsed has nothing to list.
    /// </para>
    /// <para>
    /// <b>A cycle on the path stops the descent.</b> SystemVerilog allows a
    /// module to instantiate itself, directly
    /// (<c>module a; a u_a(); endmodule</c>) or through a chain
    /// (<c>m0 -&gt; m1 -&gt; m0</c>), and a recursive module is a real technique for
    /// building structures of a parameterised depth. The INSTANCE TREE of such a
    /// design is infinite, so a depth-first walk of it never returns: that is a
    /// <c>Stack overflow</c> once the stack fills, or an endless
    /// <c>WalkBelow</c> in a stack trace. The parse itself is cheap (one result
    /// per key), so this is a TRAVERSAL problem, not a parse problem.
    /// </para>
    /// <para>
    /// <paramref name="ancestors"/> is therefore the chain of identities on the
    /// CURRENT path, not every node ever visited: the same module instantiated
    /// twice as siblings is legitimate and must be walked twice, while the same
    /// module appearing again under ITSELF can only be a cycle. The identity is
    /// <see cref="IVerilogTreeNode.InstanceKey"/> - file path + module name +
    /// parameter overrides - so a recursive module whose overrides shrink each
    /// level (the usual way a recursion is bounded) is a DIFFERENT identity and
    /// is still walked. Only an exact repeat, i.e. a genuinely unbounded
    /// instantiation, is cut.
    /// </para>
    /// </remarks>
    /// <returns>
    /// False when the subtree was NOT walked completely (a cycle on this path, or
    /// the depth cap), so a caller must not record it as reusable.
    /// </returns>
    private bool WalkBelow(
        InMemoryFile file, IVerilogTreeNode node, System.Threading.CancellationToken token,
        bool yieldToForeground = true,
        HashSet<string>? ancestors = null,
        int depth = 0,
        System.Collections.Concurrent.ConcurrentDictionary<string, byte>? descendedContent = null,
        System.Collections.Concurrent.ConcurrentDictionary<InMemoryFile, byte>? visitedFiles = null,
        WalkTiming? timing = null)
    {
        token.ThrowIfCancellationRequested();

        // <b>The depth cap.</b> The cycle guard below only stops a node reached
        // again ALONG THE SAME PATH; a chain whose identity changes at every
        // level (a parameterised recursion, `rec #(.N(N-1))`) is legitimately
        // infinite in depth, and without a bound the walk would descend until the
        // stack ran out. Cutting here is reported
        // (<see cref="LastWalkTruncated"/>), because the result then describes
        // only the levels above the cut - a host that writes a file list from it
        // must not treat that list as complete.
        if (depth >= MaxWalkDepth)
        {
            // Written from parallel file walks, so it is set atomically: a lost
            // update here would report a truncated walk as complete.
            System.Threading.Volatile.Write(ref _lastWalkTruncated, true);
            return false;
        }

        // The path-based cycle guard (see the remarks). Added before the parse so
        // a node that recurses into itself does not even parse twice, and removed
        // in the finally so siblings are unaffected.
        ancestors ??= new HashSet<string>(StringComparer.Ordinal);
        string identity = WalkNodeIdentity(node);

        // A repeat on the CURRENT path is a cycle. The subtree below it is
        // infinite, so it must not be recorded as walked-to-the-leaves either -
        // hence false rather than true.
        if (!ancestors.Add(identity)) return false;
        try
        {
            return WalkBelowCore(file, node, token, yieldToForeground, ancestors, depth,
                descendedContent, visitedFiles, timing);
        }
        finally
        {
            ancestors.Remove(identity);
        }
    }

    /// <summary>
    /// The instance identities a whole-design walk has already descended to their
    /// leaves for the CURRENT text, or null before the first walk.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why a walk needs this at all.</b> The walk starts from EVERY file, so a
    /// diamond (or a fan-out reached from several starting points) is traversed
    /// once per starting point: the PARSE is cached, but the traversal is not,
    /// and neither is the builder call per level. Measured on a 20-level, 2-way
    /// design that is what made Simulation Setup fail to finish inside 30
    /// seconds - the same levels were re-walked down every path.
    /// </para>
    /// <para>
    /// <b>Why it is not the per-pass set.</b> That one (<c>_freshlyParsedThisPass</c>)
    /// answers "this pass already claimed this content" and must be forgotten
    /// when the pass ends. This one answers "the leaves below this content are
    /// already parsed for the text we have", which is what makes a REPEATED walk
    /// cheap - and is exactly why it has to expire when the text changes.
    /// </para>
    /// <para>
    /// <b>Only COMPLETE subtrees are recorded.</b> A cycle and the depth cap both
    /// leave a subtree unwalked; reusing such a result would present a short
    /// answer as a finished one, which is the failure this analysis exists to
    /// avoid. It is also why the whole set is dropped on an edit rather than
    /// filtered: a parse result that changed may have added or removed nodes
    /// anywhere below it.
    /// </para>
    /// </remarks>
    private System.Collections.Concurrent.ConcurrentDictionary<string, byte>? _completedWalkContent;

    /// <summary>
    /// Forgets what earlier walks descended, because the text it was computed
    /// from changed.
    /// </summary>
    internal void InvalidateCompletedWalks()
    {
        _completedWalkContent = null;
        _completedWalkGeneration = null;
    }

    /// <summary>
    /// The project generations <see cref="_completedWalkContent"/> was computed
    /// from.
    /// </summary>
    /// <remarks>
    /// <b>Belt and braces on purpose.</b> The set is dropped explicitly when a
    /// file is added, removed or edited, but there are several such entry points
    /// and a missed one is a silently stale answer - the exact failure this
    /// analysis exists to prevent. Storing the generation makes the check
    /// self-validating: a set from a different generation is ignored whatever
    /// path changed the project.
    /// </remarks>
    private string? _completedWalkGeneration;

    /// <summary>The current text generation of every project, as one key.</summary>
    private string CurrentTextGeneration()
    {
        System.Text.StringBuilder sb = new();
        foreach (InMemoryProject project in _projects.Values)
        {
            sb.Append(project.Id).Append('=').Append(project.TextChangeGeneration).Append(';');
        }
        return sb.ToString();
    }

    /// <summary>
    /// Keeps the "already descended to the leaves" set for the text we have, or
    /// starts a fresh one when the text changed since it was computed.
    /// </summary>
    /// <remarks>
    /// <b>The generation check is what makes the set safe.</b> It is dropped
    /// explicitly on an edit, but a file appearing or disappearing goes through
    /// several paths; comparing the recorded generation catches every one of
    /// them, so a set computed before a dependency arrived can never make the
    /// next walk skip the subtree that dependency belongs to.
    /// </remarks>
    private void BeginOrContinueWalkContent()
    {
        string generation = CurrentTextGeneration();
        if (_completedWalkContent == null
            || !string.Equals(_completedWalkGeneration, generation, StringComparison.Ordinal))
        {
            _completedWalkContent = new(StringComparer.Ordinal);
            _completedWalkGeneration = generation;
        }
    }

    /// <summary>
    /// How deep <see cref="WalkBelow"/> descends before it gives up.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A backstop, not a design limit.</b> The cycle guard stops a node
    /// reached again on the current path; this stops a chain whose identity
    /// differs at every level, which is a legitimate construct (a parameterised
    /// recursion) but unbounded in depth. Without it the walk recurses until the
    /// stack overflows and takes the process with it.
    /// </para>
    /// <para>
    /// <b>Large on purpose.</b> A real design nests a handful of levels; 512 is
    /// far past anything a simulator would elaborate, so hitting it means the
    /// design (or the parse) is pathological - and in that case the walk reports
    /// <see cref="LastWalkTruncated"/> rather than pretending it finished.
    /// </para>
    /// </remarks>
    internal const int MaxWalkDepth = 512;

    /// <summary>
    /// True when the most recent whole-design walk stopped at
    /// <see cref="MaxWalkDepth"/>, so its result describes only the levels above
    /// the cut.
    /// </summary>
    /// <remarks>
    /// <b>Why a field and not an exception.</b> A truncated walk is a usable
    /// partial answer (the user still gets the levels that were reached), so
    /// aborting the analysis would throw that away. The fact is published next to
    /// the counts instead, and
    /// <c>HierarchyAnalysisResult.WasTruncated</c> carries it to the host.
    /// </remarks>
    internal bool LastWalkTruncated
    {
        get => System.Threading.Volatile.Read(ref _lastWalkTruncated);
        private set => System.Threading.Volatile.Write(ref _lastWalkTruncated, value);
    }

    private bool _lastWalkTruncated;

    /// <summary>
    /// Where a whole-design / scoped walk spent its time, in milliseconds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why the parse time alone is not enough.</b> "The walk is slow" was
    /// diagnosed from the parse log, which reports per-parse durations - but a
    /// walk also waits on locks, rebuilds tree levels and pushes notifications,
    /// and on a large design those can outweigh the parsing. Without a breakdown
    /// the only available conclusion was "parsing is slow", which is not
    /// actionable when the parse log shows a hundred fast parses.
    /// </para>
    /// <para>
    /// <b>Measured around the phases, not inside the parser.</b> The parser has
    /// its own timing; what this adds is what the WALK does around it, so the two
    /// can be subtracted from each other.
    /// </para>
    /// </remarks>
    internal sealed class WalkTiming
    {
        /// <summary>Time spent waiting for the hierarchy lock before a level.</summary>
        public long LockWaitMs;

        /// <summary>Time spent in the tree builder (listing / parsing a level).</summary>
        public long BuildMs;

        /// <summary>Time spent announcing a level to the client.</summary>
        public long NotifyMs;

        /// <summary>Time spent in the upward unresolved pass.</summary>
        public long UnresolvedPassMs;

        /// <summary>Wall time for the whole walk.</summary>
        public long TotalMs;

        /// <summary>How many levels were built.</summary>
        public int Levels;

        /// <summary>One line for the parse log.</summary>
        public string Describe()
        {
            return "walk: " + TotalMs + " ms total ("
                + BuildMs + " build, "
                + LockWaitMs + " lock wait, "
                + NotifyMs + " notify, "
                + UnresolvedPassMs + " unresolved pass), "
                + Levels + " level(s)";
        }

        internal void Add(System.Diagnostics.Stopwatch build,
            System.Diagnostics.Stopwatch notify,
            System.Diagnostics.Stopwatch lockWait)
        {
            System.Threading.Interlocked.Add(ref BuildMs, build.ElapsedMilliseconds);
            System.Threading.Interlocked.Add(ref NotifyMs, notify.ElapsedMilliseconds);
            System.Threading.Interlocked.Add(ref LockWaitMs, lockWait.ElapsedMilliseconds);
            System.Threading.Interlocked.Increment(ref Levels);
        }
    }

    /// <summary>
    /// The timing of the most recent walk, for the caller's log line and for
    /// tests.
    /// </summary>
    internal WalkTiming LastWalkTiming { get; private set; } = new();

    /// <summary>
    /// The identity a walk uses to recognise "this node again" on the current
    /// path: the instance's parse key (file path + module + overrides), which is
    /// exactly what makes two instance nodes interchangeable.
    /// </summary>
    /// <remarks>
    /// Falls back to path + name for a node that is not an instance (it carries
    /// no <see cref="IVerilogTreeNode.InstanceKey"/>), which is enough to spot a
    /// node reached through itself.
    /// </remarks>
    private static string WalkNodeIdentity(IVerilogTreeNode node)
    {
        if (node.InstanceKey is { Length: > 0 } key) return key;
        return node.RelativePath + "|" + node.Name;
    }

    /// <summary>
    /// The body of <see cref="WalkBelow"/>, already inside the cycle guard.
    /// </summary>
    /// <returns>
    /// True when the subtree below <paramref name="node"/> was fully descended,
    /// so its content may be recorded as done for later passes.
    /// </returns>
    private bool WalkBelowCore(
        InMemoryFile file, IVerilogTreeNode node, System.Threading.CancellationToken token,
        bool yieldToForeground, HashSet<string> ancestors, int depth,
        System.Collections.Concurrent.ConcurrentDictionary<string, byte>? descendedContent = null,
        System.Collections.Concurrent.ConcurrentDictionary<InMemoryFile, byte>? visitedFiles = null,
        WalkTiming? timing = null)
    {
        // Before the expensive part (the instance parse inside the builder).
        // A client request that is waiting for the tree semaphore gets it first,
        // so the click's own level is never queued behind this subtree.
        //
        // The synchronous whole-design walk
        // (<see cref="WalkAllHierarchiesToLeaves"/>) passes false: it IS the
        // foreground request, so yielding would park it against itself - and it
        // would wait for a hierarchy request that can only be answered after this
        // one returns.
        System.Diagnostics.Stopwatch lockWait = System.Diagnostics.Stopwatch.StartNew();
        if (yieldToForeground) WaitForForegroundHierarchy(token);
        lockWait.Stop();

        // <b>The builder is where the level's parse happens</b>, so its time is
        // the "build" column. The parse log reports each parse separately; this
        // is what says how much of the walk was spent doing them at all.
        System.Diagnostics.Stopwatch build = System.Diagnostics.Stopwatch.StartNew();
        IReadOnlyList<IVerilogTreeNode> children = file.GetTreeNodeChildrenPublic(node);
        build.Stop();

        // The level just landed: let the client draw it while the rest of the
        // subtree is still being parsed.
        System.Diagnostics.Stopwatch notify = System.Diagnostics.Stopwatch.StartNew();
        if (node is SystemVerilogCore.Data.VerilogItem item)
        {
            item.NotifyPresentationChanged();
        }
        notify.Stop();
        timing?.Add(build, notify, lockWait);

        // <b>The instantiated module's own file is built to its bodies.</b>
        //
        // Listing the instance parses the module AS THAT INSTANCE (with the
        // overrides applied) and caches that result under the instance key. The
        // file's PLAIN parse - the declared-defaults one - is a separate result,
        // and it is the one a compile-list collector reads for a module reached
        // without overrides. It used to be built as a side effect of the
        // whole-design walk visiting every file; a walk scoped to the selection
        // does not visit unrelated files, so the files it DOES reach have to be
        // promoted here.
        //
        // It is a no-op once the file is fully parsed, so this costs a flag check
        // per instance on every later pass.
        if (node is SystemVerilogCore.Data.VerilogInstanceItem { InstancedBuildingBlock.File: { } declaredIn }
            && declaredIn is InMemoryFile declaredFile
            && !ReferenceEquals(declaredFile, file))
        {
            declaredFile.EnsureBuiltForResolve();
            // <b>And its OWN level, not just the instance's - but only for a
            // SCOPED walk.</b>
            //
            // The children built below hang off the INSTANCE node; the
            // compile-list collector looks an instantiation up on the FILE node
            // (<c>file.FindInstanceItem(name)</c>), which is a different list. The
            // whole-design walk fills that in by VISITING every file, so doing it
            // here as well would parse the same level twice (measured: two
            // instances of one module became four parses). Only the scoped walk
            // needs it, and `visitedFiles` is what marks one.
            if (visitedFiles != null && visitedFiles.TryAdd(declaredFile, 0))
            {
                declaredFile.GetTreeNodeChildrenPublic(declaredFile.CreateTreeNode());
            }
        }

        // <b>Stop re-descending content this pass already descended.</b>
        //
        // A fan-out instantiates ONE module from twenty places, and each of those
        // nodes expands to the same subtree - because the subtree comes from the
        // module's parse, which is shared. Walking it twenty times re-asks the
        // builder twenty times for an answer it has already produced.
        //
        // The flag is set AFTER the children were listed and the announcement
        // made, so the level the user is looking at is still drawn on every visit;
        // what is skipped is the descent BELOW it. The node's own re-parse flag was
        // also already cleared by the parse above, so a later visit is not needed
        // for correctness - which is why this cannot repeat the bug the earlier
        // content-keyed attempt had (that one skipped the NODE and left its flag
        // set).
        // <b>Content already descended in THIS pass is not descended again.</b>
        // It IS descended again in a LATER pass (see the reuse set below): "this
        // subtree was walked in the pass that is running" says nothing about the
        // next one, and a walk is started precisely because something changed.
        if (descendedContent != null)
        {
            string contentKey = WalkNodeIdentity(node);
            // TryAdd is the atomic "claim this content": a concurrent walk of
            // another file that reached the same module loses the race and skips,
            // which is exactly right - the work is identical.
            if (!descendedContent.TryAdd(contentKey, 0)) return true;
        }

        // <b>Content a PREVIOUS pass already walked to its leaves is not walked
        // again.</b> This is the de-duplication that makes a large design finish:
        // the walk starts from EVERY file, so without it a diamond or a deep
        // fan-out is re-traversed once per starting point (measured: a 20-level,
        // 2-way design never finished Simulation Setup inside 30 s). The parse
        // itself was already cached, but the traversal - and with it the builder
        // call per level - was not.
        //
        // The key is the instance identity (`ParsedDocument.KeyGenerator`: file +
        // module + overrides), i.e. exactly what makes two nodes the same design.
        // Cycles are NOT recorded, and neither is a subtree that was cut short by
        // the depth cap or a cancellation: those results are not complete, and
        // reusing them would present a short answer as a finished one.
        bool reusable = false;
        string reusableKey = string.Empty;
        if (_completedWalkContent != null)
        {
            reusableKey = WalkNodeIdentity(node);
            reusable = _completedWalkContent.ContainsKey(reusableKey);
        }

        bool complete = true;
        if (!reusable)
        {
            foreach (IVerilogTreeNode child in children)
            {
                token.ThrowIfCancellationRequested();

                // Only instances nest: an include header and an imported package
                // are leaves in the tree, so descending into them would parse
                // nothing and only cost a lookup.
                if (child.Kind is not (SystemVerilogCore.Tree.VerilogTreeNodeKind.ModuleInstance
                    or SystemVerilogCore.Tree.VerilogTreeNodeKind.InterfaceInstance))
                {
                    continue;
                }
                complete &= WalkBelow(file, child, token, yieldToForeground, ancestors, depth + 1,
                    descendedContent, visitedFiles, timing);
            }
        }

        // Recorded only when the whole subtree was descended without a cycle or a
        // cut. `ancestors` already told us a cycle was skipped (the descent
        // returned without visiting), so the flag from the children is what
        // carries that up.
        if (complete && _completedWalkContent != null && reusableKey.Length > 0)
        {
            _completedWalkContent.TryAdd(reusableKey, 0);
        }
        return complete;
    }

    /// <summary>
    /// Parses every hierarchy in <paramref name="projects"/> down to the leaves,
    /// <b>synchronously</b>, and returns when the whole design is parsed.
    /// </summary>
    /// <param name="projects">The projects to walk (every project of the session).</param>
    /// <param name="cancellationToken">Stops the walk between levels.</param>
    /// <returns>How many instance nodes were materialised, for the caller's log.</returns>
    /// <remarks>
    /// <para>
    /// <b>Why this exists.</b> The simulation setup walks the instance tree to
    /// find the files a simulator would compile, and that walk reads
    /// <c>VerilogInstanceItem.ParsedResult</c> - which is filled in only when a
    /// node is EXPANDED. A node that has never been expanded therefore looks
    /// empty, the setup misses everything below it, and the compile list is
    /// silently short. The background walk (<see cref="StartHierarchyWalk"/>) is
    /// not a substitute: it is speculative, cancellable, yields to foreground
    /// requests, and returns immediately.
    /// </para>
    /// <para>
    /// <b>It is deliberately blocking.</b> The user asked for the setup of the
    /// WHOLE design, so the answer has to describe the whole design - a partial
    /// list is worse than a slow one. Everything below is parsed with the same
    /// builder the tree listing uses
    /// (<see cref="InMemoryFile.GetTreeNodeChildrenPublic"/>), so this walk cannot
    /// invent nodes the tree would not show.
    /// </para>
    /// <para>
    /// <b>Ordering.</b> The file the user asked about is walked first, so its
    /// subtree is complete even if the token is cancelled later, and so the
    /// files it reaches land at the top of the setup's list.
    /// </para>
    /// </remarks>
    internal int WalkAllHierarchiesToLeaves(
        IReadOnlyList<InMemoryProject> projects,
        InMemoryFile? first,
        System.Threading.CancellationToken cancellationToken,
        bool parseAllItems = false)
    {
        // "Parse All Items" ignores the re-parse request flags for this pass, so
        // every item is parsed even where the propagation did not reach. The
        // scope is restored on the way out (including on cancellation).
        using IDisposable? allItems = parseAllItems
            ? InMemoryFile.IgnoreReparseRequests()
            : null;

        // <b>"Parse All Items" also bypasses the content cache - once per key.</b>
        // The row means "re-parse it, do not trust what you have"; the per-key part
        // is what keeps a fan-out from being parsed once per node (see
        // ParseInstanceNode). Simulation Setup passes false, so it keeps using the
        // cache, which is right: it is reading the design, not repairing it.
        using IDisposable? fresh = parseAllItems ? InMemoryFile.BeginFreshParsePass() : null;

        // <b>A whole-design walk is the foreground, so it stops the speculative
        // work.</b> The background walk (StartHierarchyWalk) parses the design
        // below a clicked node and yields to every client request; letting it
        // keep running while a menu row walks the whole design means the two
        // compete for the same parse semaphore and the row - the one the user is
        // actually waiting on - loses. It is speculation, so it goes first.
        CancelHierarchyWalk();

        BeginOrContinueWalkContent();

        int parsed = 0;
        LastWalkFileCount = 0;
        LastUnresolvedPassCount = 0;
        // Cleared per walk: the flag describes THIS pass, and a previous pass
        // that hit the cap must not make a complete one look truncated.
        LastWalkTruncated = false;

        // The breakdown the parse log cannot give (see WalkTiming). Shared by the
        // parallel file walks, which is why its fields are updated atomically.
        WalkTiming timing = new();
        System.Diagnostics.Stopwatch total = System.Diagnostics.Stopwatch.StartNew();
        LastWalkTiming = timing;

        // The clicked file first (see the remarks), then every other file of
        // every project. The instance tree of one file can reach another
        // project's files through `// @project`, so walking all of them is what
        // makes the answer complete rather than "complete for one folder".
        // One "already descended" set for the WHOLE pass: a fan-out's twenty
        // instances share one module parse, so the subtree below them is walked
        // once instead of twenty times (see WalkBelowCore).
        // Concurrent, because the files below are walked in parallel and two of
        // them can reach the same content (a fan-out spanning files). A HashSet
        // would corrupt itself under that.
        System.Collections.Concurrent.ConcurrentDictionary<string, byte> descendedContent
            = new(StringComparer.Ordinal);

        if (first != null)
        {
            parsed += WalkFileToLeaves(first, cancellationToken, descendedContent, timing);
        }

        // <b>The other files are walked IN PARALLEL.</b>
        //
        // Each file's walk touches its own buffer, symbol tables and
        // `_buildLock`; the two things it shares are already safe - the project
        // name spaces (`RegisterNameSpace`, which takes a reader/writer lock) and
        // the children list (see VerilogItemList). The instance PARSE no longer
        // runs under the hierarchy semaphore, so it no longer serialises the
        // design either.
        //
        // `first` is walked on its own, BEFORE the parallel part, because the
        // caller asked about it: its subtree must be complete even if the token is
        // cancelled later.
        //
        // `descendedContent` is shared on purpose (a fan-out reached from two
        // different files is the same work) and is therefore concurrent.
        List<InMemoryFile> others = new();
        foreach (InMemoryProject project in projects)
        {
            foreach (InMemoryFile file in project.FilesInternal)
            {
                if (ReferenceEquals(file, first)) continue;
                others.Add(file);
            }
        }

        if (others.Count > 0)
        {
            int workerCount = Math.Min(others.Count, Math.Max(1, Environment.ProcessorCount));
            try
            {
                Parallel.For(
                    0, others.Count,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = workerCount,
                        CancellationToken = cancellationToken,
                    },
                    i => Interlocked.Add(ref parsed,
                        WalkFileToLeaves(others[i], cancellationToken, descendedContent, timing)));
            }
            catch (OperationCanceledException)
            {
                // The caller gave up. Whatever was walked stays walked, which is
                // the state a sequential pass would have left too.
            }
        }

        System.Diagnostics.Stopwatch unresolved = System.Diagnostics.Stopwatch.StartNew();
        ReparseUnresolved(projects, cancellationToken,
            pass => LastUnresolvedPassCount = pass);
        unresolved.Stop();
        timing.UnresolvedPassMs = unresolved.ElapsedMilliseconds;
        timing.TotalMs = total.ElapsedMilliseconds;
        SystemVerilogCore.Global.AppendLog(timing.Describe(), SystemVerilogCore.LogColor.Debug);
        return parsed;
    }

    /// <summary>
    /// Parses ONE selected node and everything below it, and nothing else.
    /// </summary>
    /// <param name="file">The file the instance chain starts at.</param>
    /// <param name="instancePath">
    /// Instance names below <paramref name="file"/>, outermost first; empty means
    /// "the file's own first level".
    /// </param>
    /// <param name="message">Why nothing was walked, or null.</param>
    /// <returns>How many instance nodes were materialised, or -1 when the node did
    /// not resolve.</returns>
    /// <remarks>
    /// <para>
    /// <b>This is what a node menu row must use.</b> "Parse All Items" is invoked
    /// on a NODE, so the work is that node's subtree. The row used to run the
    /// whole-design walk: after the selected file it went on to every unrelated
    /// file and every unresolved reference, which on a real workspace is minutes
    /// of parsing the user did not ask for.
    /// </para>
    /// <para>
    /// <b>The workspace index is still used.</b> Resolving the chain and listing
    /// each level goes through the same builder the tree uses
    /// (<see cref="InMemoryFile.GetTreeNodeChildrenPublic"/>), which reads the
    /// name spaces the workspace scan built - so nothing is re-scanned here. What
    /// is deliberately NOT done is waiting for the whole workspace parse or
    /// re-parsing branches that do not hang off the selected node.
    /// </para>
    /// <para>
    /// <b>No fallback to the whole design.</b> If the chain does not resolve the
    /// tree the user is looking at is stale, and the honest answer is to say so
    /// (the caller reports it in the log and to the user) rather than to parse
    /// everything and pretend that was the request.
    /// </para>
    /// </remarks>
    internal int WalkHierarchyAt(
        InMemoryFile? file,
        IReadOnlyList<string> instancePath,
        System.Threading.CancellationToken cancellationToken,
        bool parseAllItems,
        out string? message)
    {
        message = null;

        using IDisposable? allItems = parseAllItems
            ? InMemoryFile.IgnoreReparseRequests()
            : null;
        using IDisposable? fresh = parseAllItems ? InMemoryFile.BeginFreshParsePass() : null;

        // The row the user is waiting on is the foreground; the speculative walk
        // that fills in a previously clicked subtree is not (see
        // WalkAllHierarchiesToLeaves for the same rule).
        CancelHierarchyWalk();
        BeginOrContinueWalkContent();

        LastWalkFileCount = 0;
        LastUnresolvedPassCount = 0;
        LastWalkTruncated = false;

        // The breakdown the parse log cannot give (see WalkTiming).
        WalkTiming timing = new();
        System.Diagnostics.Stopwatch total = System.Diagnostics.Stopwatch.StartNew();
        LastWalkTiming = timing;

        if (file == null)
        {
            message = "the node's file is not known to the server";
            return -1;
        }

        // <b>The workspace INDEX is used - that is the point of it.</b>
        //
        // Resolving an instantiation to the file that declares it reads the
        // project's `DefinitionNameSpace`, and a file that has never been parsed
        // contributes nothing to it. So a dependency that appeared after the last
        // scan is invisible until it is indexed, and the selection looks like it
        // instantiates nothing.
        //
        // `EnsureProjectIndexed` is a header scan per file and a no-op for any
        // file that already has a parse result, so this is cheap after the first
        // call - and it is what makes "use the index, do not wait for the whole
        // parse" possible at all. It does NOT parse bodies, so no unrelated file
        // is descended into.
        foreach (InMemoryProject known in _projects.Values)
        {
            InMemoryFile.EnsureProjectIndexed(known);
        }

        // The file's own bodies first: an index parse registered the block names
        // and skipped them, so there would be nothing below to walk.
        file.EnsureBuiltForResolve();
        cancellationToken.ThrowIfCancellationRequested();
        System.Threading.Interlocked.Increment(ref _lastWalkFileCount);

        IVerilogTreeNode current = file.CreateTreeNode();
        foreach (string segment in instancePath)
        {
            cancellationToken.ThrowIfCancellationRequested();

            IVerilogTreeNode? next = null;
            foreach (IVerilogTreeNode candidate in file.GetTreeNodeChildrenPublic(current))
            {
                if (string.Equals(candidate.Name, segment, StringComparison.Ordinal))
                {
                    next = candidate;
                    break;
                }
            }
            if (next == null)
            {
                // Reported, not worked around: the tree the user right-clicked is
                // stale, and parsing the whole design would answer a different
                // question.
                message = "the selected node (" + string.Join(".", instancePath)
                    + ") is not in the hierarchy any more; refresh the tree and try again";
                return -1;
            }
            current = next;
        }

        // <b>The selected node itself is parsed.</b> The row was invoked on it, so
        // "I asked for it and nothing happened" must be impossible: the request
        // flag is the existing "this node is stale" signal, and Parse All Items
        // additionally ignores the stamps for the whole pass (see
        // IgnoreReparseRequests).
        if (current is SystemVerilogCore.Data.VerilogItem requested) requested.RequestReparse();

        IReadOnlyList<IVerilogTreeNode> level = file.GetTreeNodeChildrenPublic(current);
        if (current is SystemVerilogCore.Data.VerilogItem landed) landed.NotifyPresentationChanged();

        int parsed = 1;
        System.Collections.Concurrent.ConcurrentDictionary<string, byte> descendedContent
            = new(StringComparer.Ordinal);
        // Every file this walk reaches, at any depth. The unresolved pass below
        // needs exactly this set: it is the selection's own dependency closure.
        System.Collections.Concurrent.ConcurrentDictionary<InMemoryFile, byte> visitedFiles
            = new();

        // <b>The children of the selected node are descended IN PARALLEL.</b>
        //
        // Each branch below the selection is independent: it parses its own
        // content, and the only state they share is already concurrent
        // (`descendedContent` / `visitedFiles` are ConcurrentDictionary, and the
        // content cache is keyed and guarded - see ParseInstanceNode). A design
        // whose selection has ten branches used to parse them one after another,
        // so the row took the SUM of the branches' parse times on a machine with
        // cores to spare.
        //
        // `Parallel.For` rather than a task per child: the fan-out can be large
        // (a wide top level), and an unbounded task list would queue thousands of
        // work items to run a handful at a time. The degree is capped at the
        // processor count for the same reason.
        //
        // The depth cap and the cycle guard are per PATH, so they are unaffected
        // by running paths concurrently - each branch carries its own `ancestors`
        // set (WalkBelow creates one per branch, see its `ancestors ??=`).
        List<IVerilogTreeNode> branches = new();
        foreach (IVerilogTreeNode child in level)
        {
            if (child.Kind is not (SystemVerilogCore.Tree.VerilogTreeNodeKind.ModuleInstance
                or SystemVerilogCore.Tree.VerilogTreeNodeKind.InterfaceInstance))
            {
                continue;
            }
            branches.Add(child);
        }

        if (branches.Count > 0)
        {
            int workerCount = Math.Min(branches.Count, Math.Max(1, Environment.ProcessorCount));
            try
            {
                Parallel.For(
                    0, branches.Count,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = workerCount,
                        CancellationToken = cancellationToken,
                    },
                    i =>
                    {
                        // yieldToForeground: false - this call IS the request the
                        // user is waiting for, so parking it against itself would
                        // deadlock (see WalkBelowCore).
                        WalkBelow(file, branches[i], cancellationToken,
                            yieldToForeground: false,
                            descendedContent: descendedContent, visitedFiles: visitedFiles,
                            timing: timing);
                        System.Threading.Interlocked.Increment(ref parsed);
                    });
            }
            catch (OperationCanceledException)
            {
                // Whatever was descended stays descended; the caller reports the
                // partial result the same way a cancelled sequential pass did.
            }
        }

        // <b>The unresolved pass, over the files this selection REACHED.</b>
        //
        // A file parsed before its dependency existed records the name as
        // unfound, and only a NEW parse result clears it - so a dependency that
        // appeared after the last parse stays invisible to the collector even
        // though the tree now shows it. That is what the whole-design walk fixed
        // with ReparseUnresolved.
        //
        // The scope is the difference: only the files this walk actually visited
        // (the selected subtree's own files, plus the top) are re-parsed. A file
        // the user did not select is not touched, which is the whole point of
        // this entry point - and it is enough, because a name that resolves
        // through some unrelated branch is not this selection's dependency.
        List<InMemoryFile> visited = new(visitedFiles.Keys) { file };
        System.Diagnostics.Stopwatch unresolved = System.Diagnostics.Stopwatch.StartNew();
        ReparseUnresolved(visited, cancellationToken, pass => LastUnresolvedPassCount = pass);
        unresolved.Stop();
        timing.UnresolvedPassMs = unresolved.ElapsedMilliseconds;
        timing.TotalMs = total.ElapsedMilliseconds;

        // The breakdown goes to the parse log, next to the per-parse lines it
        // complements: those say how long each parse took, this says what the
        // walk did around them.
        SystemVerilogCore.Global.AppendLog(timing.Describe(), SystemVerilogCore.LogColor.Debug);
        return parsed;
    }

    /// <summary>
    /// Runs the whole-design walk and reports what it did, for a host that needs
    /// the analysis (not just the side effects) to decide what to do next.
    /// </summary>
    /// <param name="projects">The projects to walk.</param>
    /// <param name="first">The file the user asked about, walked first; may be null.</param>
    /// <param name="cancellationToken">Stops the walk.</param>
    /// <param name="parseAllItems">
    /// Ignores the per-item re-parse flags, i.e. re-parses everything.
    /// </param>
    /// <remarks>
    /// <b>This is the same walk the Simulation Setup row runs</b> - it delegates
    /// to <see cref="WalkAllHierarchiesToLeaves"/> rather than reimplementing it,
    /// which is what keeps a host's own row from scanning the design a second
    /// time. Cancellation is reported rather than thrown: the caller asked for a
    /// report, and a partial design with <c>WasCancelled</c> set is a more useful
    /// answer than an exception when the user is waiting for a file list.
    /// </remarks>
    internal HierarchyAnalysisReport AnalyzeHierarchy(
        IReadOnlyList<InMemoryProject> projects,
        InMemoryFile? first,
        System.Threading.CancellationToken cancellationToken,
        bool parseAllItems = false)
    {
        HierarchyAnalysisReport report = new();
        try
        {
            report.ParsedInstanceCount = WalkAllHierarchiesToLeaves(
                projects, first, cancellationToken, parseAllItems);
            report.VisitedFileCount = LastWalkFileCount;
            report.UnresolvedNames = CollectUnresolvedNames(projects);
        }
        catch (OperationCanceledException)
        {
            // A partial design is still worth reporting: the caller decides
            // whether to use it (see the remarks).
            report.VisitedFileCount = LastWalkFileCount;
            report.WasCancelled = true;
            report.UnresolvedNames = CollectUnresolvedNames(projects);
        }

        // <b>The walk reports whether it was CUT SHORT, and that is a separate
        // fact from "was it cancelled".</b> `WasTruncated` used to be declared
        // and never assigned, so a walk stopped by its depth cap looked exactly
        // like a complete one - and a host that writes a file list from the
        // result would write a short list without knowing.
        //
        // The depth cap is a per-walk budget rather than an exception (a
        // pathologically deep chain must not abort the whole analysis), so the
        // fact has to travel out of the walk itself. It is counted here.
        report.WasTruncated = LastWalkTruncated;

        if (report.WasTruncated)
        {
            SystemVerilogCore.Global.AppendLog(
                "hierarchy analysis: the walk hit its depth cap, so the result describes"
                    + " only the levels above it",
                SystemVerilogCore.LogColor.Warning);
        }
        return report;
    }

    /// <summary>
    /// What <see cref="AnalyzeHierarchy"/> reports: counts plus the names that
    /// are still unresolved.
    /// </summary>
    internal sealed class HierarchyAnalysisReport
    {
        public int ParsedInstanceCount;
        public int VisitedFileCount;
        public bool WasCancelled;
        public bool WasTruncated;
        public IReadOnlyList<string> UnresolvedNames = Array.Empty<string>();

        /// <summary>
        /// True when the node the caller asked about could not be resolved, so
        /// nothing was analysed.
        /// </summary>
        /// <remarks>
        /// <b>Reported instead of falling back to the whole design.</b> A menu row
        /// was invoked on ONE node; answering with a whole-design analysis would
        /// parse everything the user did not select, which is exactly what the
        /// scoped rows exist to avoid - and it would present an answer to a
        /// question nobody asked. The client can act on "the node is stale"
        /// (refresh the tree); it cannot act on "here is the whole design".
        /// </remarks>
        public bool SelectionUnresolved;

        /// <summary>Why nothing was analysed, when <see cref="SelectionUnresolved"/>.</summary>
        public string? Message;
    }

    /// <summary>
    /// Every unresolved name the projects still report, as
    /// <c>RelativePath:Name</c>.
    /// </summary>
    /// <remarks>
    /// Read through <c>PeekParsedDocument</c>: asking for the parse result builds
    /// the file, and this runs AFTER the walk, so it must not start parses of its
    /// own (the same rule <see cref="ReparseUnresolved"/> follows).
    /// </remarks>
    private static IReadOnlyList<string> CollectUnresolvedNames(
        IReadOnlyList<InMemoryProject> projects)
    {
        List<string> names = new();
        foreach (InMemoryProject project in projects)
        {
            foreach (InMemoryFile file in project.FilesInternal)
            {
                SystemVerilogCore.Verilog.ParsedDocument? parsed = file.PeekParsedDocument;
                if (parsed == null || parsed.UnfoundModules.Count == 0) continue;

                string path;
                try
                {
                    path = ((SystemVerilogCore.Documents.IVerilogSourceFile)file).FileRelativePath;
                }
                catch
                {
                    path = file.Id;
                }
                foreach (string name in parsed.UnfoundModules)
                {
                    string entry = path + ":" + name;
                    if (!names.Contains(entry)) names.Add(entry);
                }
            }
        }
        return names;
    }

    /// <summary>
    /// How many files the last whole-design walk actually visited, for the tests
    /// that pin the re-parse-request saving.
    /// </summary>
    /// <remarks>
    /// <b>Why a counter is needed at all.</b> The saving is a skipped TRAVERSAL,
    /// not a skipped parse: the instance cache already makes a repeated parse
    /// cheap, so a test that only counts instance parses cannot tell a pass that
    /// walked everything from one that walked nothing. This is the observable
    /// that can.
    /// </remarks>
    internal int LastWalkFileCount
    {
        get => System.Threading.Volatile.Read(ref _lastWalkFileCount);
        private set => System.Threading.Volatile.Write(ref _lastWalkFileCount, value);
    }

    private int _lastWalkFileCount;

    /// <summary>
    /// How many upward re-parse passes the last whole-design walk needed (for
    /// the tests that pin the dependency ordering).
    /// </summary>
    /// <remarks>
    /// <b>This is the observable for "did the ordering work".</b> A design whose
    /// files are registered in reverse dependency order converges in ONE pass
    /// when the pass is ordered deepest-first, and needed more when it was not -
    /// and the end state (no unfound names) is identical either way, so counting
    /// the passes is the only way to tell the two apart.
    /// </remarks>
    internal int LastUnresolvedPassCount { get; private set; }

    /// <summary>
    /// Re-parses every file that still reports an unresolved instantiation, so
    /// the answer describes the design rather than the order it was parsed in.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why this is needed even after the walk.</b> A parse records the names
    /// it could not resolve in <c>ParsedDocument.UnfoundModules</c>, and that list
    /// is <b>never cleared</b> by a later pass - only a NEW parse result replaces
    /// it. A file parsed before the file that declares its dependency therefore
    /// keeps reporting "unfound module" for the rest of the session, and
    /// Simulation Setup prints those entries verbatim.
    /// </para>
    /// <para>
    /// The walk itself does not fix it: <see cref="WalkFileToLeaves"/> calls
    /// <see cref="InMemoryFile.EnsureBuiltForResolve"/>, which is a no-op for a
    /// file that already has a full parse. So the first file of the design is
    /// parsed while its dependencies are still unparsed, records them as unfound,
    /// and nothing ever revisits that decision.
    /// </para>
    /// <para>
    /// By now every file has been parsed, so a second pass resolves what the
    /// first could not. This is the same two-pass idea as the workspace parse
    /// (<c>ParseFiles</c>), applied where it matters: the walk visits files in
    /// walk order, which is not dependency order.
    /// </para>
    /// </remarks>
    private static void ReparseUnresolved(
        IReadOnlyList<InMemoryProject> projects, System.Threading.CancellationToken cancellationToken,
        Action<int>? onPass = null)
    {
        List<InMemoryFile> all = new();
        foreach (InMemoryProject project in projects)
        {
            foreach (InMemoryFile file in project.FilesInternal) all.Add(file);
        }
        ReparseUnresolvedFiles(projects, all, cancellationToken, onPass);
    }

    /// <summary>
    /// The unresolved pass over an explicit file set: the files a SCOPED walk
    /// reached.
    /// </summary>
    /// <remarks>
    /// <b>Same fixpoint, smaller scope.</b> A menu row was invoked on one node,
    /// so re-parsing a file that only some unrelated branch references would be
    /// work the user did not ask for - and on a large workspace that is most of
    /// the cost. The names that matter to the selection resolve through the
    /// selection's own files, so those are the ones re-parsed.
    /// </remarks>
    private void ReparseUnresolved(
        IReadOnlyList<InMemoryFile> files,
        System.Threading.CancellationToken cancellationToken,
        Action<int>? onPass = null)
    {
        // Every project, because the walk that produced `files` could have
        // crossed into another one through `// @project`: the DEPTH order below
        // is computed over the whole instantiation graph.
        ReparseUnresolvedFiles(
            new List<InMemoryProject>(_projects.Values), files, cancellationToken, onPass);
    }

    /// <summary>
    /// The unresolved fixpoint, over <paramref name="scope"/> only.
    /// </summary>
    /// <remarks>
    /// <paramref name="projects"/> is still needed for
    /// <see cref="ComputeDependencyDepths"/>, which reads the whole instantiation
    /// graph: the ORDER of the re-parses depends on it even when only a few files
    /// are re-parsed.
    /// </remarks>
    private static void ReparseUnresolvedFiles(
        IReadOnlyList<InMemoryProject> projects,
        IReadOnlyList<InMemoryFile> scope,
        System.Threading.CancellationToken cancellationToken,
        Action<int>? onPass = null)
    {
        // <b>Iterated to a fixpoint.</b> One pass is not always enough: a file
        // that reported an unresolved name can itself be the dependency another
        // file was waiting for, so re-parsing it can make a THIRD file resolve -
        // and that third file only reports the new state after its own re-parse.
        // Measured on a chain parsed in reverse order, one pass left the head of
        // the chain still reporting its dependency.
        //
        // The cap is what keeps this from becoming an unbounded loop on a design
        // that genuinely references a missing module: such a file never stops
        // reporting it, so the loop stops when a pass changes nothing (which is
        // the normal exit) or after MaxUnresolvedPasses.
        for (int pass = 0; pass < MaxUnresolvedPasses; pass++)
        {
            // <b>Re-parse in DEPENDENCY order, deepest first.</b>
            //
            // The order is the whole point. This pass used to walk the files in
            // dictionary order, so a file could be re-parsed BEFORE the file that
            // declares what it was waiting for - and its unfound list survived,
            // which is what forced another pass. Measured on a reversed chain:
            // one pass left the head still reporting its dependency.
            //
            // Sorting by "how far down the design a file sits" fixes that in one
            // sweep: a file's dependencies are ALWAYS shallower than the file
            // itself (an instantiation goes from a file to the file it
            // instantiates), so processing deepest-first means every dependency
            // has already been re-parsed and registered by the time a dependent
            // is looked at.
            //
            // The cap stays: a design that references a genuinely missing module
            // never stops reporting it, so the loop still needs the
            // "nothing changed" exit and MaxUnresolvedPasses as a backstop.
            List<InMemoryFile> candidates = new();
            foreach (InMemoryFile file in scope)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Read the field, not the getter: asking for the parse result
                // builds the file, and this pass must not start parses of its own.
                SystemVerilogCore.Verilog.ParsedDocument? parsed = file.PeekParsedDocument;
                if (parsed == null) continue;
                if (parsed.UnfoundModules.Count == 0) continue;

                candidates.Add(file);
            }
            if (candidates.Count == 0) return;   // nothing left: the normal exit
            onPass?.Invoke(pass + 1);

            // <b>Stop when the pass stops IMPROVING, not when it stops working.</b>
            //
            // The exit above only fires when nothing is unfound any more. A file
            // that references a module NOTHING declares stays unfound forever, so
            // that exit never fires and the loop ran the full 4 passes re-parsing
            // it - measured: one missing module = 4 passes, 4 parses of the same
            // text, and the same answer every time.
            //
            // Comparing the unfound COUNT is what separates the two: a pass that
            // resolves something lowers it, a pass over a genuinely missing name
            // leaves it unchanged. So an unchanged count means further passes
            // would only repeat the work.
            //
            // The count is total, not per file: a pass can move a name from one
            // file's list to another's (a dependency that resolves in one place
            // can expose a new unresolved name behind it), and that IS progress.
            int unfoundBefore = TotalUnfound(candidates);

            // Deepest first. The depth is computed per pass because a re-parse
            // can change what a file instantiates (a `generate if` branch), which
            // changes the graph the next pass has to order.
            Dictionary<InMemoryFile, int> depth = ComputeDependencyDepths(projects, cancellationToken);
            candidates.Sort((a, b) => DepthOf(depth, b).CompareTo(DepthOf(depth, a)));

            foreach (InMemoryFile file in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // A full parse of the current text: this is what replaces the
                // parse result (and with it the stale unfound list).
                file.Rebuild();
            }

            // Nothing was resolved, so another pass would re-parse the same files
            // for the same answer (see the note above unfoundBefore).
            if (TotalUnfound(candidates) >= unfoundBefore) return;
        }
    }

    /// <summary>
    /// The unresolved names across <paramref name="files"/>, counted once per
    /// (file, name) pair.
    /// </summary>
    /// <remarks>
    /// Read through <c>PeekParsedDocument</c>: asking for the parse result builds
    /// the file, and this must not start parses of its own.
    /// </remarks>
    private static int TotalUnfound(IReadOnlyList<InMemoryFile> files)
    {
        int total = 0;
        foreach (InMemoryFile file in files)
        {
            total += file.PeekParsedDocument?.UnfoundModules.Count ?? 0;
        }
        return total;
    }

    /// <summary>
    /// How deep each file sits in the instantiation graph: 0 for a file that
    /// instantiates nothing, 1 + the deepest thing it instantiates otherwise.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>What "deep" means here.</b> A file that instantiates a module declared
    /// in another file DEPENDS on that file, so the dependency is one level
    /// shallower. Re-parsing deepest-first therefore re-parses a dependency
    /// before anything that needs it.
    /// </para>
    /// <para>
    /// <b>Cycles.</b> A design can instantiate in a loop (<c>a -&gt; b -&gt; a</c>),
    /// so there is no true topological order. The walk marks the files on the
    /// current path and treats a repeat as depth 0 rather than recursing: the
    /// result is an approximation for cyclic designs, which is all that is
    /// needed - the fixpoint loop still converges, it just may take an extra
    /// pass there.
    /// </para>
    /// <para>
    /// <b>Unresolved names are skipped.</b> A name that does not resolve has no
    /// file to point at, so it cannot contribute a depth. That is correct: the
    /// whole reason it is in the list is that nothing declares it yet.
    /// </para>
    /// </remarks>
    private static Dictionary<InMemoryFile, int> ComputeDependencyDepths(
        IReadOnlyList<InMemoryProject> projects,
        System.Threading.CancellationToken cancellationToken)
    {
        // Resolve a name to the file that declares it, across every project: an
        // instantiation can name another workspace through `// @project`.
        Dictionary<string, InMemoryFile> declaredBy = new(StringComparer.Ordinal);
        foreach (InMemoryProject project in projects)
        {
            foreach (InMemoryFile file in project.FilesInternal)
            {
                SystemVerilogCore.Verilog.ParsedDocument? parsed = file.PeekParsedDocument;
                if (parsed?.Root == null) continue;
                foreach (SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock block
                         in parsed.Root.BuildingBlocks.Values)
                {
                    if (string.IsNullOrEmpty(block.Name)) continue;
                    declaredBy.TryAdd(block.Name, file);
                }
            }
        }

        Dictionary<InMemoryFile, int> depth = new();
        HashSet<InMemoryFile> onPath = new();

        int DepthOfFile(InMemoryFile file)
        {
            if (depth.TryGetValue(file, out int known)) return known;
            // On the current path: a cycle. Answer 0 rather than recursing.
            if (!onPath.Add(file)) return 0;

            int deepest = 0;
            try
            {
                SystemVerilogCore.Verilog.ParsedDocument? parsed = file.PeekParsedDocument;
                if (parsed?.Root != null)
                {
                    foreach (SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock block
                             in parsed.Root.BuildingBlocks.Values)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        foreach (SystemVerilogCore.Verilog.Items.IBuildingBlockInstantiation inst
                                 in block.GetBuildingBlockInstantiations())
                        {
                            string? name = inst.SourceName;
                            if (string.IsNullOrEmpty(name)) continue;
                            if (!declaredBy.TryGetValue(name, out InMemoryFile? target)) continue;
                            if (ReferenceEquals(target, file)) continue;   // self-instance
                            int candidate = DepthOfFile(target) + 1;
                            if (candidate > deepest) deepest = candidate;
                        }
                    }
                }
            }
            finally
            {
                onPath.Remove(file);
            }

            depth[file] = deepest;
            return deepest;
        }

        foreach (InMemoryProject project in projects)
        {
            foreach (InMemoryFile file in project.FilesInternal) DepthOfFile(file);
        }
        return depth;
    }

    /// <summary>The recorded depth, or 0 for a file the walk did not reach.</summary>
    private static int DepthOf(Dictionary<InMemoryFile, int> depth, InMemoryFile file)
        => depth.TryGetValue(file, out int value) ? value : 0;

    /// <summary>
    /// How many times <see cref="ReparseUnresolved"/> may re-parse before giving
    /// up.
    /// </summary>
    /// <remarks>
    /// <b>Small on purpose.</b> A design's dependency chain is normally resolved
    /// in two passes (the first records what it could not find, the second - after
    /// every file is registered - finds it). Anything that survives four passes is
    /// a name that really is missing, and re-parsing it again would only burn
    /// time. The iteration stops early when a pass re-parses nothing.
    /// </remarks>
    private const int MaxUnresolvedPasses = 4;

    /// <summary>
    /// Walks one file's hierarchy down to the leaves.
    /// </summary>
    /// <remarks>
    /// A file that declares only packages / classes has no hierarchy, and its
    /// bodies are not needed to find the files a simulator compiles - so it is
    /// left at its index parse instead of being parsed for nothing.
    /// </remarks>
    private int WalkFileToLeaves(
        InMemoryFile file, System.Threading.CancellationToken cancellationToken,
        System.Collections.Concurrent.ConcurrentDictionary<string, byte>? descendedContent = null,
        WalkTiming? timing = null)
    {
        // <b>The file is always walked.</b> There used to be a whole-file skip
        // here (`IsInstanceTreeCurrent` = "this file was walked to its leaves for
        // this text"), which returned BEFORE descending.
        //
        // That is the wrong granularity. The decision belongs to the individual
        // ITEM, not to the file: a file that was walked before can still hold a
        // node whose own result is stale (an edit that changed what it exports, a
        // project parsed after the request, a node created afterwards). A
        // file-level skip could not see any of those - it only knew "I was here
        // before" - so it both hid work that was needed and, worse, stopped the
        // descent, leaving everything below that file unvisited.
        //
        // Skipping per item keeps the descent (see ParseInstanceItem, which
        // returns without parsing but lets the walk continue into the children).
        // Incremented from parallel file walks (see WalkAllHierarchiesToLeaves).
        System.Threading.Interlocked.Increment(ref _lastWalkFileCount);

        // The file's own bodies first: an index parse registered the block names
        // and skipped them, so there is nothing below to walk yet.
        file.EnsureBuiltForResolve();
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<IVerilogTreeNode> level =
            file.GetTreeNodeChildrenPublic(file.CreateTreeNode());

        int parsed = 0;
        foreach (IVerilogTreeNode child in level)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Only instances nest (same rule as the background walk): a header
            // and an imported package are leaves, so descending would parse
            // nothing.
            if (child.Kind is not (SystemVerilogCore.Tree.VerilogTreeNodeKind.ModuleInstance
                or SystemVerilogCore.Tree.VerilogTreeNodeKind.InterfaceInstance))
            {
                continue;
            }

            // yieldToForeground: false - this call IS the request the user is
            // waiting for, so there is no foreground to yield to.
            WalkBelow(file, child, cancellationToken, yieldToForeground: false,
                descendedContent: descendedContent, timing: timing);
            parsed++;
        }

        // The whole file is at its leaves for the current text, so a later pass
        // may skip it (see IsInstanceTreeCurrent). Only reached when no
        // cancellation was thrown, which is what makes the marker trustworthy.
        file.MarkInstanceTreeCurrent();
        return parsed;
    }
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
    /// How many times this project's file set or any of its files' text changed.
    /// </summary>
    /// <remarks>
    /// <b>The unit is the project because the project is the name-space unit.</b>
    /// An edit can change what another file in the SAME project resolves to (a
    /// module that was unfound, a parameter that changed a width), and cannot
    /// change another project's - so this is exactly the scope in which a
    /// recorded <see cref="InMemoryFile.IsInstanceTreeCurrent"/> marker goes
    /// stale.
    /// </remarks>
    private long _textChangeGeneration;

    /// <summary>The current value of <see cref="_textChangeGeneration"/>.</summary>
    internal long TextChangeGeneration =>
        System.Threading.Interlocked.Read(ref _textChangeGeneration);

    /// <summary>
    /// Expires every <see cref="InMemoryFile.IsInstanceTreeCurrent"/> marker in
    /// this project.
    /// </summary>
    /// <remarks>
    /// Called when something other than one file's own text changes what an
    /// instance tree resolves to: an edit to any file of the project, and a file
    /// entering or leaving it.
    /// </remarks>
    internal void InvalidateInstanceTrees()
    {
        System.Threading.Interlocked.Increment(ref _textChangeGeneration);
        // The whole-design walk's "already descended to the leaves" set is a
        // statement about ONE text, so it expires with the generation it was
        // computed for. Without this a re-walk after an edit would skip the very
        // subtree the user changed.
        _owner?.InvalidateCompletedWalks();
    }

    /// <summary>
    /// The parser settings this host presents (the plugin's, with the
    /// instance-item hook answered locally). Cached so the same instance is
    /// handed out: the parse compares nothing on identity, but the name spaces
    /// inside are the cross-file symbol tables.
    /// </summary>
    private SystemVerilogCore.Verilog.VerilogProjectSettings? parserSettings;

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
    ///
    /// <para>
    /// <b>It is also the name space's identity.</b> A name space belongs to
    /// exactly one project, and this is the name a file records
    /// (<see cref="SystemVerilogCore.Verilog.IVerilogNameSpaceFile.ProjectName"/>)
    /// so a later lookup knows which project a declaration came from. It is
    /// therefore derived from the ROOT, never from the id (which is the root
    /// path when the project was created for a folder).
    /// </para>
    /// </summary>
    internal string Name
    {
        get
        {
            if (WorkspaceRoots.Count == 0) return Id;
            string root = InMemorySystemVerilogCore.TrimRootPath(WorkspaceRoots[0]);
            string name = Path.GetFileName(root);
            return string.IsNullOrEmpty(name) ? Id : name;
        }
    }

    /// <summary>
    /// The <c>// @project &lt;name&gt;</c> key of this project.
    ///
    /// <para>
    /// The workspace folder's name, and nothing else: it is what a user types
    /// in the annotation, and it is what a file records
    /// (<see cref="SystemVerilogCore.Verilog.IVerilogNameSpaceFile.ProjectName"/>)
    /// so the declaring project can be found again.
    /// </para>
    ///
    /// <para>
    /// <b>Not the id.</b> The id is the workspace root path (projects are keyed
    /// by root so two open folders may share a name), and no annotation ever
    /// spells a root path. It is also empty for a project with no root, which
    /// has no name space to reference.
    /// </para>
    /// </summary>
    internal string ProjectKey => WorkspaceRoots.Count == 0 ? string.Empty : Name;

    /// <summary>
    /// True when this project's name space covers <paramref name="rootPath"/>,
    /// i.e. the files below it are registered here and nowhere else.
    /// </summary>
    /// <remarks>
    /// The comparison ignores a trailing separator and case, so the two
    /// spellings a client and the directory scan produce for the same folder
    /// are one root (on a case-sensitive file system the roots still have to
    /// match exactly, which is why the comparison is only case-insensitive
    /// where the platform is).
    /// </remarks>
    internal bool OwnsRoot(string? rootPath)
    {
        if (string.IsNullOrEmpty(rootPath)) return false;

        string normalized = InMemorySystemVerilogCore.TrimRootPath(rootPath);
        StringComparison comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (string root in WorkspaceRoots)
        {
            if (string.Equals(
                    InMemorySystemVerilogCore.TrimRootPath(root), normalized, comparison))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The workspace root that actually contains <paramref name="absolutePath"/>,
    /// or null when it is under none of them.
    /// </summary>
    /// <remarks>
    /// <b>Nearest wins.</b> A project may own nested roots (a folder added
    /// inside another), and a file belongs to the innermost one - that is the
    /// root its relative path is expressed against, and therefore the one an
    /// <c>include</c> has to be resolved within.
    /// </remarks>
    internal string? GetOwningRoot(string? absolutePath)
    {
        if (string.IsNullOrEmpty(absolutePath)) return null;

        string? best = null;
        int bestLength = -1;
        foreach (string root in WorkspaceRoots)
        {
            string trimmed = InMemorySystemVerilogCore.TrimRootPath(root);
            if (!IsUnderRoot(absolutePath, trimmed)) continue;
            if (trimmed.Length > bestLength)
            {
                best = trimmed;
                bestLength = trimmed.Length;
            }
        }
        return best;
    }

    // ---- SystemVerilogCore.Projects.IVerilogProject -------------------

    string SystemVerilogCore.Projects.IVerilogProject.Name => Name;

    /// <summary>
    /// This project's parser settings: the UI-free
    /// <see cref="SystemVerilogCore.Verilog.VerilogProjectSettings"/>, one per
    /// workspace folder. That is the language-server equivalent of the editor's
    /// per-project property, and it is the same type the editor delegates to, so
    /// both hosts parse with one implementation.
    /// </summary>
    SystemVerilogCore.Verilog.VerilogProjectSettings?
        SystemVerilogCore.Projects.IVerilogProject.Settings
    {
        get
        {
            if (parserSettings != null) return parserSettings;

            SystemVerilogCore.Verilog.VerilogProjectSettings created =
                new SystemVerilogCore.Verilog.VerilogProjectSettings
                {
                    // The id is the settings' section key in .setup.yaml, so it must be
                    // the same for every workspace: a file written for one checkout has
                    // to load in the next. It is NOT the project name (that is a folder
                    // name, which differs per checkout).
                    ID = "Verilog",
                    // The rule scan resolves .rule.yaml paths against the workspace
                    // root and keys them by project-relative path.
                    RootPathProvider = () => WorkspaceRoots.Count == 0 ? null : WorkspaceRoots[0],
                    RelativePathProvider = path => GetProjectRelativePath(path) ?? path,
                };

            // <b>The host's hook runs BEFORE the object is published.</b> The
            // tables it writes (system task parsers, annotation delimiters) are
            // read while parsing, so writing them afterwards would race the first
            // parse - and the settings getter is the one place that runs once per
            // project, before anything has parsed with it.
            //
            // A throwing hook must not take the project down: a settings mistake
            // in a wrapper would otherwise leave the whole workspace unparseable,
            // with the reason only in the log.
            _owner?.ConfigureProjectSettings?.Invoke(
                created,
                new SystemVerilogCore.Data.ProjectSettingsContext
                {
                    ProjectId = Id,
                    ProjectName = ProjectKey,
                    WorkspaceRoots = new List<string>(WorkspaceRoots),
                });

            parserSettings = created;
            return parserSettings;
        }
    }

    /// <summary>
    /// Resolves another workspace folder by name, for
    /// <c>// @project &lt;name&gt;</c>.
    ///
    /// <para>
    /// <b>This is the only way a declaration of another workspace becomes
    /// visible.</b> Each workspace folder is its own project with its own name
    /// spaces, so a module defined in another folder is NOT found by the local
    /// <c>DefinitionNameSpace</c> - the instantiation has to say
    /// <c>// @project &lt;folder name&gt;</c>, and that name arrives here.
    /// </para>
    ///
    /// <para>
    /// A name that resolves to this very project answers null: the annotation
    /// then changes nothing, which is what the caller expects (it falls back to
    /// the local project). Answering with this project would make every
    /// reference look like a cross-project one and record a bogus
    /// <c>SourceProjectName</c>.
    /// </para>
    /// </summary>
    SystemVerilogCore.Projects.IVerilogProject?
        SystemVerilogCore.Projects.IVerilogProject.ResolveProject(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;

        // Naming THIS project is not a cross-project reference: the local name
        // spaces already answer, and answering with the project itself would
        // make every ordinary instantiation look like a cross-workspace one.
        // Compared by name first because two open folders may share a name and
        // the lookup below would then return whichever comes first.
        if (string.Equals(Name, name, StringComparison.OrdinalIgnoreCase)) return null;
        if (string.Equals(Id, name, StringComparison.Ordinal)) return null;

        InMemoryProject? resolved = _owner?.FindProjectByName(name);
        if (resolved == null) return null;
        if (ReferenceEquals(resolved, this)) return null;
        return resolved;
    }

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
    SystemVerilogCore.Data.VerilogIncludeFileFactory?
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

        // <b>Search only the root the INCLUDING file lives under.</b> A project
        // can own several workspace roots (a multi-root workspace adds folders
        // to one project), and a project-relative path is only unique WITHIN a
        // root: "defs.vh" means "the defs.vh beside this file's root", not "any
        // defs.vh in any folder this project owns". Resolving across roots let a
        // file in folder B `include "defs.vh"` and silently pick up folder A's
        // defs.vh - a cross-project reference through a directive that has no
        // way to spell one.
        //
        // The root is the one that actually contains the including file, which is
        // what makes the answer independent of the order WorkspaceRoots happens
        // to be in.
        string? includingPath = _currentIncludeRoot;
        foreach (InMemoryFile file in _files.Values)
        {
            if (!IsUnderRoot(file.AbsolutePath, includingPath)) continue;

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
    /// The root the file currently being parsed lives under, or null when there
    /// is no parse in progress.
    /// </summary>
    /// <remarks>
    /// Set by <see cref="InMemoryFile.BuildSymbols"/> around the parse so include
    /// resolution can stay inside that root. An async-local because several files
    /// parse concurrently and the value is per parse, not per project.
    /// </remarks>
    private static readonly System.Threading.AsyncLocal<string?> _includeRoot =
        new();

    /// <summary>The root of the parse running on this context, or null.</summary>
    private string? _currentIncludeRoot => _includeRoot.Value;

    /// <summary>Marks the root <paramref name="rootPath"/> for the duration of a parse.</summary>
    internal static IDisposable BeginIncludeRoot(string? rootPath)
    {
        string? previous = _includeRoot.Value;
        _includeRoot.Value = rootPath;
        return new IncludeRootScope(previous);
    }

    private sealed class IncludeRootScope : IDisposable
    {
        private readonly string? _previous;
        public IncludeRootScope(string? previous) => _previous = previous;
        public void Dispose() => _includeRoot.Value = _previous;
    }

    /// <summary>
    /// True when <paramref name="absolutePath"/> is inside <paramref name="rootPath"/>.
    /// </summary>
    /// <remarks>
    /// A null root answers true: with no parse in progress there is nothing to
    /// narrow against, and refusing every include would be worse than the
    /// cross-root match this guard exists to prevent.
    /// </remarks>
    private static bool IsUnderRoot(string? absolutePath, string? rootPath)
    {
        if (string.IsNullOrEmpty(rootPath)) return true;
        if (string.IsNullOrEmpty(absolutePath)) return false;

        string normalizedRoot =
            InMemorySystemVerilogCore.TrimRootPath(rootPath)
            + Path.DirectorySeparatorChar;
        return absolutePath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The root of this project's item tree.
    /// </summary>
    /// <remarks>
    /// The project IS the tree root (<see cref="SystemVerilogCore.Data.VerilogItemProject"/>),
    /// and every file is a node of it, so the include walk reads this project's
    /// own <c>FindByRelativePath</c> / <c>FindByName</c>. A separate adapter
    /// (<c>InMemoryItemTree</c>) used to re-implement those two lookups over the
    /// file table; it was a second implementation of the same thing and is gone.
    /// </remarks>
    SystemVerilogCore.Data.VerilogItemProject
        SystemVerilogCore.Projects.IVerilogProject.Items =>
            this;

    /// <summary>
    /// Absolute workspace root folders (reported by the client at initialize).
    /// Used to render workspace-relative paths in the hierarchy tree.
    /// </summary>
    internal List<string> WorkspaceRoots { get; } = new();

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

    /// <summary>Guards <see cref="ItemTree"/> while files are added or removed.</summary>
    private readonly object _itemTreeLock = new();

    /// <summary>
    /// Points the shared plugin project at the workspace root, so that the
    /// plugin's path helpers (<c>GetAbsolutePath</c> / <c>GetRelativePath</c>,
    /// used by the hierarchy file operations and by SimulationSetup) resolve
    /// against the real workspace instead of the placeholder root the stub was
    /// created with (the workspace root is only known after <c>initialize</c>).
    /// </summary>
    /// <remarks>
    /// A root is also where the settings file (<c>.setup.yaml</c>) lives, so the
    /// first root to be set is what the settings are read from. Later roots are
    /// only recorded: a second workspace folder does not overwrite the settings
    /// of the first.
    /// </remarks>
    internal void SetPluginRootPath(string rootPath)
    {
        if (string.IsNullOrEmpty(rootPath)) return;

        // The settings resolve .rule.yaml paths against the workspace root, so a
        // root change invalidates the scan (and the item tree is rebuilt by the
        // caller).
        if (!WorkspaceRoots.Contains(rootPath)) WorkspaceRoots.Add(rootPath);

        // The item tree's own root, so GetAbsolutePath / GetProjectRelativePath
        // resolve against the real folder. Without it the inherited RootPath stays
        // empty and a caller that needs the project's directory (the simulation
        // setup's per-project section) has nothing to show.
        if (string.IsNullOrEmpty(RootPath)) RootPath = rootPath;

        // The settings file is read once, from the first root that becomes known.
        // A flag rather than a WorkspaceRoots check: the caller adds the root
        // before calling this, so the list is never empty here.
        if (_setupLoaded) return;
        _setupLoaded = true;

        // The project's settings are the UI-free VerilogProjectSettings; read the
        // workspace's .setup.yaml into them now that the root is known. A
        // malformed file is reported and ignored (the defaults stay), never fatal.
        SystemVerilogCore.Verilog.VerilogProjectSettings? settings =
            ((SystemVerilogCore.Projects.IVerilogProject)this).Settings
                as SystemVerilogCore.Verilog.VerilogProjectSettings;
        if (settings == null) return;

        settings.LoadSetupFile(rootPath, out string? errorMessage);
        if (errorMessage != null)
        {
            // The parser's log sink is null in this host; report on stderr, which
            // the extension shows in its output channel.
            Console.Error.WriteLine(
                $"setup: {SystemVerilogCore.Verilog.VerilogProjectSettings.SetupFileName}: {errorMessage}");
        }
    }

    /// <summary>
    /// True once <c>.setup.yaml</c> was looked for, so a later root does not
    /// overwrite the settings read from the first one.
    /// </summary>
    private bool _setupLoaded;

    /// <summary>
    /// Re-reads <c>.setup.yaml</c> from this project's root.
    /// </summary>
    /// <remarks>
    /// Used when the file changes on disk: the settings decide severities and the
    /// system task / function tables, so a parse made with the old values is
    /// stale. The caller re-parses what it needs to.
    /// </remarks>
    internal void ReloadSetupFile()
    {
        SystemVerilogCore.Verilog.VerilogProjectSettings? settings =
            ((SystemVerilogCore.Projects.IVerilogProject)this).Settings
                as SystemVerilogCore.Verilog.VerilogProjectSettings;
        if (settings == null) return;

        string? root = WorkspaceRoots.Count == 0 ? null : WorkspaceRoots[0];
        if (string.IsNullOrEmpty(root)) return;

        settings.LoadSetupFile(root, out string? errorMessage);
        if (errorMessage != null)
        {
            Console.Error.WriteLine(
                $"setup: {SystemVerilogCore.Verilog.VerilogProjectSettings.SetupFileName}: {errorMessage}");
        }
    }

    /// <summary>
    /// The core that owns this project, used to forward data-layer change
    /// notifications to the LSP host. Null when a project is built standalone
    /// (tests), in which case notifications are simply dropped.
    /// </summary>
    private readonly InMemorySystemVerilogCore? _owner;

    /// <summary>
    /// The core that owns this project, or null for a standalone project.
    /// </summary>
    /// <remarks>
    /// Needed to reach a file that lives in ANOTHER project: a
    /// <c>// @project &lt;name&gt;</c> instance is addressed by the
    /// instantiating file's URI, and that file belongs to the other project.
    /// </remarks>
    internal InMemorySystemVerilogCore? Core => _owner;

    public InMemoryProject(string id) : this(id, null) { }

    public InMemoryProject(string id, InMemorySystemVerilogCore? owner)
    {
        Id = id;
        _owner = owner;

        // No plugin registration: the parser settings are the UI-free
        // VerilogProjectSettings (see IVerilogProject.Settings), which needs no
        // file types and no plugin ProjectProperty.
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
            // Keep the item tree entry in sync exactly like the create path
            // does: it carries the text the tree's consumers read and drops the
            // per-instance parse cache so an expand re-parses the new text.
            RegisterItemTreeEntry(existing);
            return existing;
        }

        // A file ARRIVING changes what other files' instantiations resolve to
        // (a module that was "unfound" may now exist), so the recorded
        // "tree is current" markers are stale even though no text changed.
        InvalidateInstanceTrees();

        InMemoryFile file = new(id, absolutePath, isSystemVerilog, text, version);
        file.ProjectOwner = this;
        _files[id] = file;
        // keep the item tree in sync: `include resolution goes through it
        // (see RegisterItemTreeEntry)
        RegisterItemTreeEntry(file);
        return file;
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
    /// Registers (or refreshes) the item tree entry for <paramref name="file"/>.
    ///
    /// <para>
    /// <c>WordScanner.parseInclude</c> resolves an include target through the
    /// project's item tree, and the parser's <c>IVerilogItemTree</c> /
    /// the include factory walk the same structure. The tree is this project's
    /// own (<see cref="ItemTree"/>), keyed by the workspace-relative path with
    /// '/' separators (the form <c>parseInclude</c> compares against after
    /// normalising backslashes). <c>Item.GetItem</c> accepts both separators,
    /// so the lookup works on Windows and Linux alike.
    /// </para>
    /// </summary>
    internal void RegisterItemTreeEntry(InMemoryFile file)
    {
        string? relativePath = GetProjectRelativePath(file.AbsolutePath);
        if (string.IsNullOrEmpty(relativePath)) return;

        lock (_itemTreeLock)
        {
            // The file IS a node of the UI-free tree (InMemoryFile derives from
            // VerilogItem), so the hierarchy, the include factory and the
            // parser's item-tree contract all walk the same structure.
            PlaceInItemTree(file, relativePath);
        }

        // <b>This does NOT drop the instance parse cache any more.</b> It used
        // to, which made the invalidation as coarse as possible: this method runs
        // for EVERY file on every rescan (RebuildItemTree), so a single watched-
        // file notification threw away the whole project's parameter-overridden
        // parses - including the ones whose text had not changed. That is the
        // opposite of "invalidate accurately", and it also meant the cache could
        // never be observed as surviving an unrelated change.
        //
        // What actually expires an entry is its generation stamp: a file's text
        // change and a file entering / leaving the project both bump the
        // project's TextChangeGeneration, and GetInstancedParsedDocument drops
        // anything older than that (see InstanceParseEntry). So the cache is
        // invalidated by the change itself, exactly once, for everything the
        // change can affect - and untouched otherwise.
    }

    /// <summary>
    /// Re-registers every known file after the workspace roots changed (a root
    /// inferred from an opened file, or a folder added to the workspace). The
    /// relative path of a file depends on the root, so entries registered before
    /// the root was known must be re-keyed.
    /// </summary>
    internal void RebuildItemTree()
    {
        lock (_itemTreeLock)
        {
            foreach (InMemoryFile file in _files.Values)
            {
                RegisterItemTreeEntry(file);
            }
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
    private void PlaceInItemTree(InMemoryFile file, string relativePath)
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

    public void RemoveFile(string id)
    {
        if (_files.TryRemove(id, out InMemoryFile? removed))
        {
            RemoveItemTreeEntry(removed);
            // A file leaving the project changes what other files' modules
            // resolve to, so every recorded "this file's tree is current" marker
            // is stale even though no text changed.
            InvalidateInstanceTrees();
        }
    }

    /// <summary>
    /// Drops the item tree entry of a file that left the project, so a later
    /// <c>`include</c> does not resolve to a stale item.
    /// </summary>
    private void RemoveItemTreeEntry(InMemoryFile file)
    {
        lock (_itemTreeLock)
        {
            file.Parent?.Items.TryRemove(file.Name);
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

        // The parser already decided which declaration this site belongs to, so
        // the answer is "that declaration, plus the sites linked to it" - not a
        // project-wide name match, which conflates same-named signals in
        // different scopes and misses nothing only by accident.
        ISystemVerilogNamedElement? decl = at.ResolveDeclaration();

        // Unresolved (the parser could not bind the name): fall back to the
        // same-name elements in this file, which is all that can be said.
        if (decl == null)
        {
            return _FindSameNameInFile(mem, at.Name);
        }

        if (decl is not InMemoryElement declaration) return System.Array.Empty<ISystemVerilogNamedElement>();

        string name = declaration.Name;
        List<ISystemVerilogNamedElement> result = new();
        var seen = new HashSet<(string, int, int)>();

        // the declaration first
        if (declaration.DefinitionRange is { } dr && declaration.File is InMemoryFile df)
        {
            result.Add(new InMemoryElement(declaration.Name, declaration.Kind, dr, df, null));
            seen.Add((df.Id, dr.StartIndex, dr.EndIndex));
        }

        // every site linked to it, across the project
        foreach (InMemoryFile f in _files.Values)
        {
            foreach (InMemoryElement e in f.GetElementsByName(name))
            {
                if (!ReferenceEquals(e.Declaration, declaration)) continue;
                if (e.DefinitionRange is { } r && seen.Add((f.Id, r.StartIndex, r.EndIndex)))
                {
                    result.Add(new InMemoryElement(e.Name, e.Kind, r, f, null));
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Every same-name element in <paramref name="file"/>. Only used when the
    /// parser could not resolve a reference: with no declaration to link to,
    /// this is the whole answer.
    /// </summary>
    private static IReadOnlyList<ISystemVerilogNamedElement> _FindSameNameInFile(
        InMemoryFile file, string name)
    {
        List<ISystemVerilogNamedElement> result = new();
        foreach (InMemoryElement e in file.GetElementsByName(name)) result.Add(e);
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
    // The parser-facing identity view: a parse records which file a diagnostic
    // came from, and the buffer has to answer that.
    SystemVerilogCore.Documents.IVerilogDocumentFile,
    // The parser-facing source file. The parse only needs the contract, so the
    // host presents itself as one instead of making every caller fetch the
    // plugin's VerilogFile (which is what kept six parse / provider call sites
    // naming the editor assembly).
    SystemVerilogCore.Documents.IVerilogSourceFile,
    // What the project's name spaces need from a file: the declaration lookup
    // that resolves a name to its element. Without this the parse could not
    // register its building blocks (RegisterNameSpace.Register silently skips a
    // file that does not implement it), so the parse had to be handed the
    // plugin's VerilogFile. Implementing it here lets the parse take the
    // contract.
    SystemVerilogCore.Verilog.IVerilogNameSpaceFile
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
    public object? FindInstanceItem(string name)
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

            // <b>The children are built WITHOUT taking the hierarchy lock.</b>
            //
            // This method runs from the PARSER (`BuildSymbols`), which already
            // holds this file's `_buildLock`. The normal listing path takes the
            // process-wide `_hierarchyUpdateSemaphore` and then reaches back into
            // `_buildLock` (a listing parses instances), so taking the semaphore
            // from here would complete a cycle:
            //
            //   listing : semaphore -> ParseInstanceItem -> _buildLock
            //   parser  : _buildLock -> FindInstanceItem   -> semaphore
            //
            // Two threads doing that at once is an ABBA deadlock - the reported
            // "Simulation Setup runs and never returns" (its row walks the whole
            // design on the request thread, so it is the caller that parks).
            //
            // The fix is to run the SAME builder without the semaphore. It is
            // safe here for a reason the listing path does not have: this thread
            // already holds `_buildLock` for this file, so no other thread can be
            // rebuilding its symbol tables while the builder reads them. The
            // semaphore exists to serialise CONCURRENT listings, and there is no
            // concurrent listing on this thread.
            foreach (IVerilogTreeNode child in GetTreeNodeChildrenNoLock(CreateTreeNode()))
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

    public void RegisterInstanceItem(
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

    /// <summary>
    /// The project's NAME (the workspace folder's name), which is the key
    /// <c>// @project &lt;name&gt;</c> resolves by.
    /// </summary>
    /// <remarks>
    /// Not the project id: the id is the workspace root path (the project is
    /// keyed by root so two folders may share a name), and a file reference
    /// records this value so a later lookup can find the declaring project
    /// again. Handing out the path made every cross-project reference
    /// unresolvable, because no annotation ever spells a root path.
    /// </remarks>
    string SystemVerilogCore.Verilog.IVerilogNameSpaceFile.ProjectName =>
        ProjectOwner?.ProjectKey ?? "";

    string SystemVerilogCore.Verilog.IVerilogNameSpaceFile.FileRelativePath =>
        ProjectOwner?.GetProjectRelativePath(AbsolutePath) ?? Id;

    SystemVerilogCore.Parsing.IParsedDocument?
        SystemVerilogCore.Verilog.IVerilogNameSpaceFile.ParsedResult => ParsedDocument;

    // ---- SystemVerilogCore.Documents.IVerilogSourceFileParseCache ----------
    // Kept here, not forwarded: the buffer and the parse result are this host's
    // own state now (the tree is the project's), so the parse result belongs on
    // this object - which is the file the engine was handed.

    public void SetVerilogParsedResult(
        SystemVerilogCore.Parsing.IParsedDocument parsedDocument)
    {
        _parsedDocument = parsedDocument as SystemVerilogCore.Verilog.ParsedDocument;
    }

    /// <summary>
    /// Instance parse results, keyed by
    /// <c>ParsedDocument.KeyGenerator</c> (module name + parameter overrides).
    ///
    /// <para>
    /// Held here because the engine records the result on the file it parsed
    /// with, and that file is this object. The readers - the port check that
    /// resolves an instantiated module, and the hierarchy - ask this file for the
    /// key. Guarded because a parse records from the parse thread while the
    /// hierarchy / menu requests read from the message loop.
    /// </para>
    /// </summary>
    private readonly Dictionary<string, InstanceParseEntry>
        instanceParsedDocuments = new(StringComparer.Ordinal);

    /// <summary>
    /// One cached parameter-overridden parse, stamped with the project
    /// generation it was produced at.
    /// </summary>
    /// <remarks>
    /// <b>The generation is what makes the entry expire.</b> The key is
    /// (project, path, module, overrides) and deliberately contains no text, so
    /// on its own it cannot tell that a DEPENDENCY changed: an instance parse of
    /// module <c>M</c> resolves packages, includes and other modules through the
    /// project's name spaces, and an edit to any file of the project can change
    /// what those resolve to. Comparing the source's own text (which
    /// <c>IsInstanceParseFresh</c> does) only covers the declaring file, so
    /// without this stamp a dependency change left the old tree in place -
    /// exactly the "adding a file did not change the hierarchy" report.
    /// </remarks>
    private sealed class InstanceParseEntry
    {
        public required SystemVerilogCore.Parsing.IParsedDocument Document;

        /// <summary>The project's <c>TextChangeGeneration</c> when this was parsed.</summary>
        public required long Generation;
    }

    public void RegisterInstanceParsedDocument(
        string instanceKey, SystemVerilogCore.Parsing.IParsedDocument parsedDocument)
    {
        if (string.IsNullOrEmpty(instanceKey) || parsedDocument == null) return;
        lock (instanceParsedDocuments)
        {
            instanceParsedDocuments[instanceKey] = new InstanceParseEntry
            {
                Document = parsedDocument,
                Generation = ResolutionGeneration,
            };
        }
        // Only a real parse reaches here (a cache hit returns before it), so
        // this is the count of instance parses that actually ran. For tests.
        System.Threading.Interlocked.Increment(ref _instanceParseCount);
    }

    /// <summary>
    /// The project generation an instance parse has to match to be reusable, or
    /// -1 when the file is not attached to a project (an untitled buffer).
    /// </summary>
    /// <remarks>
    /// The SAME generation that expires the walk's "this tree is current"
    /// markers, because both answer the same question: "has anything in this
    /// name space changed since?". The project is the unit for the reason
    /// documented on <c>InMemoryProject._textChangeGeneration</c> - it is the
    /// name-space boundary, so it is exactly the scope inside which a change can
    /// alter a resolution.
    /// </remarks>
    private long ResolutionGeneration => ProjectOwner?.TextChangeGeneration ?? -1;

    /// <summary>How many instance parses this file actually ran (for tests).</summary>
    internal int InstanceParseCount => System.Threading.Volatile.Read(ref _instanceParseCount);
    private int _instanceParseCount;

    public void ClearInstanceParsedDocuments()
    {
        lock (instanceParsedDocuments)
        {
            instanceParsedDocuments.Clear();
        }
    }

    /// <summary>
    /// How many parameter-overridden parse results this file can still SERVE
    /// (for tests).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Live entries, not rows.</b> Expiry is lazy - an entry from an older
    /// project generation is dropped when it is next READ (see
    /// <c>GetInstancedParsedDocument</c>) - so counting the table's rows would
    /// report a stale entry as if it were still usable. This counts what a
    /// reader would actually get.
    /// </para>
    /// <para>
    /// <b>Why a count and not a key lookup.</b> Rebuilding the key in a test
    /// would mean reproducing the override expressions exactly (the key embeds
    /// their constant value string), and getting that subtly wrong asserts
    /// against an entry nobody registers. The count answers the same question
    /// without duplicating the key format.
    /// </para>
    /// </remarks>
    internal int LiveInstanceParsedDocumentCountForTest
    {
        get
        {
            long generation = ResolutionGeneration;
            lock (instanceParsedDocuments)
            {
                int live = 0;
                foreach (InstanceParseEntry entry in instanceParsedDocuments.Values)
                {
                    if (entry.Generation == generation) live++;
                }
                return live;
            }
        }
    }

    /// <summary>
    /// The instance's own parse result, from this host's own table.
    /// </summary>
    /// <remarks>
    /// Answered here rather than from the plugin file: the engine records the
    /// result on the file it parsed with, which is this object, so this is where
    /// the readers (the port check that resolves an instantiated module, the
    /// hierarchy) look it up.
    /// </remarks>
    SystemVerilogCore.Parsing.IParsedDocument?
        SystemVerilogCore.Documents.IVerilogSourceFile.GetInstancedParsedDocument(string instanceKey)
    {
        if (string.IsNullOrEmpty(instanceKey)) return null;
        long generation = ResolutionGeneration;
        lock (instanceParsedDocuments)
        {
            if (!instanceParsedDocuments.TryGetValue(instanceKey, out InstanceParseEntry? entry))
            {
                return null;
            }

            // <b>An entry from an older generation is a MISS, not a stale hit.</b>
            // The key cannot see a dependency change (it holds no text), so this
            // is the only thing that expires an instance parse when ANOTHER file
            // of the project changed. Returning it would keep serving the
            // hierarchy that was built before the dependency arrived - the
            // reported "adding a file did not change the tree".
            //
            // Dropped rather than merely skipped: leaving it would make the table
            // grow with entries no reader can ever use.
            if (entry.Generation != generation)
            {
                instanceParsedDocuments.Remove(instanceKey);
                return null;
            }
            return entry.Document;
        }
    }

    SystemVerilogCore.Parsing.IParsedDocument?
        SystemVerilogCore.Documents.IVerilogSourceFile.VerilogParsedResult => _parsedDocument;

    SystemVerilogCore.Documents.IVerilogTextDocument?
        SystemVerilogCore.Documents.IVerilogSourceFile.VerilogTextDocument => _codeDocument;

    ulong SystemVerilogCore.Documents.IVerilogSourceFile.VerilogTextDocumentVersion =>
        _codeDocument.Version;

    /// <summary>
    /// This project's parser settings, from the project rather than from a
    /// plugin-side file.
    /// </summary>
    /// <remarks>
    /// The project already answers <c>IVerilogProject.Settings</c> (the wrapped
    /// settings over its own name spaces), so a file does not need to reach
    /// through a plugin file to get the same object.
    /// </remarks>
    /// <summary>
    /// This project's parser settings, from the project rather than from a
    /// plugin-side file.
    /// </summary>
    /// <remarks>
    /// The project answers <c>IVerilogProject.Settings</c> through an EXPLICIT
    /// interface implementation, so the cast is required: reaching the property
    /// through the concrete type binds to the base class's auto-property, which
    /// nothing sets (null), and every consumer then reported "the project has no
    /// Verilog property".
    /// </remarks>
    SystemVerilogCore.Verilog.VerilogProjectSettings?
        SystemVerilogCore.Documents.IVerilogSourceFile.ProjectSettings =>
        (ProjectOwner as SystemVerilogCore.Projects.IVerilogProject)?.Settings;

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
        ProjectOwner;

    string SystemVerilogCore.Documents.IVerilogSourceFile.Id => Id;

    /// <summary>
    /// Project-relative path, taken from the plugin-side file rather than
    /// derived here.
    ///
    /// <para>
    /// This value is part of the instance parse-cache key
    /// (<c>ParsedDocument.KeyGenerator</c>). The reader builds that key from the
    /// instance wrapper, whose path is the item's <c>RelativePath</c>; if
    /// this host derived the path independently the two keys could differ (a
    /// file outside the workspace root falls back to the document URI) and the
    /// parameter-overridden result would never be found - the instance click
    /// then showed the declared parameter values.
    /// </para>
    /// </summary>
    string SystemVerilogCore.Documents.IVerilogSourceFile.FileRelativePath =>
        ProjectOwner?.GetProjectRelativePath(AbsolutePath) ?? Id;

    bool SystemVerilogCore.Documents.IVerilogSourceFile.IsSystemVerilog => IsSystemVerilog;

    /// <summary>
    /// No children: the language server derives the hierarchy from the parse
    /// results on demand rather than storing a mutable item tree.
    /// </summary>
    /// <summary>
    /// This file's children in the project's item tree.
    /// </summary>
    /// <remarks>
    /// Not null any more: the tree is SystemVerilogCore's (<c>VerilogItem.Items</c>,
    /// inherited), and the parser records a parsed instance there directly.
    /// Returning null used to be right when this host had no tree; now it would
    /// silently drop that record.
    /// </remarks>


    /// <summary>
    /// Replaces this file's buffer with one holding <paramref name="text"/>, so a
    /// partial parse reads the text that was handed over rather than the text
    /// this host happens to hold.
    /// </summary>
    void SystemVerilogCore.Documents.IVerilogSourceFile.PrepareVerilogTextDocument(string text)
    {
        // Refill the buffer only when the text differs. SetText also DISCARDS the
        // parse result (a different text invalidates it), so calling it during a
        // parse - which is exactly when this runs - would throw away the result
        // being produced: the include inside the module body then failed to
        // resolve and every later query saw a file with no parse.
        if (_codeDocument.GetText() != text)
        {
            _codeDocument = new SystemVerilogCore.Documents.EditableTextDocument(text, _codeDocument.Version, this);
            _document = null;
            _cachedTokens = null;
        }
    }

    /// <summary>
    /// A parser over this file, as the contract asks for it.
    /// </summary>
    /// <remarks>
    /// Built here rather than forwarded: the parser only needs the source-file
    /// contract and a document, both of which this object has, so a host that
    /// owns its buffer can drive the parse itself.
    /// </remarks>
    SystemVerilogCore.Parsing.IVerilogDocumentParser?
        SystemVerilogCore.Documents.IVerilogSourceFile.CreateVerilogDocumentParser(
            SystemVerilogCore.Parsing.VerilogParseMode parseMode,
            System.Threading.CancellationToken? token) =>
        new SystemVerilogCore.Parsing.VerilogParser(this, _codeDocument, parseMode);

    /// <summary>
    /// A parser over this file AS one instance of
    /// <paramref name="moduleName"/>, with the instantiation's overrides.
    /// </summary>
    /// <remarks>
    /// Same reason as the plain factory: this host owns the buffer, so it can
    /// drive the parse itself. The instance form is what makes the hierarchy
    /// report the widths the instantiation actually produces.
    /// </remarks>
    SystemVerilogCore.Parsing.IVerilogDocumentParser?
        SystemVerilogCore.Documents.IVerilogSourceFile.CreateVerilogInstanceDocumentParser(
            string moduleName,
            System.Collections.Generic.Dictionary<string, SystemVerilogCore.Verilog.Expressions.Expression>? parameterOverrides,
            SystemVerilogCore.Parsing.VerilogParseMode parseMode,
            System.Threading.CancellationToken? token)
    {
        if (string.IsNullOrEmpty(moduleName)) return null;
        return new SystemVerilogCore.Parsing.VerilogParser(
            this,
            _codeDocument,
            moduleName,
            parameterOverrides ?? new System.Collections.Generic.Dictionary<string, SystemVerilogCore.Verilog.Expressions.Expression>(),
            parseMode);
    }

    /// <summary>
    /// Takes the parse result a parser produced, the way the editor's
    /// <c>TextFile</c> does when it accepts one.
    /// </summary>
    System.Threading.Tasks.Task
        SystemVerilogCore.Documents.IVerilogSourceFile.AcceptVerilogParsedDocumentAsync(
            SystemVerilogCore.Parsing.IVerilogDocumentParser parser)
    {
        if (parser?.ParsedDocument is SystemVerilogCore.Verilog.ParsedDocument parsed)
        {
            _parsedDocument = parsed;
        }
        return System.Threading.Tasks.Task.CompletedTask;
    }

    string SystemVerilogCore.Documents.IVerilogDocumentFile.Id => Id;
    string SystemVerilogCore.Documents.IVerilogDocumentFile.RelativePath =>
        ProjectOwner?.GetProjectRelativePath(AbsolutePath) ?? Id;
    string SystemVerilogCore.Documents.IVerilogDocumentFile.Name =>
        System.IO.Path.GetFileName(AbsolutePath ?? Id) ?? Id;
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

    /// <summary>
    /// True when <see cref="_parsedDocument"/> came from an index parse
    /// (<see cref="SystemVerilogCore.Parsing.VerilogParseMode.LoadParse"/>):
    /// the building blocks are known but their bodies were skipped.
    ///
    /// <para>
    /// The hierarchy view's first load only needs names, so it parses in that
    /// mode. Everything that resolves an INSTANCE (cross-file port checks, the
    /// instance tree, the simulation setup) needs the bodies, and asks for a
    /// full parse instead; this flag is how those two states are told apart
    /// without a second parse result slot.
    /// </para>
    /// </summary>
    private volatile bool _indexOnly;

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
        _codeDocument = new SystemVerilogCore.Documents.EditableTextDocument(text, version, this);
    }

    /// <summary>
    /// The file whose build the CURRENT execution context is inside, or null
    /// outside a build.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>What this prevents.</b> A parse resolves cross-file names through the
    /// project name spaces, and a name-space lookup reads the declaring file's
    /// <see cref="ParsedDocument"/> - a getter that BUILDS that file. So parsing
    /// file A can start a build of file B, which can start a build of A again.
    /// While that is merely wasteful in a sequential pass, in a parallel one it
    /// deadlocks: A holds A's <c>_buildLock</c> and waits for B's, B holds B's
    /// and waits for A's - an ABBA deadlock. It needs only TWO files that
    /// instantiate each other, and it triggers as soon as the index pass has
    /// registered every name (before that the lookups simply miss).
    /// </para>
    /// <para>
    /// <b>How it is prevented without giving up the lazy build.</b> While a file
    /// is building, a lookup that would have to build a DIFFERENT file answers
    /// from whatever that file currently holds instead of building it. Only the
    /// NESTED case changes; a lookup outside a build (hover, completion,
    /// definition, an expand) still parses the declaring file exactly as before.
    /// </para>
    /// <para>
    /// <b>The guard applies only to a parallel pass</b>
    /// (<see cref="BeginParallelPass"/>). A foreground expand legitimately needs
    /// the nested build: listing <c>top</c>'s children means resolving
    /// <c>mid</c>, and if <c>mid</c> had not been parsed yet the level would
    /// come out empty (that is what
    /// <c>WorkspaceHierarchyTests.ExpandBeforeBackgroundParseFinishes_ShowsInstances</c>
    /// pins). A deadlock, on the other hand, needs BOTH sides to be nested
    /// builders - i.e. two workers of the same pass - so limiting the guard to
    /// the pass removes the deadlock and keeps the lazy behaviour everywhere
    /// else.
    /// </para>
    /// <para>
    /// <b>Why an async-local and not a field.</b> Same reason as
    /// <see cref="_walkToken"/>: builds run concurrently on several threads, and
    /// a plain field would make every other thread look like it is inside this
    /// build. An async-local is per logical execution context, so exactly the
    /// chain "this parse and the parses it caused" sees it.
    /// </para>
    /// <para>
    /// <b>What it costs.</b> Inside a parallel pass, a file that refers to a
    /// module declared in a file that had not been built yet reports "unfound
    /// module" instead of resolving it. That is what the two-pass design is for:
    /// the pass re-parses the files that still report errors
    /// (<c>RebuildIfHasErrors</c>) once every file has been registered. The
    /// result is the same; only the moment it resolves moves.
    /// </para>
    /// </remarks>
    private static readonly AsyncLocal<InMemoryFile?> _buildingFile = new();

    /// <summary>
    /// True when this file's build may run: either nothing is building, or the
    /// build in progress IS this file (a legitimate re-entrant build - e.g.
    /// <see cref="Rebuild"/> calling <see cref="EnsureBuilt"/> on itself).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why this is not limited to a parallel pass.</b> It was, and that left
    /// the same chain unbounded outside one: a Simulation-Setup walk
    /// (<see cref="WalkAllHierarchiesToLeaves"/>) is not a pass, so parsing
    /// <c>m0</c> resolved <c>m1</c>, which parsed <c>m1</c>, which resolved
    /// <c>m2</c>, ... A 200-deep chain overflowed the stack. The recursion is
    /// dangerous regardless of threading; only the SYMPTOM (deadlock vs stack
    /// overflow) depends on it.
    /// </para>
    /// <para>
    /// <b>What a foreground expand loses.</b> Listing <c>top</c>'s children
    /// means resolving <c>mid</c>; if <c>mid</c> is not built, refusing the
    /// build would leave the level empty. So the refusal is not absolute: the
    /// nested build is allowed while
    /// <see cref="MaxNestedBuildDepth"/> has not been reached, which is enough
    /// for the one level an expand needs and short enough that a deep chain
    /// cannot overflow. Past the limit the lookup answers from what the file
    /// holds, and the pass that is running parses it.
    /// </para>
    /// </remarks>
    private bool MayBuildNow =>
        _buildingFile.Value is not { } outer
        || ReferenceEquals(outer, this)
        || _nestedBuildDepth.Value < MaxNestedBuildDepth;
    // NOTE: _inParallelPass is no longer consulted here - the depth bound
    // subsumes it. Kept so BeginParallelPass callers still compile; remove once
    // confirmed unnecessary.

    /// <summary>
    /// How many nested builds deep a lookup may go before it answers from what
    /// the declaring file already holds.
    /// </summary>
    /// <remarks>
    /// One is what a foreground expand needs (resolve the child module so its
    /// level can be listed). It is deliberately small: the point is to bound the
    /// recursion, and every extra level is a parse the surrounding pass would
    /// have done anyway.
    /// </remarks>
    private const int MaxNestedBuildDepth = 1;

    /// <summary>
    /// How many builds deep the current execution context is. Incremented by
    /// <see cref="RunAsBuild"/> so <see cref="MayBuildNow"/> can bound the
    /// recursion.
    /// </summary>
    private static readonly AsyncLocal<int> _nestedBuildDepth = new();

    /// <summary>
    /// Marks the current execution context as being inside <paramref name="body"/>
    /// building THIS file, so a name-space lookup it causes does not start a
    /// build of another file. Restores the previous scope even when the build
    /// throws or is cancelled.
    /// </summary>
    private void RunAsBuild(Action body)
    {
        InMemoryFile? previous = _buildingFile.Value;
        int previousDepth = _nestedBuildDepth.Value;
        _buildingFile.Value = this;
        _nestedBuildDepth.Value = previousDepth + 1;
        try
        {
            body();
        }
        finally
        {
            _buildingFile.Value = previous;
            _nestedBuildDepth.Value = previousDepth;
        }
    }

    /// <summary>
    /// Lazily runs the lightweight parser on the document text. Skipped when
    /// symbols were registered manually (AddSymbol), so callers that build
    /// the symbol table themselves keep full control.
    /// </summary>
    private void EnsureBuilt()
    {
        // A lookup made from inside another file's build must not nest a build
        // of this one (see _buildingFile): return what this file already has.
        // The caller is a name-space resolution that handles a null / partial
        // answer, and the pass that is running will build this file itself.
        if (!MayBuildNow) return;

        // Serialise the build: a large workspace is parsed in the background at
        // initialize, and the hierarchy expand path may call EnsureBuilt on the
        // same file concurrently. Without the lock a second caller could return
        // before BuildSymbols finished (the _built flag is set first), leaving
        // the dependency unregistered and the Updater dropping the instance.
        lock (_buildLock)
        {
            if (_manualSymbols) return;

            // An INDEX-only result is not "built" for the purpose of this
            // method: it knows the building blocks but skipped their bodies, so
            // anything that asks for real symbols (completion, hover,
            // definition, an instance tree) has to promote it to a full parse.
            // Only the hierarchy LISTING avoids that, and it checks
            // IsIndexOnly before calling here.
            if (_built && !_indexOnly) return;

            _built = true;
            _indexOnly = false;
            try
            {
                RunAsBuild(() => BuildSymbols(_codeDocument.GetText()));
            }
            catch (OperationCanceledException)
            {
                // A parse the hierarchy walk abandoned must not leave this file
                // looking built: BuildSymbols fills the tables in place, so a
                // cancelled pass leaves them empty while _built is already set.
                // Clearing the flag makes the next reader parse it again (and
                // keeps the previous parse result readable in the meantime,
                // which is the invariant Rebuild is built around).
                _built = false;
                throw;
            }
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
    /// Parses this file if it has not been built yet, or when it has only been
    /// INDEX parsed. Used by the hierarchy expand path to make sure every
    /// instantiated module is registered in the project name spaces before the
    /// Updater walks the instance tree (an unparsed dependency is silently
    /// dropped by the Updater).
    /// </summary>
    /// <remarks>
    /// An index parse registers a module's NAME and ports but skips its body,
    /// so it answers "what does this file declare" and not "what does this
    /// module instantiate". Walking an instance tree needs the second answer,
    /// so this promotes the file to a full parse first.
    /// </remarks>
    internal void EnsureBuiltForResolve()
    {
        if (!_built || _indexOnly)
        {
            Rebuild();
            return;
        }
        EnsureBuilt();
    }

    /// <summary>
    /// True when this file has only been index parsed, so its building blocks
    /// are known but their bodies were skipped.
    /// </summary>
    internal bool IsIndexOnly => _built && _indexOnly;

    /// <summary>The generation a walk's marker was recorded at.</summary>
    private long _instanceTreeGeneration = -1;

    /// <summary>
    /// Expires every recorded <see cref="IsInstanceTreeCurrent"/> marker of this
    /// file's project.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called when something other than this file's own text changes what an
    /// instance tree resolves to: an edit to ANOTHER file (an instance is parsed
    /// from the file that DECLARES the block, not from the file that instantiates
    /// it) and a file entering or leaving the project.
    /// </para>
    /// <para>
    /// <b>Scoped to the project, not the process.</b> A project is the name-space
    /// unit, so it is also the unit inside which an edit can change a
    /// resolution. A process-wide counter would make every keystroke in one
    /// workspace invalidate every other workspace's markers - the saving would
    /// disappear for anyone with two folders open, and unrelated tests would
    /// invalidate each other.
    /// </para>
    /// <para>
    /// A <c>// @project</c> reference reaches into ANOTHER project, which this
    /// does not see. That is one of the propagation misses the "Parse All Items"
    /// row exists for, and it errs the safe way: a missed invalidation serves a
    /// stale tree only until that row is used, whereas the reverse (walking
    /// everything on every edit) is what the flag is meant to prevent.
    /// </para>
    /// </remarks>
    internal void InvalidateInstanceTrees() => ProjectOwner?.InvalidateInstanceTrees();

    /// <summary>
    /// True when a whole-design walk has already taken this file down to its
    /// leaves, and no file's text has changed since, so another pass has nothing
    /// to do here.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why this is a marker and not a question about the tree.</b> The
    /// obvious test - "does any item below this file still ask for a parse" -
    /// cannot tell a leaf module (no children at all) from a file nobody has
    /// walked yet, and both answer "nothing to do". A deep chain would then be
    /// left unparsed after its first file, which is exactly what happened when
    /// this guard was first written that way.
    /// </para>
    /// <para>
    /// <b>Why the generation is part of the answer.</b> Marking the tree current
    /// is only meaningful for the text it was built from. An edit to a
    /// DEPENDENCY leaves this file's own text and flag untouched but invalidates
    /// the instance nodes below it, so the marker has to expire on any edit -
    /// see <see cref="_textChangeGeneration"/>.
    /// </para>
    /// <para>
    /// <see cref="IgnoreReparseRequest"/> ("Parse All Items") does not consult it
    /// at all.
    /// </para>
    /// </remarks>
    internal bool IsInstanceTreeCurrent =>
        _instanceTreeGeneration >= 0
        && ProjectOwner is { } owner
        && _instanceTreeGeneration == owner.TextChangeGeneration;

    /// <summary>
    /// Builds the file's building-block index: one header per module /
    /// interface / package, with the bodies skipped.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is what the hierarchy view's first load runs for every file in the
    /// workspace. It answers "which names does this file declare", which is all
    /// the tree shows until a node is clicked, and costs a header scan instead
    /// of a full parse per file.
    /// </para>
    /// <para>
    /// A full parse already supersedes it, so an already-parsed file is left
    /// alone: re-parsing it in the cheaper mode would throw away the bodies a
    /// previous walk produced.
    /// </para>
    /// </remarks>
    internal void EnsureIndexBuilt()
    {
        if (_manualSymbols) return;
        if (_built) return;
        if (!MayBuildNow) return;

        lock (_buildLock)
        {
            if (_built || _manualSymbols) return;
            _built = true;
            _indexOnly = true;
            RunAsBuild(() => BuildSymbols(
                _codeDocument.GetText(), SystemVerilogCore.Parsing.VerilogParseMode.LoadParse));
        }
    }

    /// <summary>
    /// Parses this file fully so its instance tree can be materialised: the
    /// background walk that fills in the hierarchy below a clicked node.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the walk. A newer walk cancels this one, so an abandoned tree is
    /// not finished.
    /// </param>
    /// <returns>
    /// True when the walk completed and its result is this file's parse result;
    /// false when it was cancelled (the previous result is then kept, so no
    /// reader ever sees a file with no parse at all).
    /// </returns>
    internal bool BuildHierarchy(System.Threading.CancellationToken? cancellationToken)
    {
        if (_manualSymbols) return false;

        lock (_buildLock)
        {
            if (_manualSymbols) return false;

            SystemVerilogCore.Verilog.ParsedDocument? parsed;
            try
            {
                InMemoryFile? previousBuild = _buildingFile.Value;
                _buildingFile.Value = this;
                try
                {
                    parsed = ParseSystemVerilog(
                            _codeDocument.GetText(),
                            SystemVerilogCore.Parsing.VerilogParseMode.HierarchyParse,
                            cancellationToken)
                        .GetAwaiter().GetResult();
                }
                finally
                {
                    _buildingFile.Value = previousBuild;
                }
            }
            catch (OperationCanceledException)
            {
                // A newer walk (or an edit) took over: keep the previous result
                // rather than publishing "this file has no parse".
                return false;
            }

            if (parsed?.Root == null) return false;

            _allElements.Clear();
            _byName.Clear();
            _buildingBlocks.Clear();
            _members.Clear();
            // <b>Do NOT clear the diagnostics here.</b> This runs BEFORE the new
            // parse result is built, so clearing would publish "no problems" for
            // the whole duration of a re-parse - and a reader on another thread
            // (publishDiagnostics, the Messages pane) would take that as "the file
            // is clean" while it still has errors. The list is replaced atomically
            // by SetDiagnostics below, which is the only place that may empty it.
            _parsedDocument = parsed;
            _document = null;
            _built = true;
            _indexOnly = false;
            _cachedTokens = null;

            BuildSymbolsFromParsedDocument(parsed, CodeDocumentText);
            SetDiagnostics(CollectDiagnostics(parsed));
            return true;
        }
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
    internal string CodeDocumentText => _codeDocument.GetText();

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
        _codeDocument = new SystemVerilogCore.Documents.EditableTextDocument(text, version, this);
        _document = null;

        // The cached parse result describes the OLD text, so it must not be
        // reused: mark the file unbuilt and drop the symbol tables. A fresh
        // InMemoryFile used to provide this implicitly (AddOrUpdateFile created
        // one on every update), but the entry is now reused so that per-document
        // state - SelectedInstance - survives an edit.
        //
        // _parsedDocument is deliberately NOT cleared here. Nulling it opened a
        // window in which every reader (the hierarchy listing's
        // HasHierarchyChildren, a name-space lookup through
        // RegisterNameSpace) saw "this file has no parse result" and dropped the
        // node - the reported "saving makes the child node disappear and then
        // come back". The stale result describes the previous text, which is a
        // far better answer than none, and the caller re-parses immediately
        // (Rebuild / RebuildAsSelectedInstance) under the same lock.
        lock (_buildLock)
        {
            _allElements.Clear();
            _byName.Clear();
            _buildingBlocks.Clear();
            _members.Clear();
            // <b>The diagnostics are NOT cleared.</b> This runs on every keystroke,
            // and the re-parse follows in the same call. Clearing here published an
            // empty list for the duration of that re-parse, so anything reading it
            // concurrently (publishDiagnostics from another thread, the Messages
            // pane) saw "no problems" while the previous parse's errors were still
            // the best knowledge available. They are replaced atomically when the
            // new parse lands (SetDiagnostics), and until then the previous list is
            // the honest answer: it describes the text one keystroke ago.
            _document = null;
            _built = false;
            _indexOnly = false;
            _cachedTokens = null;
        }

        // Any edit invalidates every recorded "this file's tree is current"
        // marker in the project, not just this file's: an instance below ANOTHER
        // file is parsed from the file that declares the block, so an edit here
        // can be the only signal that that other file's tree is stale.
        InvalidateInstanceTrees();

        // The text changed, so this file's own parse is out of date AND so is
        // every item below it (each one stands for a block of this file, parsed
        // with its own parameter overrides).
        //
        // The propagation goes DOWN from the file node, which is the item this
        // object IS: an item holds a weak reference UP to its source file (see
        // VerilogItem.SourceItem), so the file can reach its own subtree without
        // the tree having to be searched.
        RequestReparseForItems();
    }

    /// <summary>
    /// When true, a parse ignores <see cref="SystemVerilogCore.Data.VerilogItem.ReparseRequested"/>
    /// and re-parses regardless.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The escape hatch.</b> The flag is set by propagation, and propagation
    /// can miss: an edit that changes a file's exports, a project that was not
    /// parsed yet when the edit landed, a node created after the request. Rather
    /// than trying to make the propagation complete - which is a much harder
    /// problem than the saving is worth - the "Parse All Items" menu row turns
    /// this on for its pass and re-parses everything.
    /// </para>
    /// <para>
    /// An async-local rather than a field: several files parse concurrently and
    /// the setting belongs to ONE pass, not to the project.
    /// </para>
    /// </remarks>
    private static readonly System.Threading.AsyncLocal<bool> _ignoreReparseRequest = new();

    /// <summary>True when the current pass ignores the re-parse request flags.</summary>
    internal static bool IgnoreReparseRequest => _ignoreReparseRequest.Value;

    /// <summary>
    /// Makes the current pass ignore <see cref="SystemVerilogCore.Data.VerilogItem.ReparseRequested"/>.
    /// Returns a scope that restores the previous value.
    /// </summary>
    internal static IDisposable IgnoreReparseRequests()
    {
        bool previous = _ignoreReparseRequest.Value;
        _ignoreReparseRequest.Value = true;
        return new IgnoreReparseScope(previous);
    }

    private sealed class IgnoreReparseScope : IDisposable
    {
        private readonly bool _previous;
        public IgnoreReparseScope(bool previous) => _previous = previous;
        public void Dispose() => _ignoreReparseRequest.Value = _previous;
    }

    /// <summary>
    /// The content keys already parsed in the CURRENT "Parse All Items" pass, or
    /// null when this pass does not re-parse.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why a pass-scoped set is needed at all.</b> "Parse All Items" means
    /// "re-parse, do not trust the stamps" - so the content CACHE must not answer
    /// for it (the user reached for this row precisely because they believe the
    /// cached result is wrong). But a design is a fan-out: one module instantiated
    /// from twenty places has twenty nodes with the SAME content key, and
    /// re-parsing it twenty times is the super-linear cost that made walks take
    /// minutes.
    /// </para>
    /// <para>
    /// So the cache is bypassed ONCE per key per pass: the first node with a key
    /// parses, and the rest of that pass reuse that fresh result. That is the
    /// difference between "the cache is stale, parse it again" (what the row asks
    /// for) and "parse the same text twenty times" (what it does not).
    /// </para>
    /// <para>
    /// <b>Not <see cref="AsyncLocal{T}"/>.</b> The file walks run in parallel
    /// (<c>Parallel.For</c>), and an AsyncLocal set on the walk's thread does not
    /// flow into the pool threads that run the workers - the set would silently be
    /// null exactly where it is needed. A plain field with an explicit
    /// begin/end is correct here because only ONE whole-design pass runs at a
    /// time: <see cref="WalkAllHierarchiesToLeaves"/> is synchronous and the
    /// callers already serialise it.
    /// </para>
    /// </remarks>
    private static System.Collections.Concurrent.ConcurrentDictionary<string, byte>? _freshlyParsedThisPass;

    /// <summary>
    /// Starts a pass in which the content cache is bypassed once per key.
    /// Returns a scope that ends it.
    /// </summary>
    internal static IDisposable BeginFreshParsePass()
    {
        _freshlyParsedThisPass = new(StringComparer.Ordinal);
        return new FreshParseScope();
    }

    private sealed class FreshParseScope : IDisposable
    {
        public void Dispose() => _freshlyParsedThisPass = null;
    }

    /// <summary>
    /// Marks this file and every item below it as needing a re-parse.
    /// </summary>
    /// <remarks>
    /// <b>Errs towards setting it.</b> A wrongly set flag costs one wasted parse;
    /// a wrongly cleared one leaves a stale tree, which is the bug the flag
    /// exists to prevent. So this walks the whole subtree rather than trying to
    /// work out which items the edit actually affected - the edit changed the
    /// file, and any item parsed from it may now be wrong.
    /// </remarks>
    internal void RequestReparseForItems()
    {
        RequestReparse();
        foreach (SystemVerilogCore.Data.VerilogItem child in Items.GetSnapShot())
        {
            RequestReparseRecursive(child);
        }
    }

    /// <summary>
    /// Records that a whole-design walk reached this file's leaves, so a later
    /// pass may skip it (see <see cref="IsInstanceTreeCurrent"/>).
    /// </summary>
    internal void MarkInstanceTreeCurrent() =>
        _instanceTreeGeneration = ProjectOwner?.TextChangeGeneration ?? -1;

    private static void RequestReparseRecursive(SystemVerilogCore.Data.VerilogItem item)
    {
        item.RequestReparse();
        foreach (SystemVerilogCore.Data.VerilogItem child in item.Items.GetSnapShot())
        {
            RequestReparseRecursive(child);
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
    /// <remarks>
    /// <para>
    /// <b>The re-parse must never publish "no parse result".</b> An earlier
    /// version cleared the tables and the parse result first and only then
    /// parsed, which left a window in which any concurrent reader saw a file
    /// with no parse result:
    /// </para>
    /// <list type="bullet">
    /// <item>the hierarchy listing asks <see cref="HasHierarchyChildren"/>, which
    /// then answers "no children" and the RTL Hierarchy drops the node;</item>
    /// <item>a definition lookup through the project's name spaces
    /// (<see cref="SystemVerilogCore.Verilog.RegisterNameSpace{T}"/> →
    /// <c>FindRootNamedElement</c>) answers "not declared", so an instantiation
    /// of this file's module - including a <c>// @project</c> one - resolves to
    /// nothing and its node is skipped.</item>
    /// </list>
    /// <para>
    /// That is exactly the reported "saving the file makes the child node
    /// disappear and then come back": the save re-parses, the client redraws the
    /// tree in that window, and the next redraw (after the parse landed) shows
    /// the node again.
    /// </para>
    /// <para>
    /// The whole clear + parse therefore runs under <c>_buildLock</c> (so the
    /// lock-taking readers - <see cref="EnsureBuilt"/> and everything that goes
    /// through it - wait for the new result instead of observing the empty
    /// state), and the previous result is kept until the new one replaces it, so
    /// a reader that does not take the lock sees a slightly stale answer rather
    /// than no answer at all.
    /// </para>
    /// </remarks>
    internal void Rebuild()
    {
        if (_manualSymbols) return;

        // Refuse BEFORE the clears below: this method empties the tables and
        // then relies on EnsureBuilt to refill them, so if the build were
        // skipped (it is, inside another file's build - see _buildingFile) the
        // file would be left cleared with nothing rebuilt. A nested caller gets
        // the previous result instead, which is what it would have read anyway.
        if (!MayBuildNow) return;

        // Same lock as EnsureBuilt: a background workspace parse and a didChange
        // rebuild must not interleave (one could clear the lists while the other
        // is still filling them). Monitor is reentrant, so the EnsureBuilt call
        // below may take it again on this thread.
        lock (_buildLock)
        {
            if (_manualSymbols) return;

            // Deliberately NOT clearing _parsedDocument: the old result stays
            // readable until BuildSymbols assigns the new one, so no reader can
            // observe "this file has no parse result".
            //
            // The same reasoning applies to the DIAGNOSTICS, and for a stronger
            // reason: they are read from other threads (publishDiagnostics, the
            // Messages pane, the client's Problems list), and an emptied list is
            // indistinguishable from "this file is clean". The previous list stays
            // until SetDiagnostics replaces it with the new parse's.
            _allElements.Clear();
            _byName.Clear();
            _buildingBlocks.Clear();
            _members.Clear();
            _document = null;
            _built = false;
            _indexOnly = false;
            _cachedTokens = null;

            // Parse while still holding the lock: releasing it here would let
            // another thread observe the half-rebuilt state above.
            EnsureBuilt();
        }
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
        // A file that has only been INDEX parsed declares its blocks but has
        // skipped their bodies, so its instantiations are genuinely unknown.
        // Answering "no children" would hide the expand arrow and the user
        // could never open the level that would parse them, so an index-only
        // file advertises itself as expandable; expanding it is what parses the
        // bodies (and a file that turns out to have none simply shows an empty
        // level, exactly like an unparsed file already does in the directory
        // listing).
        if (IsIndexOnly) return true;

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
    /// The click path walks the same tree the listing shows, so both start here.
    /// Identity is taken from this in-memory file - it IS the tree node, so
    /// there is nothing to copy.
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
    /// The tree nodes come from the UI-free tree builder and the Updater runs
    /// UI-free (it only touches <c>Data.Item.Items</c>), which the LSP host
    /// relies on.
    /// </para>
    /// <para>
    /// <b><see cref="GetHierarchyChildrenFromCurrentParse"/> is the variant the
    /// EXPAND path uses</b>: it lists from the parse result the file already has
    /// and starts no parse, so the request answers immediately.
    /// </para>
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why the expand uses this and not <see cref="GetHierarchyChildren"/>.</b>
    /// That one promotes an index-only file to a full parse first, which on a
    /// large file is the long wait the user reported ("expanding does nothing for
    /// a long time"). This answers from what is there - an index parse still
    /// knows the building block NAMES, which is what a file's first level is
    /// built from - and the caller parses afterwards and pushes the result.
    /// </para>
    /// <para>
    /// An INSTANCE level comes back empty until the instantiated module's own
    /// parameter-overridden parse has landed. That is the point: an empty level
    /// now and the real one pushed a moment later, instead of nothing at all for
    /// the whole duration.
    /// </para>
    /// </remarks>
    internal List<HierarchyNodeDescriptor> GetHierarchyChildrenFromCurrentParse(
        IReadOnlyList<string> instancePath)
        => GetHierarchyChildrenCore(instancePath, parseIfNeeded: false);

    internal List<HierarchyNodeDescriptor> GetHierarchyChildren(IReadOnlyList<string> instancePath)
        => GetHierarchyChildrenCore(instancePath, parseIfNeeded: true);

    private List<HierarchyNodeDescriptor> GetHierarchyChildrenCore(
        IReadOnlyList<string> instancePath, bool parseIfNeeded)
    {
        // Expanding asks for the children of a node in THIS file, so this file's
        // bodies have to be parsed - an index-only result registered the
        // building blocks and skipped them, and would list an empty level. It is
        // one file per expand (not the whole workspace), and the levels BELOW it
        // are what the background walk fills in.
        //
        // When the caller needs an immediate answer it skips the promotion AND
        // the instance parses (see GetHierarchyChildrenFromCurrentParse) and does
        // both afterwards.
        if (parseIfNeeded) EnsureBuiltForResolve();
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
            IReadOnlyList<IVerilogTreeNode> children = GetTreeNodeChildren(current, parseIfNeeded);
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
        foreach (IVerilogTreeNode child in GetTreeNodeChildren(current, parseIfNeeded))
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
    /// <summary>
    /// <see cref="GetTreeNodeChildren"/> for the core's background hierarchy
    /// walk.
    /// </summary>
    /// <remarks>
    /// The walk lives on the core (it owns the projects) while the builder and
    /// the item tree live here, so it needs this one entry point. Routing the
    /// walk through the same method the listing uses is what keeps the two from
    /// producing different trees.
    /// </remarks>
    internal IReadOnlyList<IVerilogTreeNode> GetTreeNodeChildrenPublic(IVerilogTreeNode node)
        => GetTreeNodeChildren(node);

    /// <summary>
    /// Lists <paramref name="node"/>'s children WITHOUT starting a parse.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why this exists.</b> An instance's children come from its own
    /// parameter-overridden parse, which can take a long time on a large module.
    /// The expand request used to wait for it, so the node sat there unchanged
    /// until the parse finished - the reported "expanding does nothing for a
    /// long time". This lists whatever the item ALREADY has (nothing, on a first
    /// expand) so the request answers immediately, and
    /// <see cref="ReparseLevelInBackground"/> parses and pushes the real level
    /// afterwards.
    /// </para>
    /// <para>
    /// The client cannot tell the difference in shape: it gets a node list
    /// either way, and the later <c>rtl/hierarchyInvalidated</c> push makes it
    /// re-ask.
    /// </para>
    /// </remarks>
    internal IReadOnlyList<IVerilogTreeNode> GetTreeNodeChildrenFromCurrentParse(IVerilogTreeNode node)
        => GetTreeNodeChildren(node, parseIfNeeded: false);

    /// <summary>
    /// The children a node ALREADY has, read without taking the hierarchy lock.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>For callers that already hold a lock the hierarchy path also wants.</b>
    /// <see cref="FindInstanceItem"/> is called from the parser, which runs under
    /// this file's <c>_buildLock</c>; the normal listing takes
    /// <c>_hierarchyUpdateSemaphore</c> and then reaches back into
    /// <c>_buildLock</c> (a listing parses instances). Taking the semaphore from
    /// the parser therefore completes a cycle:
    /// </para>
    /// <code>
    /// listing : semaphore -> ParseInstanceItem -> _buildLock
    /// parser  : _buildLock -> FindInstanceItem   -> semaphore   &lt;- deadlock
    /// </code>
    /// <para>
    /// That is the reported "Simulation Setup runs and never returns": its row
    /// walks the whole design on the request thread, so it is the caller that
    /// ends up parked.
    /// </para>
    /// <para>
    /// <b>Why a plain read is safe.</b> This does not build anything: it returns
    /// the children the last build left in <c>item.Items</c>, which is a
    /// concurrent dictionary. It cannot observe a half-built list, because a
    /// build only ever adds to it under <c>_buildLock</c> - and the caller of
    /// THIS method is the thread that holds that lock.
    /// </para>
    /// </remarks>
    internal IReadOnlyList<IVerilogTreeNode> GetTreeNodeChildrenNoLock(IVerilogTreeNode node)
        => BuildChildrenCore(node, parseIfNeeded: true, takeLock: false);

    private IReadOnlyList<IVerilogTreeNode> GetTreeNodeChildren(
        IVerilogTreeNode node, bool parseIfNeeded = true)
        => BuildChildrenCore(node, parseIfNeeded, takeLock: true);

    /// <summary>
    /// The body of <see cref="GetTreeNodeChildren"/>, with the hierarchy lock
    /// optional.
    /// </summary>
    /// <param name="takeLock">
    /// False only for <see cref="GetTreeNodeChildrenNoLock"/>, i.e. a caller that
    /// already holds this file's <c>_buildLock</c> - see the note there for why
    /// that makes the semaphore unnecessary rather than unsafe.
    /// </param>
    private IReadOnlyList<IVerilogTreeNode> BuildChildrenCore(
        IVerilogTreeNode node, bool parseIfNeeded, bool takeLock)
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
            // <b>NOT EnsureWorkspaceIndexed() here.</b>
            //
            // That call enumerates every file of the project
            // (EnsureProjectIndexed -> project.Files, which also allocates a
            // fresh List on each get), and this method runs once per NODE - so
            // the walk was O(nodes x files): on a 1000-file design with a
            // 1000-node tree that is a million dictionary probes plus a
            // thousand list allocations, dwarfing the 1 ms parses it was
            // interleaved with. Measured as "1 parse is 1 ms but only a few
            // dozen happen per second".
            //
            // Indexing is a WORKSPACE-level step (a file appeared / a root was
            // inferred), so it runs where that happens: the workspace scan, the
            // rescan, and the moment a root becomes known. A node listing only
            // needs the files its own tree reaches, and those are promoted by
            // EnsureBuiltForResolve on the path that walks them.

            // <b>The PARSE happens OUTSIDE the lock.</b>
            //
            // The semaphore exists to serialise the tree MUTATION
            // (`VerilogTreeUpdater.Update` swaps `Data.Item.Items`), not the
            // parse. Holding it across `ParseInstanceItem` made every instance
            // parse in the process sequential - the reason "1 ms per parse but
            // only a few dozen per second" - and it is one half of the
            // semaphore/`_buildLock` deadlock that used to hang Simulation Setup.
            //
            // So the parse runs first, unlocked, and only the update is
            // serialised. The parse itself is already safe to run concurrently:
            // it is keyed by (file, module, overrides) with its own cache, and
            // the children list is now lock-guarded (see VerilogItemList).
            if (parseIfNeeded) item.ParseIfNeeded?.Invoke(item);

            if (!takeLock) return Update();

            lock (_hierarchyUpdateSemaphore)
            {
                return Update();
            }

            // A file lists its own building blocks; an instance lists the
            // instantiations of the block it was parsed as (which the item
            // parses on demand through its hook).
            IReadOnlyList<IVerilogTreeNode> Update()
            {
                string? buildingBlockName = item is SystemVerilogCore.Data.VerilogInstanceItem instance
                    ? instance.InstancedBuildingBlockName
                    : null;

                // The presentation hook lives on the CORE (one handler for the
                // session), while this method is on the FILE - so it is reached
                // through the owning project. Null in a headless run, where the
                // factory simply does not subscribe.
                InMemorySystemVerilogCore? core = (project as InMemoryProject)?.Core;
                Action<SystemVerilogCore.Data.VerilogItem>? presentationChanged =
                    core == null ? null : core.NotifyItemPresentationChanged;

                return SystemVerilogCore.Data.VerilogTreeUpdater.Update(
                    item,
                    new SystemVerilogCore.Data.VerilogItemFactory(
                        project, ParseInstanceItem, presentationChanged),
                    buildingBlockName,
                    // Already parsed above, OUTSIDE the lock. Asking the updater
                    // to parse again would put it back inside the semaphore,
                    // which is exactly what this change removes.
                    parseIfNeeded: false);
            }
        }
        catch (OperationCanceledException)
        {
            // The hierarchy walk was superseded while this level's parse was
            // running. Rethrow instead of answering with the half-built list:
            // the walk has to stop, not carry on with a level it did not finish.
            throw;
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
        SystemVerilogCore.Verilog.Items.IBuildingBlockInstantiation instantiation,
        System.Threading.CancellationToken? cancellationToken = null)
    {
        string? moduleName = instantiation.SourceName;
        Dictionary<string, SystemVerilogCore.Verilog.Expressions.Expression>? overrides =
            instantiation.ParameterOverrides;
        if (string.IsNullOrEmpty(moduleName) || overrides == null)
        {
            // <b>Say why, in the log.</b> This is the path that used to be
            // completely silent: the node then fell back to the file's plain
            // parse, so expanding it listed the wrong level and the parse log
            // showed nothing at all - indistinguishable from "the click did
            // nothing". Naming the reason is what makes the reported symptom
            // diagnosable instead of mysterious.
            SystemVerilogCore.Global.AppendLog(
                "instance " + source.Id + " skipped: "
                    + (string.IsNullOrEmpty(moduleName)
                        ? "the instantiation names no module"
                        : "the instantiation carries no parameter-override table"),
                SystemVerilogCore.LogColor.Warning);
            return null;
        }

        // Reuse the parse result this (file, module, overrides) triple already
        // produced.
        //
        // <b>This is the cache the editor had and this host had stopped
        // reading.</b> The result is stored per KEY
        // (<c>ParsedDocument.KeyGenerator</c>: file path + module name +
        // parameter overrides), not per instance NODE, so two instances of the
        // same module with the same overrides - a diamond, a fan-out, the same
        // block instantiated from twenty places - share ONE parse result. The
        // table was already being WRITTEN by
        // <see cref="SystemVerilogCore.Parsing.ParseEngine.ParseInstanceAsync"/>;
        // nothing read it back, so every node re-parsed the same content. That
        // is what made a walk of a fan-out design take super-linearly long.
        //
        // The key deliberately excludes the node: the same key means the same
        // content, so the result is interchangeable.
        string key = SystemVerilogCore.Verilog.ParsedDocument.KeyGenerator(
            source, moduleName, overrides);

        // <b>Always, including "Parse All Items".</b>
        //
        // The key names CONTENT: (file, module, parameter overrides). Two nodes
        // with the same key are the same document parsed the same way, so the
        // result is interchangeable and parsing it twice produces exactly the
        // same thing. Re-parsing it is therefore never what the user asked for,
        // whichever row started the walk.
        //
        // This used to be skipped when IgnoreReparseRequest was set, which made
        // "Parse All Items" re-parse the same content once per node - the
        // super-linear cost the cache exists to prevent. What that row refuses to
        // trust is the "is this item still CURRENT?" answer (the per-item stamp
        // in ParseInstanceItem), not the identity of the content; those are
        // different questions and only the first one is about staleness.
        //
        // IsInstanceParseFresh compares the cached parse's TEXT with the file's,
        // so a cache entry that predates an edit is not reused.
        // <b>"Parse All Items" bypasses the cache ONCE PER KEY, not once per
        // node.</b>
        //
        // The row exists because the user believes the cached result is wrong, so
        // answering from the cache would defeat it. But a design is a fan-out: one
        // module instantiated from twenty places has twenty nodes with the same
        // key, and re-parsing it twenty times is the super-linear cost that made
        // whole-design walks take minutes.
        //
        // So the first node with a key parses and the rest of THAT PASS reuse the
        // fresh result. The set is per pass, so the next pass parses again - this
        // is "re-parse it", not "never parse it".
        bool bypassCache = false;
        if (_freshlyParsedThisPass is { } freshlyParsed)
        {
            // TryAdd is the atomic claim: the first node with this key parses,
            // every other one this pass falls through to the cache below (which
            // now holds the fresh result).
            bypassCache = freshlyParsed.TryAdd(key, 0);
        }

        if (!bypassCache
            && ((SystemVerilogCore.Documents.IVerilogSourceFile)source)
                .GetInstancedParsedDocument(key) is SystemVerilogCore.Verilog.ParsedDocument cached
            && IsInstanceParseFresh(cached, source))
        {
            return cached;
        }

        // The token is what makes a superseded hierarchy walk stop inside a
        // module: an instance parse IS the walk's unit of work, so checking the
        // token only between levels left one whole module parse unavoidable
        // after a click had already moved on.
        return SystemVerilogCore.Parsing.ParseEngine.ParseInstanceAsync(
            source.CodeDocumentText,
            source,
            moduleName,
            overrides,
            cancellationToken,
            source.CodeDocument as SystemVerilogCore.Documents.IVerilogTextDocument)
            .GetAwaiter().GetResult();
    }

    /// <summary>
    /// Whether a cached instance parse still describes <paramref name="source"/>.
    /// </summary>
    /// <remarks>
    /// The cache key is (path, module, overrides) - none of which changes when
    /// the TEXT does, so an edited dependency would otherwise keep serving its
    /// previous instantiations. The parsed document carries the text it was
    /// parsed from, so comparing that is the check.
    /// </remarks>
    private static bool IsInstanceParseFresh(
        SystemVerilogCore.Verilog.ParsedDocument cached, InMemoryFile source)
    {
        string? text = cached.VerilogDocument?.CreateString();
        if (text == null) return false;
        return string.Equals(text, source.CodeDocumentText, StringComparison.Ordinal);
    }

    /// <summary>
    /// Builds the client-facing descriptor for a tree node.
    /// </summary>
    private HierarchyNodeDescriptor CreateTreeNodeDescriptor(IVerilogTreeNode node)
    {
        HierarchyNodeDescriptor descriptor = new()
        {
            // The instance name; the module it instantiates goes in Detail.
            //
            // The tree draws `label` then `detail` muted on the same line, so an
            // instance must read "u_mid  mid". It used to read "u_mid  u_mid":
            // DescribeTreeNode returns the node's OWN name for an instance (it
            // answers the path for a header, the name for an imported package,
            // and falls through to `node.Name`), so the module name appeared
            // nowhere and the instance name was printed twice.
            Label = node.Name,
            Detail = DescribeNodeDetail(node),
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
            // A node whose instantiation resolves into ANOTHER project
            // (`// @project <name>`) points at a module that is not part of this
            // project's compile set. The desktop editor's NavigatePanel colours
            // such a label red so the user can see the boundary at a glance, and
            // the VS Code tree does the same from this semantic name.
            LabelStyle = node.IsCrossProject ? HierarchyLabelStyle.CrossProject : null,
        };

        // Click-to-jump position: the declaration of the instantiated block in the
        // file the node opens (the instantiation statement's position belongs to
        // the parent document, which is no longer the file being opened).
        if (node is SystemVerilogCore.Data.VerilogInstanceItem instance
            && instance.InstancedBuildingBlock?.NameReference != null)
        {
            // Through the source-file contract: narrowing to the editor's file
            // type left the position null for a host that is not the editor.
            SystemVerilogCore.Documents.IVerilogTextDocument? instancedDocument =
                instance.InstancedBuildingBlock.File?.VerilogTextDocument;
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
        // <b>Not resolved / not parsed yet means "unknown", not "no children".</b>
        // An instance node knows the module NAME it stands for, but resolving
        // that name to a block - and reading the block's instantiations - needs
        // the declaring file's BODY. Both are missing while the dependency is
        // still index-parsed or not parsed at all, which is the normal state for
        // a level listed right after a click (the background pass has not
        // reached it yet). Answering "no children" there hides the expand arrow
        // on a node that does have them, and the user then has no way to open
        // that level at all.
        //
        // This is the same rule HasHierarchyChildren already applies to a FILE:
        // an unparsed body advertises itself as expandable, and expanding it is
        // what parses it.
        if (node is not SystemVerilogCore.Data.VerilogInstanceItem instance) return false;

        // An instance that resolves to a known block: answer from its body.
        if (instance.InstancedBuildingBlock is { } instanced)
        {
            if (!IsBuildingBlockBodyParsed(instanced)) return true;
            return HasResolvableChildInstantiation(instanced);
        }

        // Not resolved yet. It may well have children once the declaring file is
        // parsed, and it cannot be told apart from one that has none, so it is
        // advertised as expandable - expanding it is what parses the file.
        return true;
    }

    /// <summary>
    /// Whether the file that declares <paramref name="block"/> has parsed its
    /// bodies (so the block's instantiation list is meaningful).
    /// </summary>
    /// <remarks>
    /// Reads the parse result through the contract rather than the host's file
    /// type: an index parse DOES assign a parse result (names and ports), so the
    /// presence of one is not the question - whether the body was parsed is.
    /// A block from an index-parsed file has no instantiations recorded because
    /// the body was skipped, which is indistinguishable from "declares none"
    /// unless it is asked here.
    /// </remarks>
    private static bool IsBuildingBlockBodyParsed(
        SystemVerilogCore.Verilog.BuildingBlocks.BuildingBlock block)
    {
        if (block.File is not InMemoryFile file) return true;   // not this host's
        return !file.IsIndexOnly && file.PeekParsedDocument?.Root != null;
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

    /// <summary>
    /// The muted text drawn after a node's label: <b>the instantiated module</b>
    /// for an instance, the path / name otherwise.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why the module name lives here and not in the label.</b> VS Code draws
    /// <c>label</c> then <c>detail</c> muted on one line, so an instance reads
    /// <c>u_mid  mid</c>. Before this it read <c>u_mid  u_mid</c>:
    /// <see cref="DescribeTreeNode"/> answered <c>node.Name</c> for an instance,
    /// which is the INSTANCE name again, so the module appeared nowhere.
    /// </para>
    /// <para>
    /// The label stays the bare instance name on purpose: the tree's own
    /// addressing (expand tokens, <c>instancePathSegments</c>, the
    /// <c>selectHierarchyNode</c> chain) matches children by NAME, and folding
    /// the module name into the label would make every one of those comparisons
    /// depend on the display format.
    /// </para>
    /// <para>
    /// The module name comes from
    /// <see cref="SystemVerilogCore.Data.VerilogInstanceItem.InstancedBuildingBlockName"/>,
    /// which the factory sets from the instantiation, so it is present even when
    /// the block does not resolve. A resolved block's own name is preferred,
    /// because a cross-project instantiation resolves to the DECLARED spelling.
    /// </para>
    /// </remarks>
    private static string? DescribeNodeDetail(IVerilogTreeNode node)
    {
        if (node is SystemVerilogCore.Data.VerilogInstanceItem instance)
        {
            string? moduleName = instance.InstancedBuildingBlock?.Name
                ?? instance.InstancedBuildingBlockName;
            if (!string.IsNullOrEmpty(moduleName)) return moduleName;
        }
        return DescribeTreeNode(node);
    }

    /// <summary>
    /// The icon of a node, following the editor's NavigatePanel: an instance is
    /// drawn with the <b>same</b> icon as the file that declares the
    /// instantiated block.
    ///
    /// <para>
    /// The editor does this explicitly - <c>VerilogModuleInstanceNode</c> and
    /// <c>InterfaceInstanceNode</c> both call
    /// <c>VerilogFileNode.GetIcon</c> on their source file, so a module
    /// instance is a SystemVerilog / Verilog document icon, not a dedicated
    /// "module" glyph. Only the include header and the imported package differ
    /// (they stand for a header / package, and the editor draws those with
    /// their own icons).
    /// </para>
    /// </summary>
    private static string ResolveTreeNodeIcon(IVerilogTreeNode node)
    {
        return node.Kind switch
        {
            SystemVerilogCore.Tree.VerilogTreeNodeKind.ImportedPackage => "package",
            SystemVerilogCore.Tree.VerilogTreeNodeKind.Header => "header",
            // module instance / interface instance / file: the document icon of
            // the file the node stands for (the instantiated block's source).
            _ => ResolveDocumentIconName(node.RelativePath),
        };
    }

    /// <summary>
    /// The document icon name for a path, mirroring the editor's
    /// <c>VerilogFileNode.GetIcon</c>: a SystemVerilog document, a Verilog
    /// document or a header, chosen by extension. Shared with the folder /
    /// file listing so an instance and the file that declares it cannot drift
    /// apart.
    /// </summary>
    internal static string ResolveDocumentIconName(string? relativePath)
    {
        string ext = Path.GetExtension(relativePath ?? string.Empty).ToLowerInvariant();
        return ext switch
        {
            ".sv" => "systemverilog-document",
            ".svh" => "verilog-header-document",
            ".v" => "verilog-document",
            ".vh" => "verilog-header-document",
            _ => "file",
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
    /// Builds the building-block index of every workspace file that has none
    /// yet, so the tree can resolve the module a node instantiates.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Index, not bodies.</b> Resolving an instantiation to its declaring
    /// file only needs that file's building-block NAME to be registered in the
    /// definition name space, which an index parse provides. Parsing the bodies
    /// of the whole workspace here - what this used to do - is what made the
    /// first expand of a large project take minutes; the bodies are parsed when
    /// they are actually walked (<see cref="StartHierarchyWalk"/>).
    /// </para>
    /// <para>
    /// Cheap after the first call: a file that already has a parse result
    /// (index or full) is skipped.
    /// </para>
    /// </remarks>
    private void EnsureWorkspaceIndexed()
    {
        EnsureProjectIndexed(ProjectOwner);
    }

    /// <summary>
    /// Builds the building-block index of every file of
    /// <paramref name="project"/> that has not been parsed at all yet.
    /// </summary>
    /// <remarks>
    /// The index registers each file's module / interface / package names, which
    /// is what resolving an instantiation to its declaring file needs. A file
    /// that already has a full parse is left alone: its result is strictly
    /// better, and re-parsing it in the cheaper mode would discard the bodies.
    /// </remarks>
    internal static void EnsureProjectIndexed(InMemoryProject? project)
    {
        if (project == null) return;

        // `FilesInternal` is the live dictionary, not the `Files` property:
        // that one allocates a fresh List on EVERY get (see InMemoryProject.Files),
        // and this used to run once per hierarchy NODE - a thousand list
        // allocations for a thousand-node walk, before any parse.
        foreach (InMemoryFile file in project.FilesInternal)
        {
            file.EnsureIndexBuilt();
        }
    }

    // NOTE: EnsureProjectBuilt used to live here. It parsed every file of a
    // project fully so the simulation setup would "see every instantiation" -
    // but a full FILE parse is not the same thing as a parsed INSTANCE tree: a
    // VerilogInstanceItem only carries its parameter-overridden parse once it
    // has been expanded, so the collector still missed everything below the
    // levels the user happened to click. It was replaced by
    // WalkAllHierarchiesToLeaves, which parses the hierarchy itself.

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
        //
        // <b>The flag can only ADD work, never remove it.</b> It is set by
        // propagation, which reaches an item only through the file it was
        // parsed from - so an instance of an EDITED module that lives in
        // another file's tree is NOT marked by that edit. Skipping on the
        // flag alone therefore served a stale result. The version stamp is
        // the authority; the flag just lets a pass skip the comparison when
        // it already knows nothing happened.
        //
        // <b>When this returns, the walk still descends.</b> "Do not parse this
        // item again" and "stop looking below it" are different answers: the
        // children may still need work, so the caller continues into them with
        // whatever result the node already holds.
        // <b>Not for "Parse All Items": that row refuses to trust the stamp.</b>
        // The check below is the stamp's verdict ("the text has not moved since I
        // parsed this"), which is exactly what the row disbelieves - so it must
        // fall through to the refresh below instead of returning here. Without
        // this the row did NOTHING on a design whose stamps were all current:
        // every node returned at this line, no parse ran, and the parse log
        // stayed empty.
        if (!IgnoreReparseRequest
            && !instance.ReparseRequested
            && IsInstanceParseCurrent(instance, source)) return;

        // "Parse All Items" asks for every ITEM to be brought up to date, which
        // this item already is - so the per-item verdict above still holds.
        //
        // What that row refuses to trust is the STAMP, and it is right not to:
        // the stamp only says "the text this was parsed from is unchanged", not
        // "this node's result is right". So the item is refreshed from the parse
        // cache WITHOUT parsing content again (ParseInstanceNode answers from
        // ParsedDocument.KeyGenerator, so a node whose content was already parsed
        // costs a dictionary lookup), and the descent continues.
        if (IgnoreReparseRequest)
        {
            SystemVerilogCore.Verilog.ParsedDocument? refreshed = ParseInstanceNode(source, instantiating);
            if (refreshed != null) instance.ParsedResult = refreshed;
            instance.ClearReparseRequest();
        }

        SystemVerilogCore.Verilog.ParsedDocument? parsed = null;
        try
        {
            parsed = ParseInstanceNode(source, instantiating, ProjectOwner?.Core?.CurrentWalkToken);
        }
        catch (OperationCanceledException)
        {
            // A hierarchy walk was superseded while this instance was being
            // parsed. Leave the node as it was (no stamp, no result): the newer
            // walk parses it again, and the tree keeps whatever it already
            // showed instead of a half-built node.
            return;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"rtl/hierarchy: instance parse failed for {item.Name}: {ex.Message}");
        }

        // <b>Do NOT stamp a FALLBACK result as current.</b>
        //
        // When the instance parse fails (or yields nothing), this used to fall
        // back to the file's PLAIN parse and then record the source version -
        // which says "this node is parsed and current". The plain parse has no
        // parameter overrides and, for a multi-module file, describes whichever
        // block the plain parse selected, so listing its children produced an
        // empty level. Worse, the stamp then made every later expand skip the
        // parse entirely (see the IsInstanceParseCurrent return above): the click
        // produced no children AND wrote nothing to the parse log, forever, until
        // the file was edited. That is the reported "sometimes expanding shows no
        // children and the parse log stays empty" - it was intermittent because
        // it depended on which call happened to win the first parse.
        //
        // A fallback is still better than leaving the node empty (the arrow would
        // disappear), so the result is assigned - but WITHOUT the stamp, so the
        // next expand tries the real instance parse again.
        // <b>Do NOT stamp a FALLBACK result as current.</b>
        //
        // When the instance parse yields nothing, this used to fall back to the
        // file's PLAIN parse and then record the source version - which says
        // "this node is parsed and current". The plain parse has no parameter
        // overrides, so listing its children produces the wrong (often empty)
        // level. Worse, the stamp then made every later expand SKIP the parse
        // (see the IsInstanceParseCurrent return above): the click produced no
        // children AND wrote nothing to the parse log, until the file was edited.
        // That is the reported "sometimes expanding shows no children and the
        // parse log stays empty" - intermittent because it depended on which call
        // happened to win the first parse.
        //
        // A fallback is still better than leaving the node empty (the expand
        // arrow would disappear), so the result is assigned - but WITHOUT the
        // stamp, so the next listing retries the real instance parse.
        instance.ParsedResult = parsed ?? source.ParsedDocument;
        if (parsed != null)
        {
            instanceParseVersion.AddOrUpdate(
                instance,
                new InstanceParseStamp
                {
                    Version = source.DocumentVersion,
                    Generation = source.ResolutionGeneration,
                });
        }
        else
        {
            // No stamp: the node stays "not parsed as this instance", so the
            // next listing retries instead of trusting the fallback.
            instanceParseVersion.Remove(instance);
        }

        // The node is parsed and describes the current text, so a re-parse pass
        // can skip it (see VerilogItem.ReparseRequested).
        instance.ClearReparseRequest();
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
        if (!instanceParseVersion.TryGetValue(instance, out InstanceParseStamp? stamp)) return false;

        // <b>Two stamps, because two things can make the node stale.</b>
        // The version covers the DECLARING file's own text. It cannot cover a
        // change to a DEPENDENCY: an instance parse resolves packages, includes
        // and further modules through the project's name spaces, so a file
        // arriving / changing / leaving the project can change what this
        // instance expands to while this file's text and version stay put. The
        // generation is what notices that, and it is the same value that expires
        // the instance cache (see ResolutionGeneration).
        return stamp.Version == source.DocumentVersion
            && stamp.Generation == source.ResolutionGeneration;
    }

    /// <summary>
    /// The source version and project generation each instance node was parsed
    /// from. Held weakly so a node dropped by a tree update does not stay alive
    /// here.
    /// </summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        SystemVerilogCore.Data.VerilogInstanceItem, InstanceParseStamp> instanceParseVersion = new();

    /// <summary>
    /// What an instance node's cached parse was produced from. A class because a
    /// weak table's value cannot be a bare value type.
    /// </summary>
    private sealed class InstanceParseStamp
    {
        /// <summary>The declaring file's document version.</summary>
        public ulong Version;

        /// <summary>
        /// The project generation at the time, so a change to any file of the
        /// project (which the version cannot see) expires this node too.
        /// </summary>
        public long Generation;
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
    /// Completion inside a comment, or null when the caret is not in one.
    /// </summary>
    /// <remarks>
    /// <b>A separate entry point, not a flag.</b> "The caret is in a comment" is
    /// a fact the ordinary provider cannot express: it would have to stop
    /// offering signals AND start offering annotation arguments, which are two
    /// different questions. Null means "not a comment", so the caller falls back
    /// to <see cref="GetCompletionItems"/> unchanged.
    /// </remarks>
    internal IReadOnlyList<SystemVerilogCore.Completion.CompletionProvider.CompletionEntry>? GetCommentCompletionItems(
        int index)
    {
        EnsureBuilt();
        if (_parsedDocument == null) return null;
        SystemVerilogCore.Documents.IVerilogTextDocument? document = _parsedDocument.VerilogDocument;
        if (document == null) return null;
        return SystemVerilogCore.Completion.CommentCompletion.GetItems(_parsedDocument, document, index);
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
        return GetFormattingEdits(new SystemVerilogCore.Formatting.FormatOptions());
    }

    /// <summary>
    /// The same edits, laid out with the client's indent unit and the document's
    /// own line ending.
    /// </summary>
    internal IReadOnlyList<SystemVerilogCore.Completion.FormattingProvider.TextEditEntry> GetFormattingEdits(
        SystemVerilogCore.Formatting.FormatOptions options)
    {
        EnsureBuilt();
        if (_parsedDocument == null) return Array.Empty<SystemVerilogCore.Completion.FormattingProvider.TextEditEntry>();
        return SystemVerilogCore.Completion.FormattingProvider.GetFormattingEdits(_parsedDocument, options);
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
    /// The same argument hints as <see cref="GetSignatures"/>, but as the
    /// parser's own <see cref="SystemVerilogCore.Documents.VerilogLabel"/> runs.
    /// </summary>
    /// <remarks>
    /// The LSP's <c>SignatureInformation.label</c> is plain text, so that popup
    /// cannot be coloured. The hover renders inline HTML and keeps the palette
    /// colours, so it asks for the labels instead of the flattened strings.
    /// </remarks>
    internal IReadOnlyList<SystemVerilogCore.Documents.VerilogLabel>? GetSignatureLabels(int index)
    {
        EnsureBuilt();
        if (_parsedDocument == null) return null;
        SystemVerilogCore.Documents.IVerilogSourceFile sourceFile =
            (SystemVerilogCore.Documents.IVerilogSourceFile)this;
        return SystemVerilogCore.Completion.SignatureHelpProvider.GetSignatureLabels(
            sourceFile, _parsedDocument, index);
    }

    /// <summary>
    /// The line ranges of the building blocks that are NOT the selected one, so
    /// the editor can start with them folded.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why the server decides.</b> "Which block is the one being shown" is
    /// parse knowledge: the file was parsed AS <c>SelectedInstance.ModuleName</c>.
    /// The client has no way to derive it, so the ranges travel from here and the
    /// client only performs the fold.
    /// </para>
    /// <para>
    /// Empty for a plain file parse (nothing is selected, so nothing is
    /// secondary).
    /// </para>
    /// </remarks>
    internal IReadOnlyList<(int StartLine, int EndLine)> GetOtherBlockFoldRanges()
    {
        List<(int StartLine, int EndLine)> result = new();
        string? selected = SelectedInstance?.ModuleName;
        if (string.IsNullOrEmpty(selected)) return result;

        SystemVerilogCore.Verilog.ParsedDocument? parsed = _parsedDocument;
        SystemVerilogCore.Documents.IVerilogTextDocument? doc = parsed?.VerilogDocument;
        if (parsed?.Root == null || doc == null) return result;

        // The ranges come from the parser's BLOCK fold regions, not from
        // `Root.BuildingBlocks`.
        //
        // <b>An instance parse only registers the SELECTED block</b> - every other
        // module is skipped by `Root.skipBlock` and never becomes a BuildingBlock
        // in the result. So iterating `BuildingBlocks` and skipping the selected
        // name yields NOTHING (measured: empty ranges for all three clicks). The
        // parser does record a fold region per block, name included, so that is
        // where "which blocks exist in this file" can be read.
        foreach (SystemVerilogCore.Documents.VerilogFoldRegion folding in doc.GetFoldRegions())
        {
            // A named region IS a building block (`Module.cs` / `Interface.cs` /
            // ... pass the block's name to AppendBlock). Anonymous regions are
            // statement blocks, which are not what this folds.
            if (string.IsNullOrEmpty(folding.Name)) continue;
            if (string.Equals(folding.Name, selected, StringComparison.Ordinal)) continue;

            int startLine = doc.GetLineAt(folding.StartIndex);
            int endIndex = folding.LastIndex;
            if (endIndex < folding.StartIndex) continue;
            if (endIndex > doc.Length) endIndex = doc.Length;
            int endLine = doc.GetLineAt(endIndex);
            if (endLine <= startLine) continue;
            result.Add((startLine, endLine));
        }
        return result;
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

        // One range per BUILDING BLOCK already comes from the parser: every
        // building block calls `AppendBlock` (`Module.cs` / `Interface.cs` /
        // `Package.cs` / `Class.cs` / `Program.cs` / `Primitive.cs` /
        // `Checker.cs`), so `GetFoldRegions()` carries `module .. endmodule` and
        // the other kinds without any work here. Verified: removing a block loop
        // added on top of this changed no range.
        //
        // What the parser does NOT record is a statement-level `begin/end`
        // (named or not), so a nested statement block has nothing to fold from.
        // That is a parser property, not a folding one.
        //
        // It DOES record some ranges twice - a module contributes both its own
        // region and the body's - and VS Code draws one fold arrow per range, so
        // an exact repeat is a second arrow on the same line. Measured on a
        // 2-module file: 2 ranges in, 1 distinct pair out.
        return DeduplicateFoldRanges(result);
    }

    /// <summary>
    /// Removes exact duplicate fold ranges (same start AND end line).
    /// </summary>
    /// <remarks>
    /// Only EXACT duplicates are removed. A nested range (a function body inside
    /// a module) is a different fold and must survive, which is why this compares
    /// the pair and not just the start line.
    /// </remarks>
    private static List<(int StartLine, int EndLine, string? Name)> DeduplicateFoldRanges(
        List<(int StartLine, int EndLine, string? Name)> ranges)
    {
        List<(int StartLine, int EndLine, string? Name)> sorted = new(ranges);
        sorted.Sort((a, b) =>
        {
            int byStart = a.StartLine.CompareTo(b.StartLine);
            return byStart != 0 ? byStart : a.EndLine.CompareTo(b.EndLine);
        });

        List<(int StartLine, int EndLine, string? Name)> result = new(sorted.Count);
        foreach ((int startLine, int endLine, string? name) in sorted)
        {
            if (result.Count > 0)
            {
                (int prevStart, int prevEnd, string? prevName) = result[result.Count - 1];
                if (prevStart == startLine && prevEnd == endLine)
                {
                    // Keep a label if only the first copy had none (a package /
                    // class region carries no name, its block region does).
                    if (prevName == null && name != null)
                    {
                        result[result.Count - 1] = (prevStart, prevEnd, name);
                    }
                    continue;
                }
            }
            result.Add((startLine, endLine, name));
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
    /// <see cref="SystemVerilogCore.Snippets.AutoConnect.AutoConnectBuilder"/>; the host
    /// only renders the rows.
    /// </summary>
    internal SystemVerilogCore.Snippets.AutoConnect.AutoConnectModel? GetAutoConnectModel(int index)
    {
        EnsureBuilt();
        if (_parsedDocument == null) return null;
        return SystemVerilogCore.Snippets.AutoConnect.AutoConnectBuilder.Build(_parsedDocument, index);
    }

    /// <summary>
    /// rtl/autoConnectApply support: rebuilds the instantiation text with the
    /// chosen connections. Returns null when the instantiation cannot be
    /// rebuilt (the caller then reports "nothing to apply").
    /// </summary>
    internal string? ApplyAutoConnect(
        int index,
        IReadOnlyDictionary<string, string?> selections)
    {
        EnsureBuilt();
        if (_parsedDocument == null) return null;
        return SystemVerilogCore.Snippets.AutoConnect.AutoConnectBuilder.Apply(
            _parsedDocument, index, selections);
    }

    /// <summary>
    /// Runs the real Verilog parser through the UI-free
    /// <c>SystemVerilogCore.Parsing.ParseEngine</c> and materialises
    /// declarations and references as InMemoryElements so definition /
    /// references / outline queries have real data to work with.
    /// </summary>
    private void BuildSymbols(string text)
        => BuildSymbols(text, SystemVerilogCore.Parsing.VerilogParseMode.BackgroundParse);

    /// <summary>
    /// Parses <paramref name="text"/> in <paramref name="parseMode"/> and
    /// materialises its declarations.
    /// </summary>
    /// <param name="text">The text to parse.</param>
    /// <param name="parseMode">
    /// Why the document is being parsed. An index parse
    /// (<see cref="SystemVerilogCore.Parsing.VerilogParseMode.LoadParse"/>) stops
    /// at each building-block header, which is what makes the hierarchy's first
    /// load cheap; every other caller wants the bodies.
    /// </param>
    private void BuildSymbols(
        string text, SystemVerilogCore.Parsing.VerilogParseMode parseMode)
    {
        // Scope `include resolution to THIS file's workspace root for the
        // duration of the parse. A project can own several roots, and a
        // project-relative path is only unique within one, so without this a
        // file in folder B could `include "defs.vh"` and pick up folder A's copy.
        // See ResolveIncludeSourceFile.
        using IDisposable includeScope = InMemoryProject.BeginIncludeRoot(
            ProjectOwner?.GetOwningRoot(AbsolutePath));
        // Timed so the log shows how long a parse actually took. The clock read
        // is two calls per parse, which is nothing next to the parse itself.
        System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();

        // Drop what the PREVIOUS parse wrote before this one appends to it.
        //
        // Both lists are append-only during a parse, so re-parsing into the same
        // buffer stacked the new spans on top of the old ones. Measured on a file
        // declaring modA/modB/modC, clicking the instances in turn:
        //   u_a: 72 spans (28 inactive)  - correct
        //   u_b: 111 spans (56 inactive) - modA still greyed from the last click
        //   u_c: 150 spans (84 inactive) - everything grey
        // which is the reported "clicking A, B or C greys out ALL modules". The
        // fold regions grew the same way (6 → 9 → 12).
        _codeDocument.ResetParserOutput();

        // The real parser is async but free of UI dependencies; the query
        // path is synchronous, so block here (no dispatcher => no deadlock).
        SystemVerilogCore.Verilog.ParsedDocument? parsedDoc =
            ParseSystemVerilog(text, parseMode).GetAwaiter().GetResult();

        // There is no fallback: this used to drop into a separate lightweight
        // scanner when the real parser "could not run", but that branch was
        // unreachable. ParseEngine returns null only for a null text / file
        // (both non-null here), and VerilogParser always assigns
        // ParsedDocument.Root before returning. A genuine failure is a
        // programming error and should surface, not be papered over with a
        // second, weaker parse.
        if (parsedDoc == null || parsedDoc.Root == null)
        {
            SystemVerilogCore.Global.AppendLog(
                $"parse {LogName}: no result", SystemVerilogCore.LogColor.Error);
            return;
        }
        _parsedDocument = parsedDoc;
        BuildSymbolsFromParsedDocument(parsedDoc, text);
        // collect parse messages (errors / warnings / notices) as LSP
        // diagnostics; PushDiagnostics publishes them to the client
        SetDiagnostics(CollectDiagnostics(parsedDoc));

        // The file item now describes the current text, so a re-parse pass can
        // skip it (see VerilogItem.ReparseRequested). An INDEX parse does NOT
        // clear it: it knows the block names but skipped the bodies, so the item
        // is still not fully parsed and a later pass has real work to do.
        if (!_indexOnly) ClearReparseRequest();

        // A full parse of the file itself is the "plain file" selection, so a
        // click on a FILE node for unchanged text has nothing to do. Stamped
        // here because this is the one place every plain parse goes through
        // (Rebuild, BuildHierarchy, the background walk, didChange).
        //
        // An index parse is deliberately excluded: it skipped the bodies, so it
        // cannot satisfy a click (IsSelectionApplied refuses it too).
        if (!_indexOnly) MarkSelectionApplied(PlainSelectionIdentity);

        LogParseResult(parsedDoc, parseMode, stopwatch.Elapsed);
    }

    /// <summary>
    /// The selection identity of a plain file parse (no instance applied).
    /// </summary>
    internal const string PlainSelectionIdentity = "file";

    /// <summary>
    /// Writes one line about the parse that just finished: <b>when, which key,
    /// how long</b>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why the key and not the file name.</b> One file can declare several
    /// modules, and each of them can be parsed separately (an instance click
    /// parses the file AS one module, with that instantiation's parameter
    /// overrides). A log that names only the file cannot tell those apart - three
    /// parses of one <c>abc.sv</c> read as three identical lines. The key is the
    /// identity the parse cache itself uses
    /// (<see cref="SystemVerilogCore.Verilog.ParsedDocument.KeyGenerator"/>:
    /// <c>project/path[:module[:PARAM=value,...]]</c>), so a line in the log can be
    /// matched to a parse result without guessing.
    /// </para>
    /// <para>
    /// <b>Why no error / warning counts.</b> They are already in the Messages
    /// pane and in the editor's diagnostics, and they are not what this log is
    /// for: the question it answers is "what was parsed, and how expensive was
    /// it". Repeating the counts here made the timing - the only thing this line
    /// has that nothing else shows - the hardest part to read.
    /// </para>
    /// <para>
    /// The timestamp is added by the host when the line is written (see
    /// <see cref="SystemVerilogCore.Global.AppendLog(string,
    /// SystemVerilogCore.LogColor)"/> and the client's <c>formatTime</c>), so it
    /// is not part of the message text.
    /// </para>
    /// <para>
    /// Called from <see cref="BuildSymbols"/>, i.e. from whatever thread asked for
    /// the parse. <see cref="SystemVerilogCore.Global.AppendLog(string,
    /// SystemVerilogCore.LogColor)"/> is a lock-free enqueue, so this cannot stall
    /// the parse or deadlock against <c>_buildLock</c> (which is held here).
    /// </para>
    /// </remarks>
    private void LogParseResult(
        SystemVerilogCore.Verilog.ParsedDocument parsedDoc,
        SystemVerilogCore.Parsing.VerilogParseMode parseMode,
        System.TimeSpan elapsed)
    {
        // Index-only is a different job (names and ports, bodies skipped), so it
        // is labelled differently: otherwise an index parse would look like a
        // full parse of the same key. The flag is read from the field, not derived
        // from the parse mode, because the index pass runs in LoadParse mode (it
        // is the same parser, told to stop at the header).
        string mode = _indexOnly
            ? "index"
            : parseMode switch
            {
                SystemVerilogCore.Parsing.VerilogParseMode.LoadParse => "load",
                SystemVerilogCore.Parsing.VerilogParseMode.EditParse => "edit",
                SystemVerilogCore.Parsing.VerilogParseMode.HierarchyParse => "hierarchy",
                SystemVerilogCore.Parsing.VerilogParseMode.SingleHierParse => "block",
                _ => "parse",
            };

        // The key, not the file name: it is what distinguishes "the file" from
        // "the file parsed as module M with these overrides".
        string key = parsedDoc.Key;
        if (string.IsNullOrEmpty(key)) key = LogName;

        SystemVerilogCore.Global.AppendLog(
            $"{mode} {key} {elapsed.TotalMilliseconds:F0} ms",
            SystemVerilogCore.LogColor.Info);
    }

    /// <summary>
    /// How this file is named in the log: the workspace-relative name when there
    /// is one, otherwise the last segment of the path / URI.
    /// </summary>
    /// <remarks>
    /// <c>Name</c> is only filled in when the file sits under a workspace root
    /// (the item tree sets it from the relative path), so a document opened
    /// outside any folder - or one registered by a test with a bare
    /// <c>file:///</c> URI - would otherwise log a blank name and be
    /// indistinguishable from every other such file.
    /// </remarks>
    private string LogName
    {
        get
        {
            if (!string.IsNullOrEmpty(Name)) return Name;

            string path = AbsolutePath ?? Id;
            int slash = path.LastIndexOfAny(new[] { '/', '\\' });
            return slash >= 0 && slash + 1 < path.Length ? path.Substring(slash + 1) : path;
        }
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
    /// What this file lists in the instance tree right now, as a comparable
    /// string (<see cref="SystemVerilogCore.Tree.VerilogTreeShape"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// A re-parse runs on <b>every edit</b>, but only a changed instance list
    /// makes the RTL Hierarchy stale: typing inside a statement, renaming a
    /// signal or re-flowing a port connection leaves the tree identical.
    /// Comparing this string before and after a re-parse is what keeps those
    /// edits from making the client re-fetch the whole expanded tree per
    /// keystroke.
    /// </para>
    /// <para>
    /// Read straight off <see cref="_parsedDocument"/>, <b>not</b> through
    /// <see cref="ParsedDocument"/>: the getter forces a parse
    /// (<see cref="EnsureBuilt"/>), and asking for the shape must never be what
    /// parses a file. An unparsed file has an empty shape, which is also what a
    /// parsed-but-empty one has - both list no instances, so they compare equal.
    /// </para>
    /// </remarks>
    internal string TreeShape =>
        SystemVerilogCore.Tree.VerilogTreeShape.DescribeFileChildren(_parsedDocument);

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
    /// Whatever parse result this file currently holds, <b>without</b> building
    /// it first.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="ParsedDocument"/> is a getter that parses: asking an
    /// index-parsed file for it PROMOTES the file to a full parse, and that
    /// full parse resolves cross-file names through the project name spaces,
    /// which builds the files it names. A caller that wants to inspect what the
    /// index pass produced therefore cannot use it - reading it changes the very
    /// state it wants to observe (and, on a project whose files instantiate each
    /// other, cascades into parsing the whole workspace).
    /// </para>
    /// <para>
    /// Same rule as <see cref="TreeShape"/>: a reader that must not trigger a
    /// parse reads the field. Null means "not parsed yet", which is a different
    /// answer from "parsed and empty" - callers that care check
    /// <see cref="IsIndexOnly"/> alongside.
    /// </para>
    /// </remarks>
    internal SystemVerilogCore.Verilog.ParsedDocument? PeekParsedDocument => _parsedDocument;

    /// <summary>
    /// What a mouse-over popup at <paramref name="index"/> should show, from
    /// <c>ParsedDocument.GetHintContent</c>, or null when there is nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Goes through <see cref="ParsedDocument"/> so an unparsed file is built
    /// first: <c>didOpen</c> only registers the buffer, so the first hover over
    /// a freshly opened file would otherwise have no parse result to ask. This
    /// is the file's own build lock, not a name-space lock, so it cannot
    /// re-enter the parser the way a name-space lookup can.
    /// </para>
    /// <para>
    /// The hint itself is then answered by the parser's <b>small partial parse
    /// of the line</b> (<c>getPopupTarget</c>), which is what makes the popup
    /// describe the position under the mouse even when the file's element table
    /// does not cover it.
    /// </para>
    /// </remarks>
    internal SystemVerilogCore.Documents.VerilogHintContent? GetHintContentAt(int index) =>
        SystemVerilogCore.Documents.HintContentReader.ReadAt(ParsedDocument, index);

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
    /// Drives the plugin ParseEngine on an in-memory VerilogFile, parsing the
    /// whole file.
    /// </summary>
    private System.Threading.Tasks.Task<SystemVerilogCore.Verilog.ParsedDocument?> ParseSystemVerilog(
        string text)
        => ParseSystemVerilog(text, SystemVerilogCore.Parsing.VerilogParseMode.BackgroundParse);

    /// <summary>
    /// Drives the plugin ParseEngine on an in-memory VerilogFile, in
    /// <paramref name="parseMode"/>.
    /// </summary>
    /// <param name="text">The text to parse.</param>
    /// <param name="parseMode">
    /// Why the document is being parsed. <c>LoadParse</c> builds only the
    /// building-block index (the hierarchy's first load); <c>HierarchyParse</c>
    /// and <c>BackgroundParse</c> parse the bodies, which is what an instance
    /// tree needs.
    /// </param>
    /// <param name="cancellationToken">Cancels the parse, or null.</param>
    private System.Threading.Tasks.Task<SystemVerilogCore.Verilog.ParsedDocument?> ParseSystemVerilog(
        string text,
        SystemVerilogCore.Parsing.VerilogParseMode parseMode,
        System.Threading.CancellationToken? cancellationToken = null)
    {
        // The file argument is this host: it holds the buffer, the parse result
        // and the instance table, and the project's item tree is its own
        // (RegisterItemTreeEntry), so the parser reaches all of it through the
        // contracts. No plugin-side file is involved.
        //
        // The token defaults to the hierarchy walk's (when this runs on a walk's
        // task), so a parse the walk started can be abandoned MID-MODULE. The
        // walk used to check its token only between levels, which meant a click
        // during one large module parse waited for that whole module before the
        // superseded walk noticed - the reported "long wait before the children
        // appear". A foreground parse runs outside any walk, so it inherits
        // null and is never cancelled by a walk.
        return SystemVerilogCore.Parsing.ParseEngine.ParseSystemVerilogAsync(
            text,
            this,
            cancellationToken ?? ProjectOwner?.Core?.CurrentWalkToken,
            _codeDocument,
            parseMode);
    }

    /// <summary>
    /// The instance this document was last opened AS (clicked in the RTL
    /// Hierarchy), so edits keep parsing it with the same parameter overrides.
    /// Null for a plain file that was never opened as an instance.
    /// </summary>
    internal InstanceSelection? SelectedInstance { get; private set; }

    /// <summary>
    /// The parse the document is currently showing, as the identity the client
    /// addressed it with (<c>rtl/reparse</c>): <c>"file"</c> for a plain file
    /// parse, or <c>"instance|parentUri|a.b"</c> for a chain.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is what lets the server own the "do I need to parse?" decision.</b>
    /// The client only says which node the user clicked; whether that costs a
    /// parse is a question about the data layer, and the answer lives here. The
    /// client used to keep its own "already parsed" marks, which meant two
    /// copies of the same judgement - and the copy without the parse cache, the
    /// dependency generation and the resolution tree could not be right.
    /// </para>
    /// <para>
    /// Only meaningful together with the two stamps below: an identity says
    /// WHICH selection was applied, the stamps say WHETHER the text and the
    /// project have moved since. Together they mean "the document already shows
    /// this selection for this text".
    /// </para>
    /// </remarks>
    private string? _appliedSelection;
    private ulong _appliedSelectionVersion;
    private long _appliedSelectionGeneration;

    /// <summary>
    /// Whether the document already shows <paramref name="identity"/> for its
    /// CURRENT text and project generation, so applying it again would parse
    /// the same content twice.
    /// </summary>
    /// <param name="identity">the selection, as <c>rtl/reparse</c> addresses it</param>
    internal bool IsSelectionApplied(string identity)
    {
        // No result means nothing was applied yet, whatever the stamps say.
        if (_parsedDocument?.Root == null) return false;

        // An index-only parse knows the block names and skipped the bodies, so
        // it is never "the selection is applied": the first real click must
        // parse. Same rule as IsInstanceTreeCurrent / IsBuilt.
        if (_indexOnly) return false;

        // The same two stamps the instance currency check uses: the version
        // covers this file's own text (the client's didChange), and the
        // generation covers anything that can change what this file RESOLVES
        // to - a dependency arriving, changing or leaving the project.
        return _appliedSelection == identity
            && _appliedSelectionVersion == DocumentVersion
            && _appliedSelectionGeneration == ResolutionGeneration;
    }

    /// <summary>
    /// Records that <paramref name="identity"/> is what the document now shows,
    /// stamped with the text and generation it was parsed from.
    /// </summary>
    internal void MarkSelectionApplied(string identity)
    {
        _appliedSelection = identity;
        _appliedSelectionVersion = DocumentVersion;
        _appliedSelectionGeneration = ResolutionGeneration;
    }

    /// <summary>
    /// The <c>ParsedDocument.KeyGenerator</c> value of the parse this document
    /// is showing - the same key the instance parse cache uses.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Reported to the client so it never has to derive a parse identity of its
    /// own. It is <c>project/path[:module[:PARAM=value,...]]</c>: the file plus,
    /// for an instance, the target module and the parameter overrides actually
    /// applied. Two nodes that resolve to the same content therefore report the
    /// same key, which is exactly the granularity the cache already uses.
    /// </para>
    /// </remarks>
    internal string CurrentParseKey
    {
        get
        {
            InstanceSelection? selection = SelectedInstance;
            return selection == null
                ? SystemVerilogCore.Verilog.ParsedDocument.KeyGenerator(this, null, null)
                : SystemVerilogCore.Verilog.ParsedDocument.KeyGenerator(
                    this, selection.ModuleName, selection.ParameterOverrides);
        }
    }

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
        // No identity, so no "already applied" shortcut: an EDIT must always
        // produce a new parse, and this is the path an edit takes.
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
        return RebuildAsInstance(parentUri, instancePath, force: false);
    }

    /// <summary>
    /// Re-parses this document as the given instance, or answers "already
    /// showing it" without parsing.
    /// </summary>
    /// <param name="force">
    /// Parses even when the document already shows this selection for this
    /// text. Used by an explicit re-parse request.
    /// </param>
    internal bool RebuildAsInstance(
        string? parentUri, IReadOnlyList<string> instancePath, bool force)
    {
        if (instancePath.Count == 0) return false;
        if (_manualSymbols) return false;

        // <b>The server owns the "does this need a parse?" decision.</b> The
        // client only reports which node was clicked; whether that costs a
        // parse depends on the parse cache, the dependency generation and the
        // text version - none of which a UI can see. When the document already
        // shows this exact selection for this exact text, answering here (with
        // the same result the parse would produce) is the whole optimisation.
        //
        // It has to be HERE, at the entry point every click goes through, and
        // not in the caller: the caller cannot tell "already applied" from
        // "failed", and a failure must stay retryable.
        string identity = InstanceSelectionIdentity(parentUri, instancePath);
        if (!force && IsSelectionApplied(identity)) return true;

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
                parentUri, instantiating.SourceName, instantiating.ParameterOverrides, identity);
        }
        return false;
    }

    /// <summary>
    /// Re-parses this document as the given instance <b>even when it already
    /// shows that selection</b>, which is what an explicit re-parse request
    /// asks for.
    /// </summary>
    internal bool ForceRebuildAsInstance(string? parentUri, IReadOnlyList<string> instancePath)
        => RebuildAsInstance(parentUri, instancePath, force: true);

    /// <summary>
    /// The identity of a click on an instance node, built from the SAME
    /// coordinates <c>rtl/reparse</c> carries: the chain's base file plus the
    /// instance names below it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Deliberately not derived from the module name / overrides it resolves
    /// to: resolving is what the click is FOR, so an identity that required
    /// resolution could only be compared after doing the work it is meant to
    /// skip. The coordinates are exactly what the client sent, so comparing
    /// them is free - and two different nodes always differ, which is what
    /// keeps a click on ANOTHER node from being treated as a duplicate.
    /// </para>
    /// </remarks>
    internal static string InstanceSelectionIdentity(
        string? parentUri, IReadOnlyList<string> instancePath)
    {
        return "instance|" + (parentUri ?? string.Empty) + "|" + string.Join(".", instancePath);
    }

    /// <summary>
    /// The in-memory file a document URI addresses, or null.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Searched across EVERY project, not just this file's own. An instance
    /// opened through <c>// @project &lt;name&gt;</c> is addressed by a
    /// <c>parentUri</c> that names the file the INSTANTIATION is written in -
    /// and that file belongs to the OTHER project. A project-local lookup found
    /// nothing, so <see cref="ParseAndApplyInstance"/> bailed out and the caller
    /// fell back to a plain file parse: the parameter overrides were silently
    /// dropped on the first edit (the code then showed the DECLARED parameter
    /// values and, on save, the instance tree below the module disappeared
    /// because the plain parse knows the building blocks but no instances).
    /// </para>
    /// <para>
    /// The URIs are unique across projects (they are absolute file URIs, or the
    /// host's own document ids), so the first match is the right one.
    /// </para>
    /// </remarks>
    private InMemoryFile? GetFileForUri(string? uri)
    {
        if (string.IsNullOrEmpty(uri)) return null;

        // <b>Looked up by URI ACROSS every project, not "mine first".</b>
        //
        // The URI is the document's absolute identity (a `file:` URI, or the
        // host's own document id), so it can only name one file - there is
        // nothing for a project-local preference to disambiguate. Preferring the
        // local project made the SAME relative path in two workspace folders
        // resolve to whichever project happened to be asked first, so a
        // `// @project` instance was resolved against the wrong source and its
        // parameter overrides were applied to the wrong file.
        InMemoryFile? byUri = ProjectOwner?.Core?.FindFileByUri(uri);
        if (byUri != null) return byUri;

        // The file's own project, then the core's table. The local fallback stays
        // for a project built without an owner (the standalone test projects),
        // where there is no core to ask.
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
        Dictionary<string, SystemVerilogCore.Verilog.Expressions.Expression> overrides,
        string? instanceIdentity = null)
    {
        if (_manualSymbols) return false;
        if (string.IsNullOrEmpty(moduleName)) return false;

        // The tree is walked on the BASE file (by the caller when the chain is
        // resolved), while the document that gets parsed is THIS file (the
        // instantiated module's source).
        InMemoryFile? baseFile = GetFileForUri(parentUri);
        if (baseFile == null) return false;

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
            // Drop the previous parse's spans before this one appends to them
            // (see BuildSymbols). Without it, clicking instance A then B left A's
            // "inactive" spans in place, so B's module was greyed too - measured:
            // 72 → 111 → 150 colour spans for three clicks.
            _codeDocument.ResetParserOutput();

            InMemoryFile? previousBuild = _buildingFile.Value;
            _buildingFile.Value = this;
            try
            {
                parsed = SystemVerilogCore.Parsing.ParseEngine.ParseInstanceAsync(
                    CodeDocumentText, this, moduleName, overrides, null,
                    _codeDocument as SystemVerilogCore.Documents.IVerilogTextDocument)
                    .GetAwaiter().GetResult();
            }
            finally
            {
                _buildingFile.Value = previousBuild;
            }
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

        // The document now shows THIS selection for the current text, so a
        // second click on the same node is answered without parsing (see
        // IsSelectionApplied). Recorded only after a real instance parse: the
        // fallback paths above return false and must leave the old identity in
        // place, otherwise the next click would skip a parse that never
        // happened - the same trap as stamping a failed instance parse.
        if (!string.IsNullOrEmpty(instanceIdentity)) MarkSelectionApplied(instanceIdentity);

        lock (_buildLock)
        {
            _allElements.Clear();
            _byName.Clear();
            _buildingBlocks.Clear();
            _members.Clear();
            // Same rule as the other re-parse paths: the diagnostics are REPLACED
            // by SetDiagnostics below, never emptied first, so a concurrent reader
            // cannot mistake "mid-re-parse" for "this file has no problems".
            _parsedDocument = parsed;
            _document = null;
            _built = true;
            _indexOnly = false;
            _cachedTokens = null;
        }
        BuildSymbolsFromParsedDocument(parsed, CodeDocumentText);
        SetDiagnostics(CollectDiagnostics(parsed));

        // NOTE: the OTHER blocks of this file are already greyed out by the
        // PARSER, not here.
        //
        // `ParseInstanceAsync` parses one block; every other `module ... endmodule`
        // is walked by `Root.skipBlock`, which paints it
        // `ColorType.Inactivated`. An `InactivateOtherBlocks` pass lived here and
        // was a no-op: after an instance parse `Root.BuildingBlocks` holds only the
        // SELECTED block, so there was nothing to iterate. Verified by dumping the
        // buffer: the inactive spans are the parser's, and they cover the whole
        // block including the `module` / `endmodule` keywords (that keyword
        // coverage was the actual bug - see `skipBlock`).

        // The instance's own result is not the only entry that must exist: the
        // EDITOR reads the opened document through
        //   InstanceTextFile.ParsedDocument
        //     -> source.GetInstancedParsedDocument(KeyGenerator(source, name, overrides))
        // (see Data/InstanceTextFile.cs and Data/VerilogModuleInstance.cs).
        // Parsing just THIS instance registers THIS instance's key only, so an
        // instance node clicked under another parent (e.g. moduleSample's
        // parameter-overridden instance under mod2.v, or the file's own base
        // entry) still resolved to nothing and the editor showed the plain,
        // un-overridden declaration. ParseEngine registers the instance's own
        // key, and every node the tree materialises is parsed through
        // ParseInstanceItem (which registers its key the same way), so walking
        // the tree is no longer needed here.
        return true;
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
    /// Builds the hover detail lines for a parser element: its bit width, port
    /// direction / port list, function / task signature, ...
    ///
    /// <para>
    /// The editor's mouse-over hint shows this (it renders the element's
    /// <c>AppendLabel</c>); the language server has to state it as text. Only
    /// information the parser actually has is reported - anything that cannot
    /// be resolved is skipped rather than guessed.
    /// </para>
    ///
    /// <para>
    /// <b>What belongs here.</b> Only what the declaration label above the
    /// block cannot show. For a data object that is nothing: the label already
    /// carries the type, the packed range and the name.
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

            // NOTE: a data object's type and bit width are deliberately NOT
            // reported. The hover shows the parser's own declaration label
            // directly above this block, and that label already carries both
            // ("logic [7:0] aaaa") - so the trailer only repeated it. Because a
            // single newline collapses to a space in markdown, the repetition
            // read as one long line: "type: logic [7:0] bit width: 8".
            // Only what the label cannot show belongs here.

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
    /// Walks the parsed building-block tree and registers every reference site
    /// the parser recorded (<c>DataObject.DefinedReference</c> /
    /// <c>UsedReferences</c> / <c>AssignedReferences</c>), keeping the link from
    /// each reference to the declaration it resolved to.
    /// </summary>
    /// <remarks>
    /// The link is the point: a <c>DataObject</c> IS the declaration and it
    /// owns the references, so the parser has already decided which declaration
    /// a use site belongs to. Re-resolving by name at query time - which is what
    /// this used to do - loses that decision, and with it scope and cross-file
    /// resolution.
    /// </remarks>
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

        // The declaration element this object's references point at.
        //
        // It normally already exists: BuildSymbolsFromParsedDocument registers
        // one element per declared member. Creating a second one here (which is
        // what happened before) left two declaration elements for the same name
        // in the table, and the references were linked to the one the query
        // never saw - so "find references" returned nothing. Reuse the existing
        // element and only make one when the declaration is not a registered
        // member (a local variable inside a statement, say).
        //
        // The lookup must be the TABLE-ONLY one: this runs INSIDE the build
        // (BuildSymbols -> BuildSymbolsFromParsedDocument -> here), i.e. while
        // _buildLock is already held. FindDeclarationByName would call
        // EnsureBuilt, which takes that same lock again - reentrant on this
        // thread, but it re-runs BuildSymbols for a file that is only
        // INDEX-parsed (an index parse is not "built" as far as EnsureBuilt is
        // concerned), so the reference walk triggered a second, FULL parse from
        // inside the first one. That nested parse resolves cross-file names
        // through the project name spaces, which reads the declaring file's
        // ParsedDocument - and that getter builds it. Two files doing this to
        // each other therefore each held their own _buildLock and waited for
        // the other: the parallel index pass deadlocked on any two files that
        // instantiate each other.
        InMemoryElement? declaration = FindDeclarationInTable(dataObject.Name);
        if (declaration == null
            && dataObject.DefinedReference is { } definedRef && definedRef.Length > 0)
        {
            declaration = RegisterReference(
                dataObject.Name, definedRef.Index, definedRef.Length, isDeclaration: true);
        }

        // Use sites, each linked to the declaration they resolved to.
        AppendReferenceList(dataObject.Name, dataObject.UsedReferences, declaration);
        AppendReferenceList(dataObject.Name, dataObject.AssignedReferences, declaration);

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

    private void AppendReferenceList(
        string name,
        List<SystemVerilogCore.Verilog.WordReference>? references,
        InMemoryElement? declaration)
    {
        if (references == null) return;
        foreach (SystemVerilogCore.Verilog.WordReference reference in references)
        {
            if (reference == null || reference.Length <= 0) continue;
            // A declaration site also appears in AssignedReferences (a port, a
            // net with an initialiser); pointing it at itself would make the
            // declaration show up as one of its own references.
            if (declaration != null && reference.Index == declaration.Range.StartIndex) continue;
            InMemoryElement element =
                RegisterReference(name, reference.Index, reference.Length, isDeclaration: false);
            element.Declaration = declaration;
        }
    }

    private InMemoryElement RegisterReference(
        string name, int index, int length, bool isDeclaration)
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
        return element;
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
        // The tokenizer (WordPointer.FetchNext) takes the UI-free document
        // contract, so no narrowing to the editor's concrete type is needed.
        SystemVerilogCore.Documents.IVerilogTextDocument? doc =
            _parsedDocument?.VerilogDocument;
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


    public string Id { get; }
    public string? AbsolutePath { get; }
    public bool IsSystemVerilog { get; }
    // The buffer is SystemVerilogCore's (Documents.EditableTextDocument), so the
    // data layer owns it instead of this host borrowing a document type.
    private SystemVerilogCore.Documents.EditableTextDocument _codeDocument;
    public SystemVerilogCore.Documents.EditableTextDocument CodeDocument => _codeDocument;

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
        // The tokens come from the real parser's colour spans (the same palette
        // the editor paints). There used to be a second path that re-scanned the
        // text with a separate lightweight scanner; it is gone. An empty span
        // list means the parse produced no colours, and guessing them with a
        // second scanner only made the highlighting disagree with the parse.
        List<TokenInfo>? parserTokens = GetParserColorTokens();
        if (parserTokens == null || parserTokens.Count == 0)
        {
            return _cachedTokens ??= new List<TokenInfo>();
        }
        parserTokens = NormalizeTokens(parserTokens);
        _cachedTokens = parserTokens;
        return parserTokens;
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

            // An INACTIVE span COVERS what is under it.
            //
            // It is not a colour the parser assigned while reading a token; it is
            // "this whole block is not the one being shown", painted over a range
            // that is full of keywords / nets / comments. Dropping it as an
            // overlap (the rule below) made the grey-out disappear entirely, so a
            // multi-block file looked identical before and after an instance
            // click.
            if (token.Type == TokenTypes.Inactive)
            {
                DropCovered(result, token);
                result.Add(token);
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
    /// Removes (or trims) the already-emitted tokens that
    /// <paramref name="cover"/> overlaps, so an overriding span can be emitted
    /// without breaking the "no overlap" rule.
    /// </summary>
    /// <remarks>
    /// Used by an inactive span, which is painted over a whole building block: it
    /// overlaps every token inside it. A token that starts before the cover and
    /// runs into it is TRIMMED rather than dropped, so the code before the block
    /// keeps its colour.
    /// </remarks>
    private static void DropCovered(List<TokenInfo> emitted, TokenInfo cover)
    {
        for (int i = emitted.Count - 1; i >= 0; i--)
        {
            TokenInfo existing = emitted[i];
            if (existing.End <= cover.Start) break;     // emitted is sorted
            if (existing.Start >= cover.End) continue;  // after the cover

            if (existing.Start < cover.Start)
            {
                // keep the part before the cover
                emitted[i] = new TokenInfo
                {
                    Start = existing.Start,
                    End = cover.Start,
                    Type = existing.Type,
                };
                continue;
            }

            emitted.RemoveAt(i);
        }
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
        // An INACTIVE span is not a competing colour, it is a cover: it paints
        // over a whole building block. It must sort FIRST so its range is
        // emitted before the tokens inside it, which DropCovered then removes.
        // Sorting it last (the `_ => 12` fallback) made every span inside the
        // block win the "same start" tie and the cover was dropped as an
        // overlap - the grey-out silently disappeared.
        TokenTypes.Inactive => -1,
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
        // A block the document is NOT being shown as: greyed out. Mapping this
        // to "reference" (what the catch-all used to do) made the other modules
        // of a multi-block file look exactly like the selected one, so the user
        // could not tell which block the click had parsed as.
        SystemVerilogCore.Documents.VerilogColorType.Inactivated => TokenTypes.Inactive,
        // Anything else (Normal) is a plain reference: the default foreground,
        // never teal.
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
        return FindDeclarationInTable(name);
    }

    /// <summary>
    /// The same lookup as <see cref="FindDeclarationByName"/>, but <b>without</b>
    /// building the file first.
    /// </summary>
    /// <remarks>
    /// <b>Callers inside a build must use this one.</b>
    /// <see cref="FindDeclarationByName"/> goes through <see cref="EnsureBuilt"/>,
    /// which takes <c>_buildLock</c> and - for a file that is only INDEX parsed -
    /// re-runs <see cref="BuildSymbols"/>. Called from the reference walk that
    /// runs at the END of <see cref="BuildSymbols"/>, that re-entered the build:
    /// the index parse promoted itself to a full parse, which resolves cross-file
    /// names through the project name spaces, which reads the declaring file's
    /// <see cref="ParsedDocument"/> getter, which builds that file. Two files
    /// instantiating each other then each held their own <c>_buildLock</c> and
    /// waited for the other - an ABBA deadlock that hung the whole index pass.
    /// </remarks>
    private InMemoryElement? FindDeclarationInTable(string name)
    {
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

    /// <summary>
    /// The declaration element this reference actually resolved to during the
    /// parse, or null for a declaration site and for an unresolved reference.
    /// </summary>
    /// <remarks>
    /// This is the link the parser already made: a
    /// <see cref="SystemVerilogCore.Verilog.DataObjects.DataObject"/> owns its
    /// <c>UsedReferences</c> / <c>AssignedReferences</c>, so the reference and
    /// its declaration are two ends of one object. Recording it here is what
    /// keeps <c>textDocument/definition</c> and
    /// <c>textDocument/references</c> on the same data the parser produced
    /// (the same data <c>ConnectionCheck</c> traces). It used to be dropped,
    /// and every query re-resolved by NAME - which is wrong for the reasons
    /// the parser exists to get right: two signals may share a name in
    /// different scopes, and a name may resolve to a declaration in another
    /// file.
    /// </remarks>
    internal InMemoryElement? Declaration { get; set; }

    public SystemVerilogRange? DefinitionRange => Range;

    public ISystemVerilogBuildingBlock? Owner => _ownerBlock;

    public ISystemVerilogFile? File => _file;

    /// <summary>
    /// The declaration this reference resolved to, or this element itself when
    /// it is a declaration. Null when the parser could not resolve the name.
    /// </summary>
    public ISystemVerilogNamedElement? ResolveDeclaration()
    {
        if (!IsReference) return this;
        return Declaration;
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


    public ISystemVerilogBuildingBlock? Owner => null;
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

    // NOTE: `AutocompleteItems` used to be here, building a candidate list from
    // the members. Nothing read it (the completion path goes through
    // CompletionProvider and the parser's name spaces), so the contract member
    // and both implementations were removed.

    public IReadOnlyList<SystemVerilogAutocompleteItem> AutocompleteItems
    {
        get
        {
            InMemoryFile mem = (InMemoryFile)File!;
            List<SystemVerilogAutocompleteItem> items = new();
            foreach (ISystemVerilogNamedElement member in mem.Members)
            {
                items.Add(new SystemVerilogAutocompleteItem(member.Name, SystemVerilogAutocompleteItemKind.Unknown));
            }
            return items;
        }
    }
}
