using NervOS.Application.Ports;
using NervOS.Core.Writing;

namespace NervOS.Application.Engine;

public sealed record FolderHelperExchange(string Question, string Answer);
public sealed record FolderHelperStep(int Number, string Action, string Detail);
public sealed record FolderHelperSnapshot(Guid? TaskId, bool Active, string Status, string Message,
    string? FinalAnswer, IReadOnlyList<FolderHelperStep> Steps);

public interface IFolderHelperManager
{
    FolderHelperSnapshot Snapshot { get; }
    event Action<FolderHelperSnapshot>? RunChanged;
    Task<Reply> StartAsync(string selectedFolder, string goal, Destination model, bool approved,
        IReadOnlyList<FolderHelperExchange>? history = null);
    void CancelRun();
    void DismissRun();
}
