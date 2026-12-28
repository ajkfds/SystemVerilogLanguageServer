using System;
using System.IO;

namespace SystemVerilogLanguageServer.Server;

/// <summary>
/// The generator commands (<c>--write-hierarchy-menu-manifest</c>,
/// <c>--check-hierarchy-menu-manifest</c>, <c>--hierarchy-menu-manifest</c>), as
/// library entry points.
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
///
/// <para>
/// The hover-grammar commands used to live here too. They generated the TextMate
/// grammar that coloured a fenced hover block; the hover is inline HTML now, so
/// the grammar and its generator are gone.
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
        => RunHierarchyMenuManifest(packageJsonPath, write, registerHostRows: null);

    /// <summary>
    /// The same generator, with the HOST's own rows registered first.
    /// </summary>
    /// <param name="packageJsonPath">The extension's <c>package.json</c>.</param>
    /// <param name="write"><c>true</c> to rewrite, <c>false</c> to only check.</param>
    /// <param name="registerHostRows">
    /// Registers the rows this host contributes before the manifest is built, or
    /// null when the host adds none.
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>This is the shared means a wrapper needs.</b> The manifest is built
    /// from <see cref="SystemVerilogCore.Menus.HierarchyMenuCatalog"/>, so a
    /// host's rows are only in it if they were registered first - and a wrapper
    /// that forgot to do that produced a <c>package.json</c> missing its own
    /// rows, with nothing reporting it (VS Code simply never showed them).
    /// Passing the registration here means every wrapper generates the file the
    /// same way, from its own definition, instead of keeping a per-wrapper
    /// script that has to be kept in step.
    /// </para>
    /// <para>
    /// <b>It is also what makes "no diff for wrapper-specific ids" possible.</b>
    /// The committed <c>package.json</c> is generated with NO settings file, so
    /// it holds exactly the rows the built-in server defines. A wrapper's own
    /// ids then never appear in the repository at all: they are written into the
    /// user's copy at build time, from the definition that user's settings
    /// produced.
    /// </para>
    /// </remarks>
    /// <returns>A process exit code.</returns>
    public static int RunHierarchyMenuManifest(
        string? packageJsonPath, bool write, Action? registerHostRows)
    {
        if (registerHostRows != null)
        {
            // Before anything reads the catalog: Build() walks it.
            registerHostRows();
        }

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

    /// <summary>
    /// Prints the catalog entry ids the client must register a command for, as
    /// <c>{ "prefix": "...", "ids": [ ... ] }</c>.
    /// </summary>
    /// <remarks>
    /// <b>This is what lets the client stop carrying a copy.</b> The extension
    /// used to hold a hand-written array of ids and a test compared it with the
    /// catalog - which cannot work once a host (the wrapper) adds rows, because
    /// those rows are not in the repository the client is built from. Asking at
    /// run time makes the catalog the only list.
    /// </remarks>
    /// <returns>A process exit code.</returns>
    public static int RunPrintHierarchyMenuCommandIds()
    {
        Console.Out.Write(SystemVerilogCore.Menus.HierarchyMenuManifest.ToCommandIdsJson());
        Console.Out.Write('\n');
        return Success;
    }
}
