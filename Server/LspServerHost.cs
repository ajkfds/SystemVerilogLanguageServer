using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SystemVerilogLanguageServer.Server;

/// <summary>
/// The LSP transports and the message loop, as a library entry point.
///
/// <para>
/// <b>Why this was extracted.</b> The loop lived in <c>Program.cs</c>, so the
/// only way to run a language server was to execute that one binary. A wrapper
/// (<c>SystemVerilogLanguageServerWrapper</c>) has to start the <b>same</b> loop
/// after installing its own configuration and menu rows; duplicating the loop
/// would be a second server implementation that drifts. This type is the seam:
/// it takes a stream pair (or a port) plus
/// <see cref="LspServerOptions"/>, and nothing else changed.
/// </para>
///
/// <para>
/// The standalone executable still behaves exactly as before: it parses the
/// same command line and calls these methods with default options.
/// </para>
/// </summary>
public static class LspServerHost
{
    /// <summary>
    /// Serves one LSP session over <paramref name="input"/> / <paramref name="output"/>
    /// (stdin/stdout, or a socket's stream).
    /// </summary>
    /// <param name="input">Where requests are read from.</param>
    /// <param name="output">Where responses and notifications are written.</param>
    /// <param name="options">Server configuration. Null means "defaults".</param>
    /// <param name="cancellationToken">Stops the loop.</param>
    public static async Task RunLoopAsync(
        Stream input,
        Stream output,
        LspServerOptions? options,
        CancellationToken cancellationToken)
    {
        options ??= new LspServerOptions();

        InMemorySystemVerilogCore core = new();
        // The background hierarchy walk parses the design below a clicked node,
        // so it is turned on only here - for a real session with a client that
        // redraws as the levels land. A headless host (the test suite, a
        // one-shot command) leaves it off so its parse results stay stable.
        // See InMemorySystemVerilogCore.BackgroundHierarchyWalkEnabled.
        //
        // It is a setting because phase 2 is speculative work: a user on a very
        // large design may prefer every level to be parsed only when expanded.
        // Phase 1 (the level actually clicked) always runs, so turning this off
        // costs latency, never correctness.
        core.BackgroundHierarchyWalkEnabled = options.BackgroundHierarchyWalk;
        LspHandler handler = new(core) { Options = options };
        // The host's own menu rows (a wrapper's settings) are installed before
        // the first request can arrive, so the very first rtl/hierarchyMenu
        // already lists them.
        handler.InstallMenuContribution();
        // The host's hierarchy-analysis hook: it runs the SERVER's walk (see
        // LspServerOptions.HierarchyAnalysis), so a contributed row never scans
        // the design a second time.
        handler.InstallHierarchyAnalysis();
        // The per-project settings hook, installed before any project can be
        // created so the very first parse already sees the host's tables.
        core.ConfigureProjectSettings = options.ConfigureProjectSettings;
        LspStreamReader reader = new(input);
        LspStreamWriter writer = new(output);

        // Server-initiated notifications (publishDiagnostics, rtl/log) are
        // pushed from two places now: the message loop and the log pump's timer
        // thread. LspStreamWriter serialises its own writes, so a frame can never
        // be interleaved with another - see its remarks.
        handler.NotificationSender =
            (msg) => writer.WriteMessageAsync(msg, cancellationToken).GetAwaiter().GetResult();
        // Nothing is logged until the client asks for the tail (rtl/log/enable),
        // so a session that never opens the log pays one volatile read per call.
        handler.StartLogPump(cancellationToken);

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                string? json = await reader.ReadMessageAsync(cancellationToken);
                if (json == null)
                {
                    break;
                }

                LspMessage? message;
                try
                {
                    message = JsonSerializer.Deserialize<LspMessage>(json);
                }
                catch (JsonException ex)
                {
                    await WriteErrorAsync(writer, null, -32700, $"Parse error: {ex.Message}", cancellationToken);
                    continue;
                }
                if (message == null || message.Method == null) continue;

                bool isRequest = message.Id != null;
                try
                {
                    JsonElement parameters = message.Params is JsonElement p
                        ? p
                        : default;

                    if (isRequest)
                    {
                        // <b>Requests run CONCURRENTLY; the loop keeps reading.</b>
                        //
                        // A handler used to be called inline, so the whole
                        // session stopped until it returned: a click's parse
                        // (which can be a second on a large module) blocked
                        // every other command - hover, the tree listing, even
                        // another click. Measured as "while parsing, no other
                        // command is accepted".
                        //
                        // The handlers are already written for this: they take
                        // the semaphores they need and the writer serialises its
                        // own frames, so two answers can never interleave. What
                        // must stay ORDERED is notifications (didChange before
                        // the parse that reads it), and those are still handled
                        // inline below - only requests are dispatched.
                        //
                        // `initialize` is the one exception: nothing may run
                        // before it answered, and the client does not send
                        // anything else until it has.
                        if (message.Method == "initialize" || message.Method == "shutdown")
                        {
                            object? initResult = Invoke(handler, message.Method, parameters, cancellationToken);
                            await writer.WriteMessageAsync(new LspMessage
                            {
                                Id = message.Id,
                                Result = initResult,
                            }, cancellationToken);
                        }
                        else
                        {
                            // Not awaited: the next message is read immediately.
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    object? result = Invoke(handler, message.Method, parameters, cancellationToken);
                                    await writer.WriteMessageAsync(new LspMessage
                                    {
                                        Id = message.Id,
                                        Result = result,
                                    }, cancellationToken).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException)
                                {
                                    // shutting down: the client is gone
                                }
                                catch (Exception ex)
                                {
                                    options.WriteLog($"error handling {message.Method}: {ex}");
                                    await WriteErrorAsync(writer, message.Id, -32603,
                                        $"Internal error: {ex.Message}", cancellationToken).ConfigureAwait(false);
                                }
                            }, cancellationToken);
                        }
                    }
                    else
                    {
                        if (!handler.TryHandleNotification(message.Method, parameters, cancellationToken))
                        {
                            // Unknown notification: ignore (LSP clients treat
                            // this as a no-op).
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Log the full stack: the client only sees the message, and a
                    // silent internal error (e.g. in initialize) leaves the whole
                    // extension without a session (the tree view stays empty).
                    options.WriteLog($"error handling {message.Method}: {ex}");
                    if (isRequest)
                    {
                        await WriteErrorAsync(writer, message.Id, -32603, $"Internal error: {ex.Message}", cancellationToken);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // graceful shutdown
        }
    }

    /// <summary>
    /// Runs one request handler and returns its result.
    /// </summary>
    /// <remarks>
    /// Shared by the inline path (<c>initialize</c> / <c>shutdown</c>, which
    /// must be answered before anything else runs) and the concurrent path, so
    /// the two cannot drift in how they report an unknown method.
    /// </remarks>
    private static object? Invoke(
        LspHandler handler, string method, JsonElement parameters, CancellationToken cancellationToken)
    {
        return handler.TryHandleRequest(method, parameters, cancellationToken, out var result)
            ? result
            : throw new InvalidOperationException($"Method not found: {method}");
    }

    /// <summary>
    /// Listens on the loopback interface and serves LSP sessions over TCP.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Used for debugging: the extension connects to the port instead of
    /// spawning the server, so the C# debugger can launch this process directly
    /// (F5 in RtlEditor2.code-workspace starts both the extension host and the
    /// server).
    /// </para>
    /// <para>
    /// Every accepted connection is served CONCURRENTLY, one task each.
    /// Awaiting the loop inline (the earlier shape) served exactly one session
    /// at a time, so a connection that was accepted but then went quiet -
    /// typically the socket of an extension host that has already been replaced
    /// by "Developer: Reload Window" - starved every later one. The new client's
    /// TCP connect succeeded (the backlog accepted it) but its initialize was
    /// never read, so the extension reported "request timed out: initialize" and
    /// the RTL Hierarchy stayed empty with no server-side message at all.
    /// </para>
    /// </remarks>
    public static async Task RunTcpServerAsync(int port, LspServerOptions? options = null)
    {
        options ??= new LspServerOptions();

        TcpListener listener = new(IPAddress.Loopback, port);
        try
        {
            listener.Start();
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            // The port is taken - almost always by a previous debug session
            // whose server is still running, or by a stale process from an
            // earlier F5. Throwing here would end the C# session with a raw
            // stack trace, and the extension would then quietly fall back to
            // spawning the bundled server: the session looks alive but no C#
            // breakpoint can bind, which is the hardest failure to diagnose.
            // Say what happened and what to do instead.
            options.WriteLog(
                $"could not listen on 127.0.0.1:{port}: {ex.Message}");
            options.WriteLog(
                "another process (a previous debug session?) is using the port. " +
                "Stop it, or launch with a different --port and set SVLSP_SERVER_PORT to the same value.");
            throw;
        }
        options.WriteLog($"listening for an LSP client on 127.0.0.1:{port}");

        using CancellationTokenSource cts = new();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        List<Task> sessions = new();
        try
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient tcp = await listener.AcceptTcpClientAsync(cts.Token);
                tcp.NoDelay = true;
                options.WriteLog("LSP client connected");
                sessions.Add(Task.Run(async () =>
                {
                    try
                    {
                        using (tcp)
                        using (NetworkStream stream = tcp.GetStream())
                        {
                            await RunLoopAsync(stream, stream, options, cts.Token);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // graceful shutdown
                    }
                    catch (Exception ex)
                    {
                        // One broken session must not take the listener down:
                        // the extension reconnects after a Reload Window.
                        options.WriteLog("LSP session failed: " + ex.Message);
                    }
                    finally
                    {
                        options.WriteLog("LSP client disconnected");
                    }
                }, cts.Token));
                // Drop the finished ones so the list cannot grow unbounded.
                sessions.RemoveAll(t => t.IsCompleted);
            }
        }
        catch (OperationCanceledException)
        {
            // graceful shutdown
        }
        finally
        {
            listener.Stop();
            // Sessions still running are reading their sockets; cancelling the
            // token makes them return. Do not await them: a client that never
            // closes its socket would keep the process alive after Ctrl+C.
            cts.Cancel();
        }
    }

    /// <summary>
    /// Serves one LSP session over the process's stdin / stdout (the default
    /// transport).
    /// </summary>
    public static async Task RunStdioAsync(LspServerOptions? options = null)
    {
        // The LSP server speaks JSON-RPC over stdin/stdout. We avoid the
        // Console helper on purpose: the LSP client expects raw bytes, not
        // the .NET console encoding-aware wrappers, and writing to Console
        // can interleave with logging.
        Stream input = Console.OpenStandardInput();
        Stream output = Console.OpenStandardOutput();

        using CancellationTokenSource cts = new();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        await RunLoopAsync(input, output, options, cts.Token);
    }

    private static async Task WriteErrorAsync(
        LspStreamWriter writer,
        object? id,
        int code,
        string message,
        CancellationToken cancellationToken)
    {
        await writer.WriteMessageAsync(new LspMessage
        {
            Id = id,
            Error = new LspError
            {
                Code = code,
                Message = message,
            },
        }, cancellationToken);
    }
}
