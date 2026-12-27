using NervOS.Core.Agents;

namespace NervOS.Application.Ports;

public sealed record FolderFileItem(string RelativePath, long Bytes);

public sealed record FolderFileList(IReadOnlyList<FolderFileItem> Items, int Skipped, bool Truncated,
    int Page = 1, int TotalMatched = 0, bool HasMore = false, int SecretSkipped = 0,
    int UnsupportedSkipped = 0, string? Subpath = null);

public sealed record FolderSearchHit(string RelativePath, string MatchType, int? Line, string Snippet);

public sealed record FolderSearchResult(string Query, IReadOnlyList<FolderSearchHit> Hits, int Page,
    int TotalHits, bool HasMore, int ScannedFiles, int Skipped, int SecretSkipped,
    IReadOnlyList<string> ScannedPdfs, IReadOnlyList<string> UnreadableFiles, bool Truncated, int RedactedCount);

public sealed record FolderFileRead(string RelativePath, string Text, long OriginalBytes, bool Truncated,
    int Offset = 0, int NextOffset = 0, bool HasMore = false, int RedactedCount = 0,
    string? NotCheckedReason = null);

public sealed class FolderAccessException(string message) : Exception(message);

public interface IFolderFiles
{
    void ValidateFolder(string selectedFolder);
    FolderFileList List(string selectedFolder, string? subpath = null, int page = 1, FolderHelperLimits? limits = null);
    FolderSearchResult Search(string selectedFolder, string query, string? subpath = null, int page = 1, FolderHelperLimits? limits = null);
    FolderFileRead Read(string selectedFolder, string relativePath, int maxBytes = FolderHelperProtocol.MaxFileBytes,
        int offset = 0, FolderHelperLimits? limits = null);
}
