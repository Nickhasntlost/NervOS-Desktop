using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using NervOS.Application.Ports;
using NervOS.Core.Agents;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace NervOS.Infrastructure.Documents;

public sealed partial class LocalDocuments
{
    private static readonly UTF8Encoding FolderUtf8 = new(false, true);

    private static readonly HashSet<string> SupportedFolderExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".rst", ".csv", ".tsv", ".log", ".pdf", ".docx",
        ".json", ".jsonc", ".xml", ".yaml", ".yml", ".toml", ".ini", ".cfg", ".editorconfig",
        ".props", ".targets", ".csproj", ".slnx", ".sln", ".xaml", ".sql", ".graphql", ".proto",
        ".cs", ".csx", ".js", ".jsx", ".mjs", ".cjs", ".ts", ".tsx", ".py", ".go", ".rs",
        ".java", ".kt", ".c", ".h", ".cpp", ".hpp", ".cc", ".rb", ".php", ".swift",
        ".sh", ".ps1", ".bat", ".cmd", ".html", ".htm", ".css", ".scss", ".less", ".vue", ".svelte"
    };

    private static bool IsSupportedFolderFile(string path) =>
        SupportedFolderExtensions.Contains(Path.GetExtension(path));

    private static bool IsBinaryDocument(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".pdf" or ".docx";

    private static bool IsSafeFolderText(string text) =>
        !text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'));

    private static string SanitizeExtractedText(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch == '\0') return "\0";
            if (char.GetUnicodeCategory(ch) == UnicodeCategory.Format) continue;
            if (char.IsControl(ch) && ch is not ('\r' or '\n' or '\t')) builder.Append(' ');
            else builder.Append(ch);
        }
        return builder.ToString();
    }

    public void ValidateFolder(string selectedFolder)
    {
        try
        {
            var root = NormalizeFolder(selectedFolder);
            using var handles = new Handles();
            handles.PinFolder(root);
        }
        catch (FolderAccessException) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new FolderAccessException("Select a regular folder on a local fixed drive. Folder links and network folders are not followed.");
        }
    }

    public FolderFileList List(string selectedFolder, string? subpath = null, int page = 1, FolderHelperLimits? limits = null)
    {
        limits ??= FolderHelperLimits.Ollama;
        page = Math.Clamp(page, 1, FolderHelperProtocol.MaxPageNumber);
        try
        {
            var root = NormalizeFolder(selectedFolder);
            var startDir = string.IsNullOrWhiteSpace(subpath) ? root : ResolveRelative(root, subpath);
            using var handles = new Handles();
            handles.PinFolder(root);
            if (!startDir.Equals(root, StringComparison.OrdinalIgnoreCase))
                PinSubpath(handles, root, startDir, isDirectory: true);

            var pending = new Stack<(string Path, int Depth)>();
            pending.Push((startDir, 0));
            var allFiles = new List<FolderFileItem>();
            var scanned = 0;
            var skipped = 0;
            var secretSkipped = 0;
            var unsupportedSkipped = 0;
            var truncated = false;

            while (pending.Count > 0)
            {
                var (directory, depth) = pending.Pop();
                try
                {
                    foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                    {
                        if (scanned++ >= limits.MaxEnumeratedItems)
                        {
                            truncated = true;
                            skipped += pending.Count + 1;
                            pending.Clear();
                            break;
                        }
                        try
                        {
                            var name = Path.GetFileName(path);
                            var attributes = File.GetAttributes(path);
                            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Hidden | FileAttributes.System)) != 0)
                            {
                                skipped++;
                                continue;
                            }
                            if (attributes.HasFlag(FileAttributes.Directory))
                            {
                                if (FolderSecretFilter.IsIgnoredDirectory(name) || depth >= limits.MaxDepth)
                                {
                                    skipped++;
                                    continue;
                                }
                                handles.Open(path, true);
                                pending.Push((path, depth + 1));
                                continue;
                            }
                            var relative = Path.GetRelativePath(root, path);
                            if (FolderSecretFilter.IsSecretFile(relative))
                            {
                                secretSkipped++;
                                skipped++;
                                continue;
                            }
                            if (!IsSupportedFolderFile(path))
                            {
                                unsupportedSkipped++;
                                skipped++;
                                continue;
                            }
                            var stamp = handles.Open(path, false, allowReadOnly: true);
                            allFiles.Add(new(relative, stamp.Size > long.MaxValue ? long.MaxValue : (long)stamp.Size));
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                        {
                            skipped++;
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    skipped++;
                }
            }

            allFiles.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath));
            var total = allFiles.Count;
            var skip = (page - 1) * limits.ListPageSize;
            var pageItems = skip >= total
                ? Array.Empty<FolderFileItem>()
                : allFiles.Skip(skip).Take(limits.ListPageSize).ToArray();
            var hasMore = skip + pageItems.Length < total;
            return new(pageItems, skipped, truncated, page, total, hasMore, secretSkipped, unsupportedSkipped, subpath);
        }
        catch (FolderAccessException) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new FolderAccessException("The selected folder could not be listed safely. Some entries may have been skipped.");
        }
    }

    public FolderSearchResult Search(string selectedFolder, string query, string? subpath = null, int page = 1, FolderHelperLimits? limits = null)
    {
        limits ??= FolderHelperLimits.Ollama;
        page = Math.Clamp(page, 1, FolderHelperProtocol.MaxPageNumber);
        if (string.IsNullOrWhiteSpace(query) || query.Length > FolderHelperProtocol.MaxSearchQueryCharacters)
            throw new FolderAccessException("Enter a search query between 1 and 200 characters.");
        try
        {
            var root = NormalizeFolder(selectedFolder);
            var startDir = string.IsNullOrWhiteSpace(subpath) ? root : ResolveRelative(root, subpath);
            using var handles = new Handles();
            handles.PinFolder(root);
            if (!startDir.Equals(root, StringComparison.OrdinalIgnoreCase))
                PinSubpath(handles, root, startDir, isDirectory: true);

            var pending = new Stack<(string Path, int Depth)>();
            pending.Push((startDir, 0));
            var hits = new List<FolderSearchHit>();
            var scannedPdfs = new List<string>();
            var unreadableFiles = new List<string>();
            var scannedEntries = 0;
            var scannedFiles = 0;
            var skipped = 0;
            var secretSkipped = 0;
            var redactedCount = 0;
            var truncated = false;

            while (pending.Count > 0)
            {
                var (directory, depth) = pending.Pop();
                try
                {
                    foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                    {
                        if (scannedEntries++ >= limits.MaxEnumeratedItems)
                        {
                            truncated = true;
                            skipped += pending.Count + 1;
                            pending.Clear();
                            break;
                        }
                        try
                        {
                            var name = Path.GetFileName(path);
                            var attributes = File.GetAttributes(path);
                            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Hidden | FileAttributes.System)) != 0)
                            {
                                skipped++;
                                continue;
                            }
                            if (attributes.HasFlag(FileAttributes.Directory))
                            {
                                if (FolderSecretFilter.IsIgnoredDirectory(name) || depth >= limits.MaxDepth)
                                {
                                    skipped++;
                                    continue;
                                }
                                handles.Open(path, true);
                                pending.Push((path, depth + 1));
                                continue;
                            }
                            var relative = Path.GetRelativePath(root, path);
                            if (FolderSecretFilter.IsSecretFile(relative))
                            {
                                secretSkipped++;
                                skipped++;
                                continue;
                            }
                            if (!IsSupportedFolderFile(path))
                            {
                                skipped++;
                                continue;
                            }

                            scannedFiles++;
                            if (relative.Contains(query, StringComparison.OrdinalIgnoreCase))
                                hits.Add(new(relative, "name", null, relative));

                            var stamp = handles.Open(path, false, allowReadOnly: true, readContent: true);
                            var maxSize = IsBinaryDocument(path) ? FolderHelperProtocol.MaxBinaryFileBytes : limits.MaxSearchFileBytes;
                            if (stamp.Size > (ulong)maxSize)
                            {
                                truncated = true;
                                unreadableFiles.Add($"{relative} (too large to search)");
                                continue;
                            }

                            var extracted = ExtractTextForSearch(handles[path], path, stamp.Size, limits, out var reason, out var wasTruncated);
                            if (wasTruncated) truncated = true;
                            if (reason != null)
                            {
                                if (reason.StartsWith("Scanned PDF", StringComparison.Ordinal))
                                    scannedPdfs.Add(relative);
                                else
                                    unreadableFiles.Add($"{relative} ({reason})");
                                continue;
                            }
                            if (extracted.Length == 0) continue;

                            var safeText = FolderSecretFilter.Redact(extracted, out var masked);
                            redactedCount += masked;
                            var fileHits = 0;
                            var lineNumber = 0;
                            using var reader = new StringReader(safeText);
                            while (reader.ReadLine() is { } line)
                            {
                                lineNumber++;
                                var idx = line.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                                if (idx < 0) continue;
                                var start = Math.Max(0, idx - 60);
                                var len = Math.Min(line.Length - start, 180);
                                var snippet = line.Substring(start, len).Trim();
                                if (start > 0) snippet = "…" + snippet;
                                if (start + len < line.Length) snippet += "…";
                                hits.Add(new(relative, "content", lineNumber, snippet));
                                if (++fileHits >= 3) break;
                            }
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or DocumentException)
                        {
                            skipped++;
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    skipped++;
                }
            }

            hits.Sort((a, b) =>
            {
                var byPath = StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath);
                return byPath != 0 ? byPath : (a.Line ?? 0).CompareTo(b.Line ?? 0);
            });
            var totalHits = hits.Count;
            var skip = (page - 1) * limits.SearchPageSize;
            var pageHits = skip >= totalHits
                ? Array.Empty<FolderSearchHit>()
                : hits.Skip(skip).Take(limits.SearchPageSize).ToArray();
            return new(query, pageHits, page, totalHits, skip + pageHits.Length < totalHits,
                scannedFiles, skipped, secretSkipped, scannedPdfs.AsReadOnly(), unreadableFiles.AsReadOnly(),
                truncated, redactedCount);
        }
        catch (FolderAccessException) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new FolderAccessException("The selected folder could not be searched safely.");
        }
    }

    public FolderFileRead Read(string selectedFolder, string relativePath, int maxBytes = FolderHelperProtocol.MaxFileBytes,
        int offset = 0, FolderHelperLimits? limits = null)
    {
        limits ??= FolderHelperLimits.Ollama;
        try
        {
            if (maxBytes < 1 || maxBytes > limits.MaxFileBytes)
                throw new FolderAccessException("The requested read exceeds Folder Helper's file-size limit.");
            if (offset < 0)
                throw new FolderAccessException("The requested read offset is invalid.");
            var root = NormalizeFolder(selectedFolder);
            var full = ResolveRelative(root, relativePath);
            var normalizedRel = Path.GetRelativePath(root, full);
            if (FolderSecretFilter.IsSecretFile(normalizedRel))
                return new(normalizedRel, "", 0, false, offset, offset, false, 0, "Secret file skipped for safety.");
            if (!IsSupportedFolderFile(full))
                return new(normalizedRel, "", 0, false, offset, offset, false, 0, "Unsupported file format.");

            using var handles = new Handles();
            handles.PinFolder(root);
            PinSubpath(handles, root, full, isDirectory: false);
            var stamp = handles.Open(full, false, allowReadOnly: true, readContent: true);
            var originalBytes = stamp.Size > long.MaxValue ? long.MaxValue : (long)stamp.Size;
            var ext = Path.GetExtension(full).ToLowerInvariant();

            if (ext is ".pdf" or ".docx")
            {
                if (stamp.Size > FolderHelperProtocol.MaxBinaryFileBytes)
                    return new(normalizedRel, "", originalBytes, true, offset, offset, false, 0, "File exceeds 10 MB limit.");
                var raw = ReadAllHandleBytes(handles[full], stamp.Size);
                var extracted = ext == ".pdf"
                    ? ExtractFolderPdf(raw, limits, out var reason, out var docTruncated)
                    : ExtractFolderDocx(raw, limits, out reason, out docTruncated);
                if (reason != null)
                    return new(normalizedRel, "", originalBytes, false, offset, offset, false, 0, reason);
                var redactedDoc = FolderSecretFilter.Redact(extracted, out var docRedacted);
                var totalUtf8 = Encoding.UTF8.GetByteCount(redactedDoc);
                var chunk = SliceUtf8(redactedDoc, offset, maxBytes, out var nextOffset, out var hasMore);
                return new(normalizedRel, chunk, totalUtf8, docTruncated || hasMore, offset, nextOffset, hasMore, docRedacted);
            }

            if ((ulong)offset >= stamp.Size && stamp.Size > 0)
                return new(normalizedRel, "", originalBytes, false, offset, (int)Math.Min(stamp.Size, int.MaxValue), false);

            var length = (int)Math.Min(stamp.Size - (ulong)offset, (ulong)maxBytes);
            var bytes = new byte[length];
            var read = 0;
            while (read < length)
            {
                var count = RandomAccess.Read(handles[full], bytes.AsSpan(read), offset + read);
                if (count == 0) break;
                read += count;
            }
            if (read != length) Array.Resize(ref bytes, read);
            var textBytes = bytes.AsSpan();
            var startTrim = 0;
            if (offset == 0 && textBytes.StartsWith(Encoding.UTF8.Preamble))
            {
                startTrim = Encoding.UTF8.Preamble.Length;
                textBytes = textBytes[startTrim..];
            }
            else if (offset > 0)
            {
                while (startTrim < Math.Min(3, textBytes.Length) && (textBytes[0] & 0b1100_0000) == 0b1000_0000)
                {
                    textBytes = textBytes[1..];
                    startTrim++;
                }
            }

            var hasMoreBytes = (long)offset + read < originalBytes;
            var text = DecodeChunk(textBytes, hasMoreBytes, out var endTrim);
            if (!IsSafeFolderText(text))
                return new(normalizedRel, "", originalBytes, false, offset, offset, false, 0, "File contains unsupported control or binary characters.");
            var next = offset + read - endTrim;
            if (next < offset) next = offset + read;
            var redacted = FolderSecretFilter.Redact(text, out var redactedCount);
            return new(normalizedRel, redacted, originalBytes, hasMoreBytes || offset > 0, offset, next, hasMoreBytes, redactedCount);
        }
        catch (FolderAccessException) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new FolderAccessException("The requested file is unavailable or could not be safely verified. No content was supplied.");
        }
        catch (DocumentException)
        {
            throw new FolderAccessException("The requested file is unavailable or points outside the selected folder. No content was supplied.");
        }
    }

    private static string ExtractTextForSearch(Microsoft.Win32.SafeHandles.SafeFileHandle handle, string path,
        ulong size, FolderHelperLimits limits, out string? notCheckedReason, out bool truncated)
    {
        notCheckedReason = null;
        truncated = false;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".pdf" or ".docx")
        {
            var raw = ReadAllHandleBytes(handle, size);
            var text = ext == ".pdf"
                ? ExtractFolderPdf(raw, limits, out notCheckedReason, out truncated)
                : ExtractFolderDocx(raw, limits, out notCheckedReason, out truncated);
            if (notCheckedReason != null) return "";
            if (text.Length > limits.MaxSearchParsedBytes)
            {
                truncated = true;
                return text[..limits.MaxSearchParsedBytes];
            }
            return text;
        }
        var length = (int)Math.Min(size, (ulong)limits.MaxSearchFileBytes);
        var bytes = new byte[length];
        var read = 0;
        while (read < length)
        {
            var count = RandomAccess.Read(handle, bytes.AsSpan(read), read);
            if (count == 0) break;
            read += count;
        }
        if (read != length) Array.Resize(ref bytes, read);
        var span = bytes.AsSpan();
        if (span.StartsWith(Encoding.UTF8.Preamble)) span = span[Encoding.UTF8.Preamble.Length..];
        string decoded;
        try { decoded = DecodeChunk(span, (ulong)read < size, out _); }
        catch (FolderAccessException)
        {
            notCheckedReason = "not valid UTF-8";
            return "";
        }
        if (!IsSafeFolderText(decoded))
        {
            notCheckedReason = "binary or control characters";
            return "";
        }
        return decoded;
    }

    private static byte[] ReadAllHandleBytes(Microsoft.Win32.SafeHandles.SafeFileHandle handle, ulong size)
    {
        var bytes = new byte[(int)size];
        var read = 0;
        while (read < bytes.Length)
        {
            var count = RandomAccess.Read(handle, bytes.AsSpan(read), read);
            if (count == 0) break;
            read += count;
        }
        if (read != bytes.Length) Array.Resize(ref bytes, read);
        return bytes;
    }

    private static string ExtractFolderPdf(byte[] bytes, FolderHelperLimits limits, out string? notCheckedReason, out bool truncated)
    {
        notCheckedReason = null;
        truncated = false;
        if (!bytes.AsSpan().StartsWith("%PDF-"u8) || bytes.AsSpan().IndexOf("%%EOF"u8) < 0)
        {
            notCheckedReason = "Invalid or incomplete PDF";
            return "";
        }
        try
        {
            using var pdf = PdfDocument.Open(bytes, new ParsingOptions
            {
                UseLenientParsing = false,
                MaxStackDepth = 64,
                FilterProvider = new LimitedFilters()
            });
            if (pdf.IsEncrypted)
            {
                notCheckedReason = "Encrypted PDF";
                return "";
            }
            var pageLimit = Math.Min(pdf.NumberOfPages, limits.MaxPdfPages);
            if (pdf.NumberOfPages > limits.MaxPdfPages) truncated = true;
            var builder = new StringBuilder();
            for (var i = 1; i <= pageLimit; i++)
            {
                var page = pdf.GetPage(i);
                var text = SanitizeExtractedText(ContentOrderTextExtractor.GetText(page));
                if (text == "\0")
                {
                    notCheckedReason = "PDF contains invalid binary text";
                    return "";
                }
                if (!string.IsNullOrWhiteSpace(text))
                {
                    if (builder.Length > 0) builder.AppendLine().AppendLine();
                    builder.Append($"[Page {i}]").AppendLine().Append(text.TrimEnd());
                }
                if (builder.Length >= limits.MaxDocxTextBytes)
                {
                    truncated = true;
                    break;
                }
            }
            var result = builder.ToString();
            if (string.IsNullOrWhiteSpace(result))
            {
                notCheckedReason = "Scanned PDF (no readable text)";
                return "";
            }
            return result;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            notCheckedReason = "Unreadable PDF";
            return "";
        }
    }

    private static string ExtractFolderDocx(byte[] bytes, FolderHelperLimits limits, out string? notCheckedReason, out bool truncated)
    {
        notCheckedReason = null;
        truncated = false;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
            var entry = archive.Entries.FirstOrDefault(e => e.FullName.Equals("word/document.xml", StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                notCheckedReason = "Invalid DOCX (missing document.xml)";
                return "";
            }
            var maxXmlBytes = Math.Min(4_194_304, limits.MaxDocxTextBytes * 4);
            using var entryStream = entry.Open();
            using var bounded = new MemoryStream();
            var buffer = new byte[16_384];
            int count;
            while ((count = entryStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (bounded.Length + count > maxXmlBytes)
                {
                    notCheckedReason = "DOCX content exceeds safety limit";
                    return "";
                }
                bounded.Write(buffer, 0, count);
            }
            bounded.Position = 0;

            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersFromEntities = 1024,
                MaxCharactersInDocument = maxXmlBytes
            };
            using var reader = XmlReader.Create(bounded, settings);
            var builder = new StringBuilder();
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    if (reader.LocalName == "t")
                    {
                        var text = SanitizeExtractedText(reader.ReadElementContentAsString());
                        if (text == "\0")
                        {
                            notCheckedReason = "DOCX contains invalid binary text";
                            return "";
                        }
                        builder.Append(text);
                    }
                    else if (reader.LocalName == "tab")
                    {
                        builder.Append('\t');
                    }
                    else if (reader.LocalName == "br")
                    {
                        builder.AppendLine();
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "p" && builder.Length > 0)
                {
                    builder.AppendLine();
                }
                if (builder.Length >= limits.MaxDocxTextBytes)
                {
                    truncated = true;
                    break;
                }
            }
            var result = builder.ToString().TrimEnd();
            if (string.IsNullOrWhiteSpace(result))
            {
                notCheckedReason = "DOCX contains no readable text";
                return "";
            }
            return result;
        }
        catch (Exception e) when (e is InvalidDataException or XmlException or IOException or NotSupportedException)
        {
            notCheckedReason = "Unreadable DOCX";
            return "";
        }
    }

    private static string DecodeChunk(ReadOnlySpan<byte> textBytes, bool truncated, out int trimmed)
    {
        trimmed = 0;
        try
        {
            return FolderUtf8.GetString(textBytes);
        }
        catch (DecoderFallbackException) when (truncated)
        {
            for (var trim = 1; trim <= Math.Min(3, textBytes.Length); trim++)
            {
                try
                {
                    trimmed = trim;
                    return FolderUtf8.GetString(textBytes[..^trim]);
                }
                catch (DecoderFallbackException) { }
            }
            trimmed = 0;
            throw new FolderAccessException("The requested file is not valid UTF-8 text.");
        }
        catch (DecoderFallbackException)
        {
            throw new FolderAccessException("The requested file is not valid UTF-8 text.");
        }
    }

    private static string SliceUtf8(string value, int offset, int maxBytes, out int nextOffset, out bool hasMore)
    {
        var allBytes = Encoding.UTF8.GetBytes(value);
        if (offset >= allBytes.Length)
        {
            nextOffset = allBytes.Length;
            hasMore = false;
            return "";
        }
        var start = offset;
        while (start < allBytes.Length && (allBytes[start] & 0b1100_0000) == 0b1000_0000) start++;
        var end = Math.Min(allBytes.Length, start + maxBytes);
        while (end > start && end < allBytes.Length && (allBytes[end] & 0b1100_0000) == 0b1000_0000) end--;
        nextOffset = end;
        hasMore = end < allBytes.Length;
        return Encoding.UTF8.GetString(allBytes.AsSpan(start, end - start));
    }

    private static void PinSubpath(Handles handles, string root, string full, bool isDirectory)
    {
        var parent = isDirectory ? full : Path.GetDirectoryName(full)!;
        var chain = new Stack<string>();
        while (!parent.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            if (!IsWithin(root, parent)) throw new FolderAccessException("The requested path is outside the selected folder.");
            chain.Push(parent);
            parent = Path.GetDirectoryName(parent) ?? throw new FolderAccessException("The requested path is invalid.");
        }
        while (chain.TryPop(out var directory)) handles.Open(directory, true);
    }

    private string NormalizeFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || folder.Length < 4 || folder.Length >= 260 ||
            folder.Any(char.IsControl) || folder.Contains('/') || folder.AsSpan(2).Contains(':') ||
            !char.IsAsciiLetter(folder[0]) || folder[1] != ':' || folder[2] != '\\' ||
            folder.EndsWith('.') || folder.EndsWith(' ') || Path.GetFullPath(folder) != folder ||
            new DriveInfo(folder[..3]).DriveType != DriveType.Fixed)
            throw new FolderAccessException("Select a regular folder on a local fixed drive. Folder links and network folders are not followed.");
        var normalized = folder.Length > 3 ? folder.TrimEnd('\\') : folder;
        if (isolatedRoot != null)
        {
            var testRoot = Path.GetFullPath(isolatedRoot).TrimEnd('\\') + Path.DirectorySeparatorChar;
            if (!normalized.StartsWith(testRoot, StringComparison.OrdinalIgnoreCase))
                throw new FolderAccessException("Isolated test mode allows Folder Helper access only beneath its temporary test folder.");
        }
        return normalized;
    }

    private static string ResolveRelative(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Length > 512 || relative.Any(char.IsControl) || relative.Contains(':'))
            throw new FolderAccessException("The requested path is outside the selected folder or invalid.");
        var normalized = relative.Replace('/', '\\').TrimEnd('\\');
        if (normalized.Length == 0 || normalized.StartsWith('\\') || Path.IsPathRooted(normalized) ||
            normalized.Split('\\').Any(part => part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ')))
            throw new FolderAccessException("The requested path is outside the selected folder or invalid.");
        var full = Path.GetFullPath(Path.Combine(root, normalized));
        if (!IsWithin(root, full)) throw new FolderAccessException("The requested path is outside the selected folder.");
        return full;
    }

    private static bool IsWithin(string root, string path) =>
        path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
