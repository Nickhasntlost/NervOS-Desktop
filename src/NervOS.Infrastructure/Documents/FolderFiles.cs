using System.Text;
using NervOS.Application.Ports;
using NervOS.Core.Agents;
using NervOS.Core.Writing;

namespace NervOS.Infrastructure.Documents;

public sealed partial class LocalDocuments
{
    private static readonly UTF8Encoding FolderUtf8 = new(false, true);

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

    public FolderFileList List(string selectedFolder)
    {
        try
        {
            var root = NormalizeFolder(selectedFolder);
            using var handles = new Handles();
            handles.PinFolder(root);
            var pending = new Stack<(string Path, int Depth)>();
            pending.Push((root, 0));
            var files = new List<FolderFileItem>();
            var scanned = 0;
            var skipped = 0;
            var truncated = false;
            while (pending.Count > 0)
            {
                var (directory, depth) = pending.Pop();
                try
                {
                    foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                    {
                        if (scanned++ >= FolderHelperProtocol.MaxEnumeratedItems)
                        {
                            truncated = true;
                            skipped += pending.Count + 1;
                            pending.Clear();
                            break;
                        }
                        try
                        {
                            var attributes = File.GetAttributes(path);
                            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Hidden | FileAttributes.System)) != 0)
                            {
                                skipped++;
                                continue;
                            }
                            if (attributes.HasFlag(FileAttributes.Directory))
                            {
                                if (depth >= FolderHelperProtocol.MaxDepth)
                                {
                                    skipped++;
                                    continue;
                                }
                                handles.Open(path, true);
                                pending.Push((path, depth + 1));
                                continue;
                            }
                            var extension = Path.GetExtension(path);
                            if (!extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) &&
                                !extension.Equals(".md", StringComparison.OrdinalIgnoreCase))
                            {
                                skipped++;
                                continue;
                            }
                            var stamp = handles.Open(path, false, allowReadOnly: true);
                            if (files.Count >= FolderHelperProtocol.MaxListingItems)
                            {
                                truncated = true;
                                skipped++;
                                continue;
                            }
                            files.Add(new(Path.GetRelativePath(root, path), stamp.Size > long.MaxValue ? long.MaxValue : (long)stamp.Size));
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
            files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath));
            return new(files.AsReadOnly(), skipped, truncated);
        }
        catch (FolderAccessException) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new FolderAccessException("The selected folder could not be listed safely. Some entries may have been skipped.");
        }
    }

    public FolderFileRead Read(string selectedFolder, string relativePath, int maxBytes = FolderHelperProtocol.MaxFileBytes)
    {
        try
        {
            if (maxBytes is < 1 or > FolderHelperProtocol.MaxFileBytes)
                throw new FolderAccessException("The requested read exceeds Folder Helper's file-size limit.");
            var root = NormalizeFolder(selectedFolder);
            var full = ResolveRelative(root, relativePath);
            var extension = Path.GetExtension(full);
            if (!extension.Equals(".txt", StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(".md", StringComparison.OrdinalIgnoreCase))
                throw new FolderAccessException("Only .txt and .md files inside the selected folder can be read.");
            using var handles = new Handles();
            handles.PinFolder(root);
            var parent = Path.GetDirectoryName(full)!;
            var chain = new Stack<string>();
            while (!parent.Equals(root, StringComparison.OrdinalIgnoreCase))
            {
                if (!IsWithin(root, parent)) throw new FolderAccessException("The requested path is outside the selected folder.");
                chain.Push(parent);
                parent = Path.GetDirectoryName(parent) ?? throw new FolderAccessException("The requested path is invalid.");
            }
            while (chain.TryPop(out var directory)) handles.Open(directory, true);
            var stamp = handles.Open(full, false, allowReadOnly: true, readContent: true);
            var originalBytes = stamp.Size > long.MaxValue ? long.MaxValue : (long)stamp.Size;
            var length = (int)Math.Min(stamp.Size, (ulong)maxBytes);
            var bytes = new byte[length];
            var read = 0;
            while (read < length)
            {
                var count = RandomAccess.Read(handles[full], bytes.AsSpan(read), read);
                if (count == 0) break;
                read += count;
            }
            if (read != length) Array.Resize(ref bytes, read);
            var textBytes = bytes.AsSpan();
            if (textBytes.StartsWith(Encoding.UTF8.Preamble)) textBytes = textBytes[Encoding.UTF8.Preamble.Length..];
            var truncated = originalBytes > read;
            string text;
            try
            {
                text = FolderUtf8.GetString(textBytes);
            }
            catch (DecoderFallbackException) when (truncated)
            {
                text = "";
                var decoded = false;
                for (var trim = 1; trim <= Math.Min(3, textBytes.Length); trim++)
                {
                    try
                    {
                        text = FolderUtf8.GetString(textBytes[..^trim]);
                        decoded = true;
                        break;
                    }
                    catch (DecoderFallbackException) { }
                }
                if (!decoded) throw new FolderAccessException("The requested file is not valid UTF-8 text.");
            }
            catch (DecoderFallbackException)
            {
                throw new FolderAccessException("The requested file is not valid UTF-8 text.");
            }
            if (!Review.IsPlainText(text)) throw new FolderAccessException("The requested file contains unsupported control characters and was not supplied.");
            return new(Path.GetRelativePath(root, full), text, originalBytes, truncated);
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
        var normalized = relative.Replace('/', '\\');
        if (normalized.StartsWith('\\') || Path.IsPathRooted(normalized) ||
            normalized.Split('\\').Any(part => part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ')))
            throw new FolderAccessException("The requested path is outside the selected folder or invalid.");
        var full = Path.GetFullPath(Path.Combine(root, normalized));
        if (!IsWithin(root, full)) throw new FolderAccessException("The requested path is outside the selected folder.");
        return full;
    }

    private static bool IsWithin(string root, string path) =>
        path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
