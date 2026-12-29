using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using SystemVerilogCore;
using SystemVerilogCore.Documents;

namespace SystemVerilogLanguageServer.Server;

/// <summary>
/// Standard LSP features that are <b>wired but not implemented yet</b>.
///
/// <para>
/// The dispatcher (<see cref="LspHandler"/>) registers these methods and the
/// server advertises the matching capabilities, so the client registers its
/// providers and the round-trip works end to end. Each handler currently
/// returns an empty result; the real implementation is filled in here later
/// without touching the dispatcher or the capability advertisement.
/// </para>
///
/// <para>
/// Keeping them in their own partial file keeps <c>LspHandler.cs</c> readable:
/// the implemented features stay in the main file, the stubs live here.
/// </para>
/// </summary>
public sealed partial class LspHandler
{
    // ---------------------- text editing ----------------------

    /// <summary>
    /// textDocument/formatting — reformats every module instantiation in the
    /// document (the same scope as the editor's "autoFormat" tool). Empty when
    /// there is nothing to format.
    /// </summary>
    private object? HandleFormatting(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!parameters.TryGetProperty("textDocument", out var td)) return Array.Empty<TextEdit>();
        if (!td.TryGetProperty("uri", out var uriProp)) return Array.Empty<TextEdit>();
        string uri = NormalizeUri(uriProp.GetString() ?? string.Empty);
        InMemoryProject project = GetOrCreateProjectForUri(uri);
        if (project.FindFile(uri) is not InMemoryFile file) return Array.Empty<TextEdit>();

