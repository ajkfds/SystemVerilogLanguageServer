using System;
using System.Threading.Tasks;
using SystemVerilogLanguageServer.Server;

namespace SystemVerilogLanguageServer;

/// <summary>
/// The standalone language-server executable.
///
/// <para>
/// <b>This is a thin shell.</b> The transports, the message loop, the selftest
/// and the generators all live in <c>Server/LspServerHost.cs</c> /
/// <c>LspServerSelfTest.cs</c> / <c>LspManifestTools.cs</c>, so
/// <c>SystemVerilogLanguageServerWrapper</c> can run the same code with its own
/// configuration instead of forking the server. Nothing here changes what the
/// executable does: every branch parses the same arguments and calls the same
/// implementation with default options.
/// </para>
/// </summary>
internal static class Program
{
    private static async Task Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--selftest")
        {
            await LspServerSelfTest.RunAsync();
            return;
        }

        // Rewrites (or verifies) the VS Code menu contributions the plugin's
        // HierarchyMenuCatalog defines.
        //
        // VS Code reads `contributes` once, when the extension loads, and offers
        // no API to add a context-menu row at run time - so a C#-defined row
        // only reaches the menu if package.json already declares it. This
        // command is what keeps the two in step; before it existed the JSON was
        // printed and pasted in by hand, and a forgotten paste was invisible
        // (the server was current while the menu silently showed old rows).
        if (args.Length > 0
            && (args[0] == "--write-hierarchy-menu-manifest"
                || args[0] == "--check-hierarchy-menu-manifest"))
        {
            Environment.ExitCode = LspManifestTools.RunHierarchyMenuManifest(
                args.Length > 1 ? args[1] : null,
                write: args[0] == "--write-hierarchy-menu-manifest");
            // Without this return the process falls through to the LSP loop and
            // blocks on stdin, so a caller that does not redirect stdin (an
            // interactive terminal, a build step, the scripts under
            // vscode-extension/scripts) hangs after the "[ok]" lines instead of
            // exiting. Every other CLI branch below returns for the same reason.
            return;
        }

        // Generates (or verifies) the TextMate grammar the extension uses to
        // colour hover code blocks. The colours and words come from the plugin,
        // so the VS Code hover cannot drift from the editor's mouse-over hint.
        if (args.Length > 0
            && (args[0] == "--write-hover-grammar" || args[0] == "--check-hover-grammar"))
        {
            Environment.ExitCode = LspManifestTools.RunHoverGrammar(
                args.Length > 1 ? args[1] : null,
                write: args[0] == "--write-hover-grammar");
            return;
        }

        // Prints the manifest as standalone JSON (diagnostics only; the
        // committed package.json is written by --write-hierarchy-menu-manifest).
        if (args.Length > 0 && args[0] == "--hierarchy-menu-manifest")
        {
            Environment.ExitCode = LspManifestTools.RunPrintHierarchyMenuManifest();
            return;
        }

        // Debugging transport: `--port <n>` makes the server listen on the
        // loopback interface instead of using stdin/stdout. The extension then
        // connects to that port (see SVLSP_SERVER_PORT in extension.js), which
        // lets the C# debugger launch this process directly while the
        // extension host runs in parallel (F5 in RtlEditor2.code-workspace).
        int port = ParsePortArgument(args);
        if (port > 0)
        {
            await LspServerHost.RunTcpServerAsync(port);
            return;
        }

        await LspServerHost.RunStdioAsync();
    }

    /// <summary>
    /// Reads <c>--port &lt;n&gt;</c> / <c>--port=&lt;n&gt;</c> from the command line.
    /// Returns 0 when the server should speak LSP over stdin/stdout (the
    /// default, used by the packaged extension).
    /// </summary>
    private static int ParsePortArgument(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--port" && i + 1 < args.Length &&
                int.TryParse(args[i + 1], out int separated) && separated > 0)
            {
                return separated;
            }
            if (arg.StartsWith("--port=", StringComparison.Ordinal) &&
                int.TryParse(arg.Substring("--port=".Length), out int inline) && inline > 0)
            {
                return inline;
            }
        }
        return 0;
    }
}
