using System;
using System.IO;

namespace SystemVerilogLanguageServer.Server;

/// <summary>
/// The generator commands (<c>--write-hierarchy-menu-manifest</c>,
/// <c>--check-hierarchy-menu-manifest</c>, <c>--write-hover-grammar</c>,
/// <c>--check-hover-grammar</c>, <c>--hierarchy-menu-manifest</c>), as library
/// entry points.
///
/// <para>
/// <b>Why this was extracted.</b> These commands are how a C#-defined menu row
/// reaches <c>package.json</c>: VS Code reads <c>contributes</c> once, when the
/// extension loads, and has no API to add a row at run time, so a row that is
/// not written into the file never appears. A wrapper adds rows of its own, so
/// <b>the wrapper must be the thing that generates the file</b> - otherwise its
/// rows are missing from the native menu and nothing reports it. Keeping the
/// implementation here (rather than in <c>Program.cs</c>) lets both binaries
/// share it.
/// </para>
/// </summary>
public static class LspManifestTools
{
    /// <summary>Exit code the CLI branches use for "success".</summary>
    public const int Success = 0;

    /// <summary>Exit code for "the file is out of date" / a failed write.</summary>
    public const int Failure = 1;

    /// <summary>Exit code for a usage error (missing argument).</summary>
    public const int UsageError = 2;

    /// <summary>
    /// Writes (or verifies) the RTL Hierarchy menu blocks in
    /// <paramref name="packageJsonPath"/>, and regenerates the badge icons next
    /// to it.
    /// </summary>
    /// <param name="packageJsonPath">The extension's <c>package.json</c>.</param>
    /// <param name="write"><c>true</c> to rewrite, <c>false</c> to only check.</param>
    /// <returns>A process exit code.</returns>
    public static int RunHierarchyMenuManifest(string? packageJsonPath, bool write)
    {
        if (string.IsNullOrEmpty(packageJsonPath))
        {
            Console.Error.WriteLine(
                "usage: " + (write ? "--write-hierarchy-menu-manifest" : "--check-hierarchy-menu-manifest") +
                " <path to package.json>");
            return UsageError;
        }

        SystemVerilogCore.Menus.PackageJsonWriteResult result =
            SystemVerilogCore.Menus.HierarchyMenuManifest.WriteToPackageJson(packageJsonPath, write);

        if (result.Failed)
        {
            Console.Error.WriteLine("[ERROR] " + result.Message);
            return Failure;
        }
        if (!result.Changed)
        {
            Console.Out.WriteLine("[ok] " + result.Message);
        }
        else if (write)
        {
            Console.Out.WriteLine("[ok] " + result.Message);
        }
        else
        {
            Console.Error.WriteLine("[ERROR] " + result.Message);
            return Failure;
        }

        // The tree icons carry the error / warning / dirty overlays as separate
        // SVG assets (VS Code cannot draw an overlay on an icon), so a new base
        // icon or a changed badge geometry needs them regenerated. Doing it here
        // keeps "everything the extension takes from C#" in one command.
        string iconsDirectory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(packageJsonPath))!, "icons");
        SystemVerilogCore.Menus.BadgeIconResult icons =
            SystemVerilogCore.Menus.BadgeIconGenerator.Generate(iconsDirectory, write);

        if (icons.Failed)
        {
            Console.Error.WriteLine("[ERROR] " + icons.Message);
            return Failure;
        }

        Console.Out.WriteLine("[ok] " + icons.Message);
        foreach (string skipped in icons.Skipped)
        {
            Console.Out.WriteLine("     no base icon: " + skipped);
        }

        if (write && (result.Changed || icons.Changed.Count > 0))
        {
            Console.Out.WriteLine(
                "     Reload the VS Code window (or rebuild the .vsix) to pick it up.");
        }
        if (!write && icons.Changed.Count > 0)
        {
            Console.Error.WriteLine(
                "[ERROR] " + icons.Changed.Count + " badge icon(s) out of date " +
                "(run with --write-hierarchy-menu-manifest)");
            return Failure;
        }

        return Success;
    }

    /// <summary>
    /// Writes (or verifies) the hover TextMate grammar under
    /// <paramref name="extensionRoot"/>.
    /// </summary>
    /// <returns>A process exit code.</returns>
    public static int RunHoverGrammar(string? extensionRoot, bool write)
    {
        if (string.IsNullOrEmpty(extensionRoot))
        {
            Console.Error.WriteLine(
                "usage: " + (write ? "--write-hover-grammar" : "--check-hover-grammar") +
                " <path to the extension folder>");
            return UsageError;
        }

        SystemVerilogCore.Documents.HoverGrammarResult grammar =
            SystemVerilogCore.Documents.HoverGrammar.Write(extensionRoot, write);
        if (grammar.Failed)
        {
            Console.Error.WriteLine("[ERROR] " + grammar.Message);
            return Failure;
        }
        Console.Out.WriteLine("[ok] " + grammar.Message);
        if (grammar.Changed && write)
        {
            Console.Out.WriteLine(
                "     Reload the VS Code window (or rebuild the .vsix) to pick it up.");
        }
        return Success;
    }

    /// <summary>
    /// Prints the menu manifest as standalone JSON (diagnostics only; the
    /// committed <c>package.json</c> is written by
    /// <see cref="RunHierarchyMenuManifest"/>).
    /// </summary>
    /// <returns>A process exit code.</returns>
    public static int RunPrintHierarchyMenuManifest()
    {
        Console.Out.Write(SystemVerilogCore.Menus.HierarchyMenuManifest.ToJson());
        Console.Out.Write('\n');
        return Success;
    }
}
