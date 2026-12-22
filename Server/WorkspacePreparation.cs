using System;
using System.Threading;

namespace SystemVerilogLanguageServer.Server;

/// <summary>
/// How far the workspace preparation has got.
/// </summary>
/// <remarks>
/// <b>One state for the session, not one per project.</b> Every request would
/// have to ask "which project is still preparing" if the state were per project,
/// and the answer would not change what the request does: the tree is answered
/// from whatever files are registered, and the analysis waits for the whole
/// workspace either way.
/// </remarks>
internal enum WorkspacePreparationState
{
    /// <summary>Nothing has started (no roots, or <c>initialize</c> not reached yet).</summary>
    NotStarted,

    /// <summary>Reading the workspace folders from disk.</summary>
    Scanning,

    /// <summary>Building the building-block index (names only, bodies skipped).</summary>
    Indexing,

    /// <summary>Parsing the bodies in the background.</summary>
    Parsing,

    /// <summary>Everything the session is going to do at startup has finished.</summary>
    Ready,

    /// <summary>
    /// The scan threw. The files that were registered before the failure are
    /// usable, so requests are answered from them - a failed scan is not a failed
    /// session.
    /// </summary>
    Failed,
}

/// <summary>
/// Tracks the workspace preparation and lets a request wait for it.
///
/// <para>
/// <b>Why this exists.</b> <c>initialize</c> used to scan and index the whole
/// workspace before answering, so a large checkout blocked the response for
/// minutes. The extension gives <c>initialize</c> 120 seconds and then drops the
/// session, so the RTL Hierarchy stayed empty and nothing said why. The work
/// still has to happen - it just must not happen inside the handshake.
/// </para>
///
/// <para>
/// <b>Nothing is refused.</b> A request that arrives during preparation is
/// answered from what is registered (which is what the tree already does: it
/// answers from the current parse and pushes the real level afterwards). Only
/// the whole-design analysis waits, because a partial compile list is a wrong
/// answer rather than a slow one - and even that gives up on a timeout.
/// </para>
/// </summary>
internal sealed class WorkspacePreparation
{
    private readonly object _lock = new();
    private readonly ManualResetEventSlim _settled = new(false);

    private WorkspacePreparationState _state = WorkspacePreparationState.NotStarted;
    private int _fileCount;
    private int _indexedCount;
    private int _parsedCount;

    /// <summary>The current state.</summary>
    internal WorkspacePreparationState State
    {
        get { lock (_lock) return _state; }
    }

    /// <summary>How many files the scan registered.</summary>
    internal int FileCount
    {
        get { lock (_lock) return _fileCount; }
    }

    /// <summary>How many files have an index parse.</summary>
    internal int IndexedCount
    {
        get { lock (_lock) return _indexedCount; }
    }

    /// <summary>How many files have a full parse.</summary>
    internal int ParsedCount
    {
        get { lock (_lock) return _parsedCount; }
    }

    /// <summary>
    /// True once the preparation has settled (either <see cref="WorkspacePreparationState.Ready"/>
    /// or <see cref="WorkspacePreparationState.Failed"/>).
    /// </summary>
    internal bool IsSettled
    {
        get
        {
            lock (_lock)
            {
                return _state is WorkspacePreparationState.Ready
                    or WorkspacePreparationState.Failed;
            }
        }
    }

    /// <summary>
    /// Moves to <paramref name="state"/> and wakes anyone waiting when the state
    /// is a settled one.
    /// </summary>
    /// <returns>True when the state actually changed.</returns>
    internal bool SetState(WorkspacePreparationState state)
    {
        lock (_lock)
        {
            if (_state == state) return false;
            _state = state;
            if (state is WorkspacePreparationState.Ready or WorkspacePreparationState.Failed)
            {
                _settled.Set();
            }
            return true;
        }
    }

    /// <summary>Records the scan's counts.</summary>
    internal void SetCounts(int files, int indexed, int parsed)
    {
        lock (_lock)
        {
            _fileCount = files;
            _indexedCount = indexed;
            _parsedCount = parsed;
        }
    }

    /// <summary>Records how many files have an index parse.</summary>
    internal void SetIndexedCount(int indexed)
    {
        lock (_lock) { _indexedCount = indexed; }
    }

    /// <summary>Records how many files have a full parse.</summary>
    internal void SetParsedCount(int parsed)
    {
        lock (_lock) { _parsedCount = parsed; }
    }

    /// <summary>
    /// Waits until the preparation settles, or the timeout / token gives up.
    /// </summary>
    /// <returns>
    /// True when it settled; false on timeout or cancellation (the caller then
    /// answers from what is registered and reports it as incomplete).
    /// </returns>
    /// <remarks>
    /// <b>A timeout is mandatory.</b> Waiting without one turns "the menu row is
    /// slow" into "the menu row never returns", and the user has no way to tell
    /// the two apart. A partial answer that says it is partial is the better
    /// failure.
    /// </remarks>
    internal bool WaitForSettled(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (IsSettled) return true;

        try
        {
            return _settled.Wait(timeout, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Wakes anyone waiting, as a failure (used when the caller gives up because
    /// the design changed under it).
    /// </summary>
    /// <remarks>
    /// An edit during preparation means "ready" may never arrive: the workspace
    /// keeps changing. Releasing the wait with <c>Failed</c> is what lets the
    /// analysis answer from what it has instead of blocking on a state that is no
    /// longer meaningful.
    /// </remarks>
    internal void ReleaseWaiters()
    {
        lock (_lock)
        {
            if (_state is WorkspacePreparationState.Ready
                or WorkspacePreparationState.Failed)
            {
                return;
            }
            _state = WorkspacePreparationState.Failed;
            _settled.Set();
        }
    }
}
