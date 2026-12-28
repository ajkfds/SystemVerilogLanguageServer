using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SystemVerilogLanguageServer.Server;

/// <summary>
/// The <c>--selftest</c> smoke test, as a library entry point.
///
/// <para>
/// <b>Why this was extracted.</b> The packaging scripts run the <b>exact
/// bytes</b> that will ship to prove the server answers LSP requests; if the
/// bundled copy is stale or incomplete, every feature silently does nothing
/// (the extension spawns a server that cannot start). That check must work for
/// a wrapper as well as for the standalone executable, so it lives here instead
/// of in <c>Program.cs</c>.
/// </para>
/// </summary>
public static class LspServerSelfTest
{
    /// <summary>
    /// Drives the LSP handler with a tiny synthetic session:
    /// <c>initialize</c>, <c>textDocument/didOpen</c>, then
    /// <c>textDocument/definition</c> and <c>textDocument/documentSymbol</c>.
    /// Writes the resulting JSON responses to <see cref="Console.Out"/> so the
    /// caller can grep them (the packaging scripts look for
    /// <c>semanticTokensProvider</c>).
    /// </summary>
    /// <param name="options">Server configuration. Null means "defaults".</param>
    public static async Task RunAsync(LspServerOptions? options = null)
    {
        options ??= new LspServerOptions();

        InMemorySystemVerilogCore core = new();
        // <b>The same project-settings hook a real session installs.</b> The
        // self test exists to prove the bytes that ship can answer, so it has to
        // run the configuration the host would run: a wrapper's project settings
        // (annotation separators, system task names) change how files parse, and
        // a self test that skipped them could pass while the shipped server
        // fails on the very same input.
        core.ConfigureProjectSettings = options.ConfigureProjectSettings;
        LspHandler handler = new(core) { Options = options };
        using MemoryStream output = new();
        await using StreamWriter writer = new(output, leaveOpen: true);

        // Wrap our hand-rolled writer around the memory stream.
        LspStreamWriter lspWriter = new(output);

        // 1) initialize
        {
            const string json = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"capabilities\":{}}}";
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            JsonElement parameters = root.GetProperty("params");
            object? result = handler.TryHandleRequest("initialize", parameters, CancellationToken.None, out var r) ? r : null;
            await lspWriter.WriteMessageAsync(new LspMessage { Id = 1, Result = result }, CancellationToken.None);
        }

        // 2) didOpen
        {
            const string json = "{\"jsonrpc\":\"2.0\",\"method\":\"textDocument/didOpen\",\"params\":{\"textDocument\":{\"uri\":\"file:///tmp/foo.sv\",\"languageId\":\"systemverilog\",\"text\":\"module foo; endmodule\"}}}";
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement parameters = doc.RootElement.GetProperty("params");
            handler.TryHandleNotification("textDocument/didOpen", parameters, CancellationToken.None);
        }

        // 3) definition
        {
            const string json = "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"textDocument/definition\",\"params\":{\"textDocument\":{\"uri\":\"file:///tmp/foo.sv\"},\"position\":{\"line\":0,\"character\":7}}}";
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement parameters = doc.RootElement.GetProperty("params");
            object? result = handler.TryHandleRequest("textDocument/definition", parameters, CancellationToken.None, out var r) ? r : null;
            await lspWriter.WriteMessageAsync(new LspMessage { Id = 2, Result = result }, CancellationToken.None);
        }

        // 4) documentSymbol
        {
            const string json = "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"textDocument/documentSymbol\",\"params\":{\"textDocument\":{\"uri\":\"file:///tmp/foo.sv\"}}}";
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement parameters = doc.RootElement.GetProperty("params");
            object? result = handler.TryHandleRequest("textDocument/documentSymbol", parameters, CancellationToken.None, out var r) ? r : null;
            await lspWriter.WriteMessageAsync(new LspMessage { Id = 3, Result = result }, CancellationToken.None);
        }

        output.Position = 0;
        using StreamReader reader = new(output);
        string all = await reader.ReadToEndAsync();
        await Console.Out.WriteAsync(all);
    }
}
