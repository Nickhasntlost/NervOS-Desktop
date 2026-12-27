namespace NervOS.Application.Ports;

public sealed record FolderFileItem(string RelativePath, long Bytes);
public sealed record FolderFileList(IReadOnlyList<FolderFileItem> Items, int Skipped, bool Truncated);
public sealed record FolderFileRead(string RelativePath, string Text, long OriginalBytes, bool Truncated);

public sealed class FolderAccessException(string message) : Exception(message);

public interface IFolderFiles
{
    void ValidateFolder(string selectedFolder);
    FolderFileList List(string selectedFolder);
    FolderFileRead Read(string selectedFolder, string relativePath, int maxBytes = NervOS.Core.Agents.FolderHelperProtocol.MaxFileBytes);
}
