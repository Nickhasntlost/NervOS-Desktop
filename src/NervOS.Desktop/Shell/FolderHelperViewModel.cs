using System.IO;
using NervOS.Application.Engine;
using NervOS.Application.Ports;
using NervOS.Core.Agents;
using NervOS.Core.Writing;

namespace NervOS.Desktop.Shell;

public sealed partial class WritingViewModel
{
    private string folderHelperPath = "";
    private string folderHelperGoal = "";
    private Destination? folderHelperModel;
    private bool folderHelperConsent;
    private string folderHelperMessage = "";

    public FolderHelperSnapshot FolderHelperState { get; set; } = new(null, false, "No Folder Helper run", "", null, Array.Empty<FolderHelperStep>());
    public IReadOnlyList<Destination> FolderHelperModels =>
        !session.Models.LocalOnly && session.Models.Connected &&
        session.Models.Connection?.Target is { Provider: Provider.Numes } numes && session.Models.CanUse(numes)
            ? [.. session.Models.LocalModels, numes]
            : session.Models.LocalModels;
    public bool FolderHelperSelectedIsNumes => FolderHelperModel?.Provider == Provider.Numes;
    public string FolderHelperConsentLabel => FolderHelperSelectedIsNumes
        ? $"I approve this Folder Helper run. My goal and the contents of the files read will be sent to Numes and the model's provider ({FolderHelperModel!.Model}) with data_collection: \"deny\"."
        : "I approve this local Folder Helper run, including the goal and read-only access to the selected folder.";
    public string FolderHelperModelGuidance => session.Models.LocalOnly
        ? "Local-only mode is on. Numes cloud requests are blocked; choose a verified local Ollama model."
        : session.Models.Connected && session.Models.Connection?.Target.Provider == Provider.Numes
            ? "Numes is connected. Your goal and the files read are sent to Numes and the model's provider with data_collection: \"deny\"."
            : "Add your Numes API key in Settings → Cloud connection to use deepseek/deepseek-v4.1-flash:free, or check local Ollama models.";
    public IReadOnlyList<FolderHelperStep> FolderHelperSteps => FolderHelperState.Steps;
    public bool HasFolderHelperSteps => FolderHelperState.Steps.Count > 0;
    public bool HasFolderHelperAnswer => !string.IsNullOrEmpty(FolderHelperState.FinalAnswer);
    public Destination? FolderHelperModel
    {
        get => folderHelperModel;
        set { if (value != null && value != folderHelperModel) { folderHelperModel = value; folderHelperConsent = false; Refresh(); } }
    }
    public string FolderHelperGoal
    {
        get => folderHelperGoal;
        set { if (value != folderHelperGoal) { folderHelperGoal = value; folderHelperConsent = false; Refresh(); } }
    }
    public bool FolderHelperConsent
    {
        get => folderHelperConsent;
        set { folderHelperConsent = value; Refresh(); }
    }
    public string FolderHelperMessage
    {
        get => folderHelperMessage.Length > 0 ? folderHelperMessage : FolderHelperState.Message;
        private set { folderHelperMessage = value; }
    }
    public string FolderHelperFolderLabel => string.IsNullOrEmpty(folderHelperPath) ? "No folder selected" : Path.GetFileName(folderHelperPath.TrimEnd(Path.DirectorySeparatorChar));
    public bool FolderHelperActive => FolderHelperState.Active;
    public bool FolderHelperEditable => !Busy && !FolderHelperActive;
    public bool FolderHelperCanStart => FolderHelperEditable && folderHelperConsent &&
        !string.IsNullOrWhiteSpace(folderHelperPath) && FolderHelperProtocol.IsValidGoal(folderHelperGoal) &&
        folderHelperModel != null && (folderHelperModel.Local || folderHelperModel.Provider == Provider.Numes && !session.Models.LocalOnly) &&
        session.Models.CanUse(folderHelperModel);
    public string FolderHelperPermissionSummary =>
        $"List files: {session.Tools.Permission(ToolAgent.FolderHelper, ToolRegistry.FolderList)} · Read files: {session.Tools.Permission(ToolAgent.FolderHelper, ToolRegistry.FolderRead)}";

    public void ChooseFolderForHelper(string path)
    {
        if (!FolderHelperEditable || string.IsNullOrWhiteSpace(path)) return;
        folderHelperPath = path;
        folderHelperConsent = false;
        FolderHelperMessage = "";
        Refresh();
    }

    public void SetFolderHelperPermission(ToolPermission permission)
    {
        if (!FolderHelperEditable) return;
        var list = session.Tools.SetPermission(ToolAgent.FolderHelper, ToolRegistry.FolderList, permission);
        var read = session.Tools.SetPermission(ToolAgent.FolderHelper, ToolRegistry.FolderRead, permission);
        FolderHelperMessage = list && read ? $"Folder Helper read permissions set to {permission}." : "Folder Helper permissions could not be changed.";
        Refresh();
    }

    public async Task RefreshFolderHelperModelsAsync()
    {
        if (!FolderHelperEditable) return;
        FolderHelperMessage = "Checking local Ollama models…";
        Refresh();
        await DiscoverAsync();
        folderHelperModel = FolderHelperModels.FirstOrDefault(m => m == folderHelperModel) ?? FolderHelperModels.FirstOrDefault();
        FolderHelperMessage = FolderHelperModels.Count == 0
            ? "No verified local Ollama models or connected Numes model are available."
            : "Models checked.";
        Refresh();
    }

    public async Task StartFolderHelperAsync()
    {
        if (!FolderHelperCanStart || folderHelperModel == null) return;
        var folder = folderHelperPath;
        var goal = folderHelperGoal;
        var model = folderHelperModel;
        Busy = true;
        FolderHelperMessage = "Submitting the approved run to the local queue…";
        Refresh();
        try
        {
            var admission = await Task.Run(() => new { Completion = session.FolderHelper.StartAsync(folder, goal, model, approved: true) });
            var admitted = !(admission.Completion.IsCompletedSuccessfully && admission.Completion.Result.TaskId == null);
            if (!admitted)
            {
                var reply = admission.Completion.Result;
                FolderHelperMessage = reply.Text ?? Explain(reply.Failure);
            }
            else
            {
                FolderHelperState = session.FolderHelper.Snapshot;
                FolderHelperMessage = "";
                folderHelperPath = "";
                folderHelperGoal = "";
                folderHelperConsent = false;
            }
        }
        catch (StorageException) { FolderHelperMessage = Explain(Failure.Storage); }
        finally
        {
            Busy = false;
            Refresh();
        }
    }

    public void CancelFolderHelper() => session.FolderHelper.CancelRun();

    public void DismissFolderHelper()
    {
        session.FolderHelper.DismissRun();
        folderHelperPath = "";
        folderHelperGoal = "";
        folderHelperConsent = false;
        FolderHelperMessage = "";
        Refresh();
    }
}
