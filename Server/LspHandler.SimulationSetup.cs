using System;

namespace SystemVerilogLanguageServer.Server;

/// <summary>
/// The simulation-setup row of the node menu.
///
/// <para>
/// <b>Why a separate part.</b> This is the one row whose answer a UI-free builder
/// cannot produce: the collection itself is the plugin's <c>SimulationSetup</c>,
/// which walks the plugin's item tree. Every other row is answered from the
/// contracts. Keeping the narrowing here is what lets the rest of the menu (and
/// the catalog) stay free of the editor types.
/// </para>
/// </summary>
public sealed partial class LspHandler
{
    /// <summary>
    /// The plugin item behind a contract file, or null when the file is not one
    /// of the project's plugin items.
    /// </summary>
    /// <remarks>
    /// The menu context carries the contract file (that is what the catalog and
    /// the builder see). The simulation setup still collects through the plugin
    /// model, so this is the host turning the contract back into the type its own
    /// collector wants - the same narrowing the editor does by handing over a
    /// <c>VerilogFile</c>.
    /// </remarks>
    private pluginVerilog.Data.IVerilogRelatedFile? ResolvePluginItemFor(
        SystemVerilogCore.Documents.IVerilogSourceFile? file)
    {
        if (file == null) return null;

        // Already a plugin item (the editor's own path): nothing to resolve.
        if (file is pluginVerilog.Data.IVerilogRelatedFile related) return related;

        string? uri = file.Id;
        if (string.IsNullOrEmpty(uri)) return null;

        InMemoryProject project = GetOrCreateProjectForUri(uri);
        if (project.FindFile(uri) is not InMemoryFile memory) return null;
        return memory.GetPluginVerilogFilePublic();
    }
}