        SystemVerilogCore.Formatting.FormatOptions options = ReadFormatOptions(parameters);
        List<TextEdit> edits = new();
        foreach (var e in file.GetFormattingEdits(options))
        {
            edits.Add(new TextEdit
            {
                Range = ToLspRange(file, new SystemVerilogRange(e.Start, e.End - e.Start)),
                NewText = e.NewText,
            });
        }
        return edits;
    }

    /// <summary>
    /// textDocument/rangeFormatting — the same edits as
    /// <c>textDocument/formatting</c>, filtered to the instantiations that lie
    /// inside the requested range.
    /// </summary>
    private object? HandleRangeFormatting(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!parameters.TryGetProperty("textDocument", out var td)) return Array.Empty<TextEdit>();
        if (!td.TryGetProperty("uri", out var uriProp)) return Array.Empty<TextEdit>();
        string uri = NormalizeUri(uriProp.GetString() ?? string.Empty);
        InMemoryProject project = GetOrCreateProjectForUri(uri);
        if (project.FindFile(uri) is not InMemoryFile file) return Array.Empty<TextEdit>();

        int rangeStart = 0;
        int rangeEnd = int.MaxValue;
        if (parameters.TryGetProperty("range", out var range)
            && range.TryGetProperty("start", out var rs)
            && range.TryGetProperty("end", out var re))
        {
            int startLine = rs.TryGetProperty("line", out var sl) ? sl.GetInt32() : 0;
            int startChar = rs.TryGetProperty("character", out var sc) ? sc.GetInt32() : 0;
            int endLine = re.TryGetProperty("line", out var el) ? el.GetInt32() : 0;
            int endChar = re.TryGetProperty("character", out var ec) ? ec.GetInt32() : 0;
            SystemVerilogCore.Documents.EditableTextDocument doc = file.CodeDocument;
            rangeStart = doc.GetLineStartIndex(startLine) + startChar;
            rangeEnd = doc.GetLineStartIndex(endLine) + endChar;
        }

        // Overlap, not containment: the range asked for these rows to be tidied,
        // and a statement that merely extends past the selection is still the
        // statement the user pointed at. FormatRange applies the same rule, so
        // the whole-document request and the selection request agree.
        SystemVerilogCore.Formatting.FormatOptions options = ReadFormatOptions(parameters);
        List<TextEdit> edits = new();
        foreach (var e in file.GetFormattingEdits(options))
        {
            if (e.Start >= rangeEnd || e.End <= rangeStart) continue;
            edits.Add(new TextEdit
            {
                Range = ToLspRange(file, new SystemVerilogRange(e.Start, e.End - e.Start)),
                NewText = e.NewText,
            });
        }
        return edits;
    }

    /// <summary>
    /// Reads the request's <c>options</c> into the core's format options.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Missing options keep the previous behaviour.</b> The server used to
    /// ignore <c>options</c> entirely and always indented with a literal tab, so a
    /// request that names nothing has to produce tabs or every existing caller
    /// (and the tests) changes behaviour silently.
    /// </para>
    /// <para>
    /// The client's <c>insertSpaces</c> / <c>tabSize</c> are the only two values
    /// that decide the indent; everything else about layout is the parser's
    /// opinion, not the editor's.
    /// </para>
    /// </remarks>
    private static SystemVerilogCore.Formatting.FormatOptions ReadFormatOptions(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("options", out var options)
            || options.ValueKind != JsonValueKind.Object)
        {
            return new SystemVerilogCore.Formatting.FormatOptions();
        }

        int tabSize = 4;
        bool insertSpaces = false;
        if (options.TryGetProperty("tabSize", out var tabSizeProp)
            && tabSizeProp.ValueKind == JsonValueKind.Number
            && tabSizeProp.TryGetInt32(out int parsedTabSize))
        {
            tabSize = parsedTabSize;
        }
        if (options.TryGetProperty("insertSpaces", out var insertSpacesProp)
            && (insertSpacesProp.ValueKind == JsonValueKind.True
                || insertSpacesProp.ValueKind == JsonValueKind.False))
        {
            insertSpaces = insertSpacesProp.ValueKind == JsonValueKind.True;
        }

        return SystemVerilogCore.Formatting.FormatOptions.FromLsp(tabSize, insertSpaces);
    }

    /// <summary>
    /// textDocument/onTypeFormatting — returns no edits.
    /// </summary>
    /// <remarks>
    /// The capability is deliberately not advertised (see
    /// <c>ServerCapabilities.OnTypeFormattingProvider</c> does not exist), so a
    /// client never asks. It stays registered so the method answers instead of
    /// failing if one does: re-indenting a statement needs the parser to be able
    /// to regenerate statements, which only instantiations can do today, and a
    /// formatter that silently does nothing for most lines reads as broken.
    /// </remarks>
    private object? HandleOnTypeFormatting(JsonElement parameters, CancellationToken cancellationToken)
    {
        return Array.Empty<TextEdit>();
    }

    /// <summary>
    /// textDocument/rename — renames every occurrence of the symbol under the
    /// caret (declaration + all references, project-wide) to the new name.
    ///
    /// <para>
    /// The reference set comes from the same lookup as
    /// <c>textDocument/references</c>, so the rename covers exactly what the
    /// editor would highlight. Returns null when the caret is not on a symbol.
    /// </para>
    /// </summary>
    private object? HandleRename(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!TryGetFileAndIndex(parameters, out var file, out int index)) return null;
        if (!parameters.TryGetProperty("newName", out var newNameProp)) return null;
        string newName = newNameProp.GetString() ?? string.Empty;
        if (string.IsNullOrEmpty(newName)) return null;

        InMemoryProject project = GetOrCreateProjectForUri(file.Id);
        IReadOnlyList<ISystemVerilogNamedElement> refs = project.FindReferences(file, index);
        if (refs.Count == 0) return null;

        WorkspaceEdit edit = new WorkspaceEdit { Changes = new Dictionary<string, List<TextEdit>>() };
        foreach (ISystemVerilogNamedElement r in refs)
        {
            if (r.DefinitionRange is not { } range || r.File is not { } f) continue;
            if (!edit.Changes.TryGetValue(f.Id, out List<TextEdit>? list))
            {
                list = new List<TextEdit>();
                edit.Changes[f.Id] = list;
            }
            list.Add(new TextEdit { Range = ToLspRange(f, range), NewText = newName });
        }
        return edit.Changes.Count == 0 ? null : edit;
    }

    /// <summary>
    /// textDocument/prepareRename — the range of the symbol under the caret and
    /// its current name, so the client can pre-fill the rename box. Null when
    /// the caret is not on a symbol.
    /// </summary>
    private object? HandlePrepareRename(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!TryGetFileAndIndex(parameters, out var file, out int index)) return null;
        InMemoryProject project = GetOrCreateProjectForUri(file.Id);
        ISystemVerilogNamedElement? def = project.FindDefinition(file, index);
        if (def?.DefinitionRange is not { } range || def.File is not { } f) return null;

        return new PrepareRenameResult
        {
            Range = ToLspRange(f, range),
            Placeholder = def.Name,
        };
    }

    /// <summary>
    /// textDocument/codeAction — quick fixes for the diagnostics the client
    /// reports in the request context.
    ///
    /// <para>
    /// No fix is offered yet: the parser's diagnostics do not carry a machine
    /// actionable suggestion, so the handler returns an empty list. The wiring
    /// (request → handler → client) is in place, so adding a fix later only
    /// needs the mapping here.
    /// </para>
    /// </summary>
    private object? HandleCodeAction(JsonElement parameters, CancellationToken cancellationToken)
    {
        return Array.Empty<CodeAction>();
    }

    /// <summary>textDocument/codeLens — returns no lenses yet.</summary>
    private object? HandleCodeLens(JsonElement parameters, CancellationToken cancellationToken)
    {
        return Array.Empty<CodeLens>();
    }

    // ---------------------- input assistance ----------------------

    /// <summary>
    /// textDocument/signatureHelp — the argument hint the editor would pop up
    /// at the caret (the port / parameter label of the argument being typed),
    /// produced by the plugin's partial parse. Null when there is no hint.
    /// </summary>
    private object? HandleSignatureHelp(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!TryGetFileAndIndex(parameters, out var file, out int index)) return null;
        if (file is not InMemoryFile mem) return null;

        IReadOnlyList<SystemVerilogCore.Completion.SignatureHelpProvider.SignatureEntry>? signatures =
            mem.GetSignatures(index);
        if (signatures == null || signatures.Count == 0) return null;

        SignatureHelp help = new SignatureHelp();
        foreach (var s in signatures)
        {
            help.Signatures.Add(new SignatureInformation { Label = s.Label });
        }
        help.ActiveSignature = 0;
        help.ActiveParameter = 0;
        return help;
    }

    /// <summary>textDocument/completionItem/resolve — returns the item unchanged yet.</summary>
    private object? HandleCompletionResolve(JsonElement parameters, CancellationToken cancellationToken)
    {
        return null;
    }

    /// <summary>textDocument/inlayHint — returns no hints yet.</summary>
    private object? HandleInlayHint(JsonElement parameters, CancellationToken cancellationToken)
    {
        return Array.Empty<InlayHint>();
    }

    // ---------------------- navigation ----------------------

    /// <summary>
    /// textDocument/declaration — the declaration of the symbol under the
    /// caret. SystemVerilog has no separate declaration/definition split, so
    /// this resolves exactly like <c>textDocument/definition</c>.
    /// </summary>
    private object? HandleDeclaration(JsonElement parameters, CancellationToken cancellationToken)
    {
        return HandleDefinition(parameters, cancellationToken);
    }

    /// <summary>
    /// textDocument/typeDefinition — the declaration of the symbol under the
    /// caret. The parser does not expose a separate "type" target yet, so this
    /// resolves like <c>textDocument/definition</c> (the declared object).
    /// </summary>
    private object? HandleTypeDefinition(JsonElement parameters, CancellationToken cancellationToken)
    {
        return HandleDefinition(parameters, cancellationToken);
    }

    /// <summary>
    /// textDocument/implementation — the declaration of the symbol under the
    /// caret. Interface-class / virtual-method implementation lookup is not
    /// modelled yet, so this resolves like <c>textDocument/definition</c>.
    /// </summary>
    private object? HandleImplementation(JsonElement parameters, CancellationToken cancellationToken)
    {
        return HandleDefinition(parameters, cancellationToken);
    }

    /// <summary>
    /// textDocument/documentHighlight — highlights every occurrence of the
    /// symbol under the caret inside the same document (declaration + uses).
    /// Uses the same reference lookup as <c>textDocument/references</c>, then
    /// keeps only the ranges that live in the requested file.
    /// </summary>
    private object? HandleDocumentHighlight(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!TryGetFileAndIndex(parameters, out var file, out int index)) return Array.Empty<DocumentHighlight>();
        InMemoryProject project = GetOrCreateProjectForUri(file.Id);
        IReadOnlyList<ISystemVerilogNamedElement> refs = project.FindReferences(file, index);

        List<DocumentHighlight> highlights = new();
        foreach (ISystemVerilogNamedElement r in refs)
        {
            if (r.DefinitionRange is not { } range || r.File is not { } f) continue;
            if (!string.Equals(f.Id, file.Id, StringComparison.Ordinal)) continue;
            highlights.Add(new DocumentHighlight
            {
                Range = ToLspRange(f, range),
                // 1 = Text (a plain occurrence), 3 = Write (the declaration)
                Kind = (r is InMemoryElement ie && ie.IsReference) ? 1 : 3,
            });
        }
        return highlights;
    }

    /// <summary>
    /// textDocument/foldingRange — the fold regions the parser recorded on the
    /// document (begin/end, module/endmodule, ...), converted to LSP line
    /// ranges. Empty when the file has not been parsed yet.
    /// </summary>
    private object? HandleFoldingRange(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!parameters.TryGetProperty("textDocument", out var td)) return Array.Empty<FoldingRange>();
        if (!td.TryGetProperty("uri", out var uriProp)) return Array.Empty<FoldingRange>();
        string uri = NormalizeUri(uriProp.GetString() ?? string.Empty);
        InMemoryProject project = GetOrCreateProjectForUri(uri);
        if (project.FindFile(uri) is not InMemoryFile file) return Array.Empty<FoldingRange>();

        List<FoldingRange> ranges = new();
        foreach ((int startLine, int endLine, string? name) in file.GetFoldingRanges())
        {
            ranges.Add(new FoldingRange
            {
                StartLine = startLine,
                EndLine = endLine,
                Kind = name,
            });
        }
        return ranges;
    }

    /// <summary>
    /// textDocument/selectionRange — for each requested position, the chain of
    /// enclosing ranges (word → line → document). The parser does not expose
    /// the enclosing block ranges at an arbitrary offset, so the chain is built
    /// from the line and the whole document, which is what "expand selection"
    /// needs to keep growing.
    /// </summary>
    private object? HandleSelectionRange(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!parameters.TryGetProperty("textDocument", out var td)) return Array.Empty<SelectionRange>();
        if (!td.TryGetProperty("uri", out var uriProp)) return Array.Empty<SelectionRange>();
        string uri = NormalizeUri(uriProp.GetString() ?? string.Empty);
        InMemoryProject project = GetOrCreateProjectForUri(uri);
        if (project.FindFile(uri) is not InMemoryFile file) return Array.Empty<SelectionRange>();
        if (!parameters.TryGetProperty("positions", out var positions) || positions.ValueKind != JsonValueKind.Array)
            return Array.Empty<SelectionRange>();

        SystemVerilogCore.Documents.EditableTextDocument doc = file.CodeDocument;
        List<SelectionRange> result = new();
        foreach (JsonElement p in positions.EnumerateArray())
        {
            int line = p.TryGetProperty("line", out var lp) ? lp.GetInt32() : 0;
            int character = p.TryGetProperty("character", out var cp) ? cp.GetInt32() : 0;
            if (line < 0) line = 0;
            if (line >= doc.LineCount) line = doc.LineCount - 1;
            if (line < 0) { result.Add(new SelectionRange()); continue; }

            int lineLength = doc.GetLineLength(line);
            if (character < 0) character = 0;
            if (character > lineLength) character = lineLength;

            // innermost: the word under the caret (if any)
            int lineStart = doc.GetLineStartIndex(line);
            int index = lineStart + character;
            SelectionRange? current = null;
            if (doc.TryGetWord(index, out int wordStart, out int wordLength) && wordLength > 0)
            {
                current = new SelectionRange
                {
                    Range = new LspRange
                    {
                        Start = new LspPosition { Line = line, Character = wordStart - lineStart },
                        End = new LspPosition { Line = line, Character = wordStart - lineStart + wordLength },
                    },
                };
            }

            // then the whole line
            SelectionRange lineRange = new SelectionRange
            {
                Range = new LspRange
                {
                    Start = new LspPosition { Line = line, Character = 0 },
                    End = new LspPosition { Line = line, Character = lineLength },
                },
            };
            if (current == null) current = lineRange;
            else current.Parent = lineRange;

            // then the whole document
            int lastLine = doc.LineCount - 1;
            lineRange.Parent = new SelectionRange
            {
                Range = new LspRange
                {
                    Start = new LspPosition { Line = 0, Character = 0 },
                    End = new LspPosition { Line = lastLine, Character = doc.GetLineLength(lastLine) },
                },
            };

            result.Add(current);
        }
        return result;
    }

    /// <summary>
    /// textDocument/documentLink — a link on the file name of every
    /// <c>`include "..."</c> directive, resolved against the workspace roots.
    /// Unresolvable includes are skipped (the parser already reports them as
    /// diagnostics).
    /// </summary>
    private object? HandleDocumentLink(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!parameters.TryGetProperty("textDocument", out var td)) return Array.Empty<DocumentLink>();
        if (!td.TryGetProperty("uri", out var uriProp)) return Array.Empty<DocumentLink>();
        string uri = NormalizeUri(uriProp.GetString() ?? string.Empty);
        InMemoryProject project = GetOrCreateProjectForUri(uri);
        if (project.FindFile(uri) is not InMemoryFile file) return Array.Empty<DocumentLink>();

        SystemVerilogCore.Documents.EditableTextDocument doc = file.CodeDocument;
        List<DocumentLink> links = new();
        for (int line = 0; line < doc.LineCount; line++)
        {
            string text = doc.GetLineText(line);
            int at = text.IndexOf("`include", StringComparison.Ordinal);
            if (at < 0) continue;

            int quote = text.IndexOf('"', at);
            if (quote < 0) continue;
            int close = text.IndexOf('"', quote + 1);
            if (close < 0) continue;

            string includeName = text.Substring(quote + 1, close - quote - 1);
            string? target = ResolveIncludePath(project, file, includeName);
            if (target == null) continue;

            links.Add(new DocumentLink
            {
                Range = new LspRange
                {
                    Start = new LspPosition { Line = line, Character = quote + 1 },
                    End = new LspPosition { Line = line, Character = close },
                },
                Target = PathToUri(target),
            });
        }
        return links;
    }

    /// <summary>
    /// Resolves an <c>`include</c> target to an absolute path: first relative to
    /// the including file's directory, then under each workspace root. Null when
    /// the file does not exist.
    /// </summary>
    private string? ResolveIncludePath(InMemoryProject project, InMemoryFile file, string includeName)
    {
        string normalized = includeName.Replace('\\', '/');

        string? dir = Path.GetDirectoryName(file.AbsolutePath);
        if (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.Combine(dir, normalized.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate)) return candidate;
        }

        foreach (string root in project.WorkspaceRoots)
        {
            string candidate = Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>
    /// textDocument/semanticTokens/range — the same tokens as
    /// <c>semanticTokens/full</c>, filtered to the requested line range. The
    /// relative encoding is rebuilt from the filtered set so the deltas stay
    /// correct.
    /// </summary>
    private object? HandleSemanticTokensRange(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!parameters.TryGetProperty("textDocument", out var td)) return new SemanticTokens();
        if (!td.TryGetProperty("uri", out var uriProp)) return new SemanticTokens();
        string uri = NormalizeUri(uriProp.GetString() ?? string.Empty);
        InMemoryProject project = GetOrCreateProjectForUri(uri);
        if (project.FindFile(uri) is not InMemoryFile file) return new SemanticTokens();

        int rangeStartLine = 0;
        int rangeEndLine = int.MaxValue;
        if (parameters.TryGetProperty("range", out var range)
            && range.TryGetProperty("start", out var rs)
            && range.TryGetProperty("end", out var re))
        {
            rangeStartLine = rs.TryGetProperty("line", out var sl) ? sl.GetInt32() : 0;
            rangeEndLine = re.TryGetProperty("line", out var el) ? el.GetInt32() : int.MaxValue;
        }

        // Same encoding as semanticTokens/full (multi-line tokens split per
        // line), filtered to the requested lines.
        return new SemanticTokens
        {
            Data = BuildSemanticTokenData(
                file.GetTokens(), file.CodeDocument, rangeStartLine, rangeEndLine),
        };
    }

    /// <summary>
    /// workspace/symbol — every declaration across the workspace whose name
    /// contains the query (case-insensitive). Files are parsed lazily, so the
    /// first call may build the symbol tables of the whole workspace.
    /// </summary>
    private object? HandleWorkspaceSymbol(JsonElement parameters, CancellationToken cancellationToken)
    {
        string query = parameters.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String
            ? q.GetString() ?? string.Empty
            : string.Empty;

        // Every project (one per workspace folder) contributes: the request is
        // workspace/symbol, so the answer spans the whole workspace. A single
        // shared project used to hold every folder's files, which is what made
        // the name spaces overlap.
        List<WorkspaceSymbol> symbols = new();
        foreach (InMemoryProject project in _core.Projects)
        {
            foreach (ISystemVerilogFile file in project.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file is not InMemoryFile mem) continue;

                foreach (InMemoryElement e in mem.GetDeclarationElements())
                {
                    if (e.DefinitionRange is not { } range) continue;
                    if (query.Length > 0
                        && e.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;

                    symbols.Add(new WorkspaceSymbol
                    {
                        Name = e.Name,
                        Kind = ToSymbolKind(e.Kind),
                        Location = ToLocation(mem, range),
                    });
                }
            }
        }
        return symbols;
    }

    /// <summary>workspace/executeCommand — returns null (no command handled) yet.</summary>
    private object? HandleExecuteCommand(JsonElement parameters, CancellationToken cancellationToken)
    {
        return null;
    }

    // ---------------------- notifications ----------------------

    /// <summary>
    /// workspace/didChangeWatchedFiles — files created / changed / deleted on
    /// disk. Re-scans the workspace roots so the file table (and therefore the
    /// hierarchy view and cross-file resolution) reflects the change without
    /// waiting for an explicit rescan request.
    ///
    /// <para>
    /// The scan only refreshes the list of known files; newly discovered files
    /// are parsed lazily when a query touches them, so this stays cheap even on
    /// a large workspace. Open documents are left untouched (their buffer is
    /// authoritative).
    /// </para>
    /// </summary>
    private void HandleDidChangeWatchedFiles(JsonElement parameters, CancellationToken cancellationToken)
    {
        // A settings file change is the one file change that alters the parse
        // itself: re-read it before anything else so files parsed afterwards
        // already use the new values.
        bool setupChanged = TouchesSetupFile(parameters);
        if (setupChanged)
        {
            ReloadSetupFiles();
        }

        // <b>Only the files the client reported are re-read.</b>
        //
        // This used to re-scan every workspace root synchronously: on a large
        // checkout that is a directory walk per notification, and it runs on the
        // message loop, so every other LSP request waited behind it - the
        // reported "saving a file stalls the server". The client already tells
        // us WHICH files changed, so the work is one stat + one read per entry.
        //
        // A save is the common case and the entry is the file itself. Files
        // that appeared or disappeared are the same shape: the entry names them.
        // Only an event that cannot be attributed to a file (a settings reload,
        // or a malformed notification) still needs the directory walk, and that
        // is a different question from "this file changed".
        List<string> changedUris = ReadChangedUris(parameters);

        if (setupChanged || changedUris.Count == 0)
        {
            // A settings file can change how EVERY file parses, so the file
            // table itself is not the answer there. An unattributable event is
            // treated the same way: doing the walk is correct, and doing nothing
            // would leave the tree stale with no way to notice.
            RescanAllWorkspaceProjects();
            PushHierarchyInvalidated("didChangeWatchedFiles");
            return;
        }

        bool anyChanged = false;
        foreach (string rawUri in changedUris)
        {
            if (ApplyWatchedFileChange(rawUri)) anyChanged = true;
        }

        // Nothing the server knows about changed (an unrelated extension's file,
        // or an entry that is already current): no push, so the client does not
        // re-ask for a tree that cannot have changed.
        if (anyChanged) PushHierarchyInvalidated("didChangeWatchedFiles");
    }

    /// <summary>
    /// The URIs a <c>workspace/didChangeWatchedFiles</c> notification names, in
    /// the order the client sent them.
    /// </summary>
    private static List<string> ReadChangedUris(JsonElement parameters)
    {
        List<string> uris = new();
        if (!parameters.TryGetProperty("changes", out JsonElement changes)) return uris;
        if (changes.ValueKind != JsonValueKind.Array) return uris;

        foreach (JsonElement change in changes.EnumerateArray())
        {
            if (!change.TryGetProperty("uri", out JsonElement uriProperty)) continue;
            if (uriProperty.ValueKind != JsonValueKind.String) continue;
            string? uri = uriProperty.GetString();
            if (!string.IsNullOrEmpty(uri)) uris.Add(uri!);
        }
        return uris;
    }

    /// <summary>
    /// Brings one reported file's in-memory entry in line with the disk, and
    /// answers whether anything the server knows about changed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Open documents are left alone.</b> The buffer is authoritative, so a
    /// watcher notification about a file the user has open must not overwrite
    /// their unsaved text. That is the same rule the workspace scan follows (see
    /// <c>RegisterUnlessOpen</c>), and it is why this is not just a call to
    /// <c>AddOrUpdateFile</c>.
    /// </para>
    /// <para>
    /// <b>Deleted files are removed from the project</b>, so a stale entry stops
    /// resolving. Removal also bumps the project generation, which is what
    /// expires the instance parse cache and the walk's "already descended" set -
    /// without that a re-walk after a delete would keep serving the removed
    /// file's subtree.
    /// </para>
    /// </remarks>
    private bool ApplyWatchedFileChange(string rawUri)
    {
        string uri = NormalizeUri(rawUri);
        string? path = UriToAbsolutePath(uri);

        // A file outside every workspace root is not part of the design, and a
        // URI that does not name a file at all (a virtual document) cannot be
        // read. Neither is a reason to fall back to a whole-workspace scan.
        if (string.IsNullOrEmpty(path)) return false;

        InMemoryProject? owner = _core.FindProjectForPath(path);
        if (owner == null) return false;

        string ext = Path.GetExtension(path);
        if (ext is not (".sv" or ".svh" or ".v" or ".vh")) return false;

        InMemoryFile? known = owner.FindFile(uri) as InMemoryFile;

        if (!File.Exists(path))
        {
            if (known == null) return false;   // already gone / never known
            // Under the open-document lock, like every other removal: a
            // `didOpen` that landed in between must win (see RemoveUnlessOpen).
            return RemoveUnlessOpen(new[] { uri }, owner.RemoveFile) > 0;
        }

        // The buffer wins: an open document's text is newer than the disk's.
        if (IsOpenUri(uri)) return false;

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        // <b>An unchanged file changed nothing the tree shows.</b> A watcher
        // notification is not proof that the CONTENT moved: editors report saves
        // of untouched files, build systems rewrite identical output, and a
        // touch changes only the timestamp. Answering "changed" here would make
        // the client re-ask for a tree that is already correct - the noise the
        // push is supposed to be free of.
        if (known != null && string.Equals(known.CodeDocumentText, text, StringComparison.Ordinal))
        {
            return false;
        }

        bool isSystemVerilog = ext is ".sv" or ".svh";
        InMemoryFile updated = owner.AddOrUpdateFile(uri, path, text, isSystemVerilog);

        // Parse it here rather than lazily: the notification exists because the
        // file changed, and the tree / diagnostics are what the user is about to
        // look at. A newly discovered file is the same case.
        updated.Rebuild();
        PushDiagnostics(owner, uri);
        return true;
    }

    /// <summary>
    /// True when <paramref name="parameters"/> reports a change to a
    /// <c>.setup.yaml</c> file.
    /// </summary>
    /// <remarks>
    /// The client sends a list of changed URIs; only the settings file matters
    /// here (the source files are handled by the rescan).
    /// </remarks>
    private static bool TouchesSetupFile(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("changes", out JsonElement changes)) return false;
        if (changes.ValueKind != JsonValueKind.Array) return false;

        foreach (JsonElement change in changes.EnumerateArray())
        {
            if (!change.TryGetProperty("uri", out JsonElement uriProperty)) continue;
            string? uri = uriProperty.GetString();
            if (string.IsNullOrEmpty(uri)) continue;

            if (uri.EndsWith(
                    SystemVerilogCore.Verilog.VerilogProjectSettings.SetupFileName,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Re-reads <c>.setup.yaml</c> for every project and re-parses the open
    /// documents, so a settings change is visible without an explicit action.
    /// </summary>
    /// <remarks>
    /// The settings decide severities, system task / function tables and the
    /// annotation words, so a parse made with the old values is stale. Only open
    /// documents are re-parsed here; the rest are re-parsed lazily when touched,
    /// which is what the rescan relies on.
    /// </remarks>
    private void ReloadSetupFiles()
    {
        foreach (InMemoryProject project in _core.Projects)
        {
            project.ReloadSetupFile();
        }

        foreach (string uri in OpenUrisSnapshot())
        {
            InMemoryProject project = GetOrCreateProjectForUri(uri);
            if (project.FindFile(uri) is not InMemoryFile file) continue;

            file.Rebuild();
            PushDiagnostics(project, uri);
        }
    }

    /// <summary>workspace/didChangeConfiguration — settings changed. Not handled yet.</summary>
    private void HandleDidChangeConfiguration(JsonElement parameters, CancellationToken cancellationToken)
    {
    }

    /// <summary>textDocument/willSave — about to be saved. Not handled yet.</summary>
    private void HandleWillSave(JsonElement parameters, CancellationToken cancellationToken)
    {
    }
}
