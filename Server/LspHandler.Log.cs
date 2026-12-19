using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SystemVerilogCore;

namespace SystemVerilogLanguageServer.Server;

/// <summary>
/// <c>rtl/log</c> - the live log tail pushed to the client.
///
/// <para>
/// <b>Why a push and not a request.</b> The log exists to be watched while
/// something happens (a workspace parse, a hierarchy walk). A client that polled
/// would either lag behind or flood the server; a push delivers the lines as they
/// are written, and costs nothing while nothing is being logged.
/// </para>
///
/// <para>
/// <b>Why the server drains and not the parser.</b>
/// <see cref="Global.AppendLog(string, LogColor)"/> is a lock-free enqueue so the
/// parser is never blocked by logging. Draining, serialising and writing to the
/// client all happen on a <b>background timer</b> owned by this class, so a slow
/// or disconnected client can never stall a parse - the queue simply fills up and
/// drops its oldest lines.
/// </para>
///
/// <para>
/// <b>Batching.</b> One tick sends at most
/// <see cref="MaxLinesPerTick"/> lines in one notification. A burst (a workspace
/// parse writing thousands of lines) therefore arrives as a few messages instead
/// of thousands, and the next tick catches up.
/// </para>
/// </summary>
public sealed partial class LspHandler
{
    /// <summary>How often waiting lines are pushed.</summary>
    /// <remarks>
    /// 120 ms: fast enough that a live tail reads as "real time", slow enough that
    /// a burst collapses into a few messages instead of one per line.
    /// </remarks>
    private static readonly TimeSpan LogFlushInterval = TimeSpan.FromMilliseconds(120);

    /// <summary>How many lines one tick may push.</summary>
    /// <remarks>
    /// Bounded so one notification stays small. A backlog larger than this is
    /// flushed over the next few ticks; the queue is capped by
    /// <see cref="Global.Capacity"/>, so it cannot grow without bound in the
    /// meantime.
    /// </remarks>
    private const int MaxLinesPerTick = 400;

    /// <summary>
    /// Set once <see cref="StartLogPump"/> ran, so a second call is a no-op.
    /// </summary>
    private int _logPumpStarted;

    /// <summary>
    /// Set when the client asked for the log tail (see
    /// <c>rtl/log/enable</c>). While false nothing is pushed, so a host that
    /// never opens the log pays nothing.
    /// </summary>
    private volatile bool _logPumpEnabled;

    /// <summary>
    /// Starts the background pump. Called once by the host after
    /// <see cref="NotificationSender"/> is wired.
    /// </summary>
    /// <remarks>
    /// <b>The pump is not the message loop.</b> It runs on a timer thread and only
    /// writes through <see cref="NotificationSender"/>, which the host implements
    /// with its own lock - so a push can never interleave with a response that is
    /// half written. Nothing else here touches handler state, which is what keeps
    /// this safe against the LSP loop running concurrently.
    /// </remarks>
    internal void StartLogPump(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _logPumpStarted, 1) != 0) return;

        // Collection starts here, not when the client asks: the interesting lines
        // (the workspace scan, the first parses) happen during initialize, long
        // before anyone opens the log. Waiting for the client would mean the log
        // is always empty exactly when it is most useful. The queue is capped by
        // Global.Capacity, so keeping the recent past costs a bounded buffer.
        Global.Enabled = true;

        // A DEDICATED THREAD, not the thread pool.
        //
        // This used to be `Task.Run` + `await Task.Delay`. That looks equivalent
        // and is not: during `initialize` the workspace parse saturates every
        // core, and a thread-pool timer callback has to be SCHEDULED before it can
        // flush. Measured on a 120-file workspace: the first 105 lines arrived at
        // +246 ms, then NOTHING for 2091 ms, and the rest landed in one burst as
        // the parse finished - exactly the reported "it all appears at the end".
        // The lines were queued the whole time; the pump simply had no thread to
        // run on.
        //
        // A dedicated thread costs one thread for the session and is unaffected by
        // pool starvation, so the tail keeps arriving while the parse runs. It is
        // background so it cannot keep the process alive.
        Thread pump = new(() =>
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    // Blocks this thread only. No continuation, no pool hop, so
                    // the wake-up does not depend on the pool having a free slot.
                    if (cancellationToken.WaitHandle.WaitOne(LogFlushInterval)) return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }


                try
                {
                    FlushLogTail();
                }
                catch (Exception)
                {
                    // A failing push must not kill the pump: the next tick retries
                    // with whatever accumulated since.
                }
            }
        })
        {
            IsBackground = true,
            // Named so a stack dump / profiler shows what this thread is for.
            Name = "SystemVerilog log pump",
        };
        pump.Start();
    }

    /// <summary>
    /// Turns the log tail on or off. Params:
    /// <c>{ "enabled": true }</c>.
    /// </summary>
    /// <remarks>
    /// The client enables it when the user opens the log view, so a session that
    /// never looks at the log neither pushes nor accumulates. Disabling also
    /// clears the queue, so re-enabling starts from "now" instead of replaying a
    /// stale burst.
    /// </remarks>
    private object? HandleLogEnable(System.Text.Json.JsonElement parameters, CancellationToken cancellationToken)
    {
        bool enabled = !parameters.TryGetProperty("enabled", out System.Text.Json.JsonElement prop)
            || prop.ValueKind != System.Text.Json.JsonValueKind.False;

        // The buffer size is the host's setting, so it arrives with the switch
        // rather than being a constant here: a user on a large design may want
        // more history than a user on a laptop.
        if (parameters.TryGetProperty("capacity", out System.Text.Json.JsonElement capacityProp)
            && capacityProp.ValueKind == System.Text.Json.JsonValueKind.Number
            && capacityProp.TryGetInt32(out int capacity))
        {
            Global.Capacity = capacity;
        }

        _logPumpEnabled = enabled;
        // The switch turns COLLECTION off too, not just the push: a user who
        // turned the log off should get the buffer's memory back, and a disabled
        // sink is one volatile read at the call site.
        Global.Enabled = enabled;
        if (!enabled) Global.Clear();

        return new { enabled, dropped = Global.Dropped, capacity = Global.Capacity };
    }

    /// <summary>
    /// Pushes whatever is waiting, as one notification.
    /// </summary>
    /// <remarks>
    /// The <c>color</c> of each line is the camelCase name of
    /// <see cref="LogColor"/> - a semantic token, not a colour - so the client
    /// maps it onto its own palette. <c>time</c> is Unix milliseconds, captured
    /// when the line was WRITTEN (see <see cref="LogEntry"/>), so a batch flushed
    /// later still shows when each thing happened.
    /// </remarks>
    private void FlushLogTail()
    {
        if (!_logPumpEnabled) return;

        Action<LspMessage>? sender = NotificationSender;
        if (sender == null) return;
        if (Global.Count == 0) return;

        List<LogEntry> entries = new(MaxLinesPerTick);
        if (Global.Drain(entries, MaxLinesPerTick) == 0) return;

        List<LogLineDto> lines = new(entries.Count);
        foreach (LogEntry entry in entries)
        {
            lines.Add(new LogLineDto
            {
                Message = entry.Message,
                Color = ColorName(entry.Color),
                Time = entry.TimeMilliseconds,
            });
        }

        sender(new LspMessage
        {
            Method = "rtl/log",
            Params = new LogTailParams
            {
                Lines = lines,
                Dropped = Global.Dropped,
            },
        });
    }

    /// <summary>
    /// Runs one flush immediately.
    /// </summary>
    /// <remarks>
    /// The pump is a timer, so a test cannot wait for it without a sleep that is
    /// both slow and flaky. This exposes the same one-shot the pump runs, which
    /// is the only thing a test needs: <b>what</b> is pushed, not <b>when</b>.
    /// </remarks>
    internal void FlushLogTailForTest() => FlushLogTail();

    /// <summary>
    /// The camelCase wire name of <paramref name="color"/>.
    /// </summary>
    /// <remarks>
    /// Derived mechanically from the member name so there is no hand-written
    /// spelling list to fall out of step with the enum - the same rule
    /// <c>BuildToneTable</c> follows for the palette.
    /// </remarks>
    private static string ColorName(LogColor color)
    {
        string name = color.ToString();
        return char.ToLowerInvariant(name[0]) + name.Substring(1);
    }
}

/// <summary>Body of the <c>rtl/log</c> notification.</summary>
public sealed class LogTailParams
{
    /// <summary>The lines written since the previous push, oldest first.</summary>
    [JsonPropertyName("lines")]
    public List<LogLineDto> Lines { get; set; } = new();

    /// <summary>
    /// How many lines have been dropped because the queue was full, in total for
    /// this session. The client shows it once rather than repeating it per line.
    /// </summary>
    [JsonPropertyName("dropped")]
    public long Dropped { get; set; }
}

/// <summary>One line of the <c>rtl/log</c> tail.</summary>
public sealed class LogLineDto
{
    /// <summary>The text. Never markup: the client escapes it.</summary>
    [JsonPropertyName("message")]
    public string Message { get; set; } = "";

    /// <summary>
    /// The camelCase name of <see cref="LogColor"/> (<c>debug</c>, <c>info</c>,
    /// <c>success</c>, <c>warning</c>, <c>error</c>, <c>muted</c>).
    /// </summary>
    [JsonPropertyName("color")]
    public string Color { get; set; } = "info";

    /// <summary>Unix milliseconds, captured when the line was written.</summary>
    [JsonPropertyName("time")]
    public long Time { get; set; }
}
