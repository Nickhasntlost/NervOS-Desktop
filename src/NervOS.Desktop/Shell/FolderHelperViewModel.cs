using System.IO;
using NervOS.Application.Engine;
using NervOS.Application.Ports;
using NervOS.Core.Agents;
using NervOS.Core.Writing;

namespace NervOS.Desktop.Shell;

public sealed record FolderHelperDisplayStep(int Number, string Label, string Detail);

public sealed record FolderHelperTurn(Guid? TaskId, string Question, bool Active, string Status,
    string Message, string? FinalAnswer, IReadOnlyList<FolderHelperStep> Steps)
{
    public bool HasSteps => Steps.Count > 0;
    public bool HasAnswer => !string.IsNullOrEmpty(FinalAnswer);
    public bool ShowMessage => !HasAnswer && !string.IsNullOrEmpty(Message);
    public bool ShowStatusBadge => Active || !HasAnswer;
    public string AnswerBody => SplitAnswer(FinalAnswer).Body;
    public string FilesReadLabel => SplitAnswer(FinalAnswer).FilesRead;
    public bool HasFilesRead => FilesReadLabel.Length > 0;
    public string NotCheckedLabel => SplitAnswer(FinalAnswer).NotChecked;
    public bool HasNotChecked => NotCheckedLabel.Length > 0;
    public IReadOnlyList<FolderHelperDisplayStep> DisplaySteps =>
        (HasAnswer ? Steps.Where(step => step.Action != "Finish") : Steps)
        .Select(step => new FolderHelperDisplayStep(step.Number, FriendlyAction(step.Action), step.Detail))
        .ToArray();
    public bool HasDisplaySteps => DisplaySteps.Count > 0;
    public bool ExpandSteps => Active || Steps.Any(step => step.Action is "Context notice" or "Invalid model reply");
    public string StepsLabel
    {
        get
        {
            var items = DisplaySteps;
            if (items.Count == 0) return "";
            var actions = string.Join(", ", items.Select(step => step.Label).Distinct());
            return $"{items.Count} {(items.Count == 1 ? "step" : "steps")} · {actions}";
        }
    }

    public static string FriendlyAction(string action) => action switch
    {
        "list_files" => "Listed files",
        "search_files" => "Searched files",
        "read_file" => "Read file",
        "Finish" => "Finished",
        "Context notice" => "Trimmed to fit",
        "Invalid model reply" => "Invalid reply",
        _ => action
    };

    private static (string Body, string FilesRead, string NotChecked) SplitAnswer(string? finalAnswer)
    {
        if (string.IsNullOrEmpty(finalAnswer)) return ("", "", "");
        var body = finalAnswer;
        var notChecked = "";
        const string notCheckedMarker = "\n\nNot checked:\n";
        var ncIndex = body.LastIndexOf(notCheckedMarker, StringComparison.Ordinal);
        if (ncIndex >= 0)
        {
            var ncLines = body[(ncIndex + notCheckedMarker.Length)..]
                .Split('\n')
                .Select(line => line.Trim().TrimStart('-').Trim())
                .Where(line => line.Length > 0)
                .ToArray();
            notChecked = ncLines.Length == 0 ? "" : "Not checked: " + string.Join("; ", ncLines);
            body = body[..ncIndex];
        }

        const string marker = "\n\nFiles read:";
        var index = body.LastIndexOf(marker, StringComparison.Ordinal);
        if (index < 0) return (body.TrimEnd(), "", notChecked);
        var text = body[..index].TrimEnd();
        var raw = body[(index + marker.Length)..].Trim();
        if (raw.Equals("none", StringComparison.OrdinalIgnoreCase)) return (text, "Files read: none", notChecked);
        var files = raw.Split('\n')
            .Select(line => line.Trim().TrimStart('-').Trim())
            .Where(line => line.Length > 0)
            .ToArray();
        return (text, files.Length == 0 ? "Files read: none" : "Files read: " + string.Join(", ", files), notChecked);
    }
}

public sealed partial class WritingViewModel
{
    private string folderHelperPath = "";
    private string folderHelperGoal = "";
    private Destination? folderHelperModel;
    private bool folderHelperConsent;
    private string folderHelperApprovedFolder = "";
    private Destination? folderHelperApprovedModel;
    private Connection? folderHelperApprovedNumesConnection;
    private string folderHelperMessage = "";
    private bool folderHelperSetupOpen = true;
    private readonly List<FolderHelperTurn> folderHelperTurns = [];
    private Guid? activeFolderTurnId;

    public FolderHelperSnapshot FolderHelperState { get; set; } = new(null, false, "No Folder Helper run", "", null, Array.Empty<FolderHelperStep>());
    public IReadOnlyList<FolderHelperTurn> FolderHelperTurns => folderHelperTurns.ToArray();
    public bool HasFolderHelperTurns => folderHelperTurns.Count > 0;
    public bool EmptyFolderHelperTurns => folderHelperTurns.Count == 0;
    public bool FolderHelperSetupOpen
    {
        get => folderHelperSetupOpen || string.IsNullOrWhiteSpace(folderHelperPath) || folderHelperModel == null;
        set { folderHelperSetupOpen = value; Refresh(); }
    }
    public string FolderHelperSetupToggleLabel => FolderHelperSetupOpen ? "Hide setup" : "Setup";
    public string FolderHelperNotActiveLabel => FolderHelperActive ? "Stop" : "Send";
    public bool FolderHelperNotActive => !FolderHelperActive;
    public string FolderHelperHeaderContext
    {
        get
        {
            var model = folderHelperModel == null ? "No model" : folderHelperModel.Provider == Provider.Numes ? "Numes" : folderHelperModel.Model;
            return $"{FolderHelperFolderLabel} · {model}";
        }
    }
    public bool FolderHelperHasErrorNotice => folderHelperMessage.Length > 0;
    public string FolderHelperComposerHint
    {
        get
        {
            if (folderHelperMessage.Length > 0) return folderHelperMessage;
            if (!FolderHelperApprovedForChat)
                return "Pick a folder and model, then approve once for this chat · Memory-only";
            var limits = folderHelperModel == null ? FolderHelperLimits.Ollama : FolderHelperLimits.For(folderHelperModel);
            return $"Memory-only · 10 steps / {limits.MaxTotalReadBytes / 1024} KiB / {limits.MaxDuration.TotalMinutes:0} min · Enter to send, Shift+Enter for new line";
        }
    }
    public IReadOnlyList<Destination> FolderHelperModels =>
        !session.Models.LocalOnly && session.Models.Connected &&
        session.Models.Connection?.Target is { Provider: Provider.Numes } numes && session.Models.CanUse(numes)
            ? [.. session.Models.LocalModels, numes]
            : session.Models.LocalModels;
    public bool FolderHelperSelectedIsNumes => FolderHelperModel?.Provider == Provider.Numes;
    public string FolderHelperConsentLabel => FolderHelperSelectedIsNumes
        ? $"I approve this Folder Helper chat for the selected folder and {FolderHelperModel!.Model}. Content from any supported file in this folder and its subfolders, along with earlier messages, may be sent to Numes and the model's provider with data_collection: \"deny\". Secret files (.env, keys, certs, appsettings*.json, *.tfvars) are skipped and obvious keys/passwords are masked."
        : "I approve this local Folder Helper chat for the selected folder. Content from any supported file in this folder and its subfolders, along with earlier messages, may be sent to this local Ollama model. Secret files (.env, keys, certs, appsettings*.json, *.tfvars) are skipped and obvious keys/passwords are masked.";
    public string FolderHelperModelGuidance => session.Models.LocalOnly
        ? "Local-only mode is on. Numes cloud requests are blocked; choose a verified local Ollama model."
        : session.Models.Connected && session.Models.Connection?.Target.Provider == Provider.Numes
            ? "Numes is connected (100 KB/call, 256 KiB reads, 5 min/turn). Content from supported files in this folder and subfolders may be sent to Numes and the model's provider with data_collection: \"deny\"."
            : "Add your Numes API key in Settings → Cloud connection to use deepseek/deepseek-v4.1-flash:free, or check local Ollama models.";
    public IReadOnlyList<FolderHelperStep> FolderHelperSteps => FolderHelperState.Steps;
    public bool HasFolderHelperSteps => FolderHelperState.Steps.Count > 0;
    public bool HasFolderHelperAnswer => !string.IsNullOrEmpty(FolderHelperState.FinalAnswer);

    public bool FolderHelperApprovedForChat
    {
        get
        {
            SyncFolderHelperApproval();
            return folderHelperConsent &&
                !string.IsNullOrWhiteSpace(folderHelperPath) &&
                string.Equals(folderHelperApprovedFolder, folderHelperPath, StringComparison.OrdinalIgnoreCase) &&
                folderHelperModel != null &&
                folderHelperApprovedModel == folderHelperModel;
        }
    }
    public bool FolderHelperNeedsApproval => !FolderHelperApprovedForChat;
    public string FolderHelperApprovalStatus => FolderHelperApprovedForChat
        ? $"Approved for this chat · {FolderHelperFolderLabel} · {folderHelperModel}"
        : "Approval required before sending.";

    public Destination? FolderHelperModel
    {
        get => folderHelperModel;
        set
        {
            if (value == null || value == folderHelperModel || !FolderHelperEditable) return;
            ResetFolderHelperChat();
            folderHelperModel = value;
            Refresh();
        }
    }
    public string FolderHelperGoal
    {
        get => folderHelperGoal;
        set
        {
            if (folderHelperGoal == value) return;
            folderHelperGoal = value;
            Refresh();
        }
    }
    public bool FolderHelperConsent
    {
        get => FolderHelperApprovedForChat;
        set
        {
            if (value && folderHelperModel != null && !string.IsNullOrWhiteSpace(folderHelperPath))
            {
                if (folderHelperModel.Provider == Provider.Numes &&
                    (session.Models.LocalOnly || !session.Models.Connected || session.Models.Connection?.Target != folderHelperModel))
                {
                    ClearFolderHelperApproval();
                }
                else
                {
                    folderHelperConsent = true;
                    folderHelperApprovedFolder = folderHelperPath;
                    folderHelperApprovedModel = folderHelperModel;
                    folderHelperApprovedNumesConnection = folderHelperModel.Provider == Provider.Numes
                        ? session.Models.Connection
                        : null;
                }
            }
            else
            {
                ClearFolderHelperApproval();
            }
            Refresh();
        }
    }
    public string FolderHelperMessage
    {
        get => folderHelperMessage.Length > 0 ? folderHelperMessage : FolderHelperState.Message;
        private set { folderHelperMessage = value; }
    }
    public string FolderHelperFolderLabel => string.IsNullOrEmpty(folderHelperPath) ? "No folder selected" : Path.GetFileName(folderHelperPath.TrimEnd(Path.DirectorySeparatorChar));
    public bool FolderHelperActive => FolderHelperState.Active;
    public bool FolderHelperEditable => !FolderHelperSubmitting && !FolderHelperActive;
    public bool FolderHelperCanStart
    {
        get
        {
            SyncFolderHelperApproval();
            return FolderHelperEditable && !ConnectionBusy && FolderHelperApprovedForChat &&
                !string.IsNullOrWhiteSpace(folderHelperPath) && FolderHelperProtocol.IsValidGoal(folderHelperGoal) &&
                folderHelperModel != null &&
                (folderHelperModel.Local || folderHelperModel.Provider == Provider.Numes && !session.Models.LocalOnly) &&
                session.Models.CanUse(folderHelperModel);
        }
    }
    public string FolderHelperPermissionSummary =>
        $"List: {session.Tools.Permission(ToolAgent.FolderHelper, ToolRegistry.FolderList)} · Search: {session.Tools.Permission(ToolAgent.FolderHelper, ToolRegistry.FolderSearch)} · Read: {session.Tools.Permission(ToolAgent.FolderHelper, ToolRegistry.FolderRead)}";

    private void ClearFolderHelperApproval()
    {
        folderHelperConsent = false;
        folderHelperApprovedFolder = "";
        folderHelperApprovedModel = null;
        folderHelperApprovedNumesConnection = null;
    }

    private void SyncFolderHelperApproval()
    {
        if (folderHelperApprovedNumesConnection != null &&
            (session.Models.LocalOnly || !session.Models.Connected ||
             session.Models.Connection != folderHelperApprovedNumesConnection))
        {
            ClearFolderHelperApproval();
        }
    }

    private void ResetFolderHelperChat()
    {
        folderHelperGoal = "";
        ClearFolderHelperApproval();
        folderHelperTurns.Clear();
        activeFolderTurnId = null;
        FolderHelperMessage = "";
        session.FolderHelper.DismissRun();
        FolderHelperState = session.FolderHelper.Snapshot;
    }

    public void ChooseFolderForHelper(string path)
    {
        if (!FolderHelperEditable || string.IsNullOrWhiteSpace(path)) return;
        if (!string.Equals(path, folderHelperPath, StringComparison.OrdinalIgnoreCase))
        {
            ResetFolderHelperChat();
            folderHelperPath = path;
        }
        Refresh();
    }

    public void SetFolderHelperPermission(ToolPermission permission)
    {
        if (!FolderHelperEditable) return;
        var list = session.Tools.SetPermission(ToolAgent.FolderHelper, ToolRegistry.FolderList, permission);
        var search = session.Tools.SetPermission(ToolAgent.FolderHelper, ToolRegistry.FolderSearch, permission);
        var read = session.Tools.SetPermission(ToolAgent.FolderHelper, ToolRegistry.FolderRead, permission);
        FolderHelperMessage = list && search && read ? $"Folder Helper read permissions set to {permission}." : "Folder Helper permissions could not be changed.";
        Refresh();
    }

    public async Task RefreshFolderHelperModelsAsync()
    {
        if (!FolderHelperEditable) return;
        FolderHelperMessage = "Checking local Ollama models…";
        Refresh();
        await DiscoverAsync();
        var next = FolderHelperModels.FirstOrDefault(m => m == folderHelperModel) ?? FolderHelperModels.FirstOrDefault();
        if (next != folderHelperModel)
        {
            ResetFolderHelperChat();
            folderHelperModel = next;
        }
        FolderHelperMessage = FolderHelperModels.Count == 0
            ? "No verified local Ollama models or connected Numes model are available."
            : "Models checked.";
        Refresh();
    }

    public void ApplyFolderHelperSnapshot(FolderHelperSnapshot snapshot)
    {
        FolderHelperState = snapshot;
        if (snapshot.TaskId != null && activeFolderTurnId == snapshot.TaskId)
        {
            var index = folderHelperTurns.FindIndex(t => t.TaskId == snapshot.TaskId);
            if (index >= 0)
            {
                folderHelperTurns[index] = folderHelperTurns[index] with
                {
                    Active = snapshot.Active,
                    Status = snapshot.Status,
                    Message = snapshot.Message,
                    FinalAnswer = snapshot.FinalAnswer,
                    Steps = snapshot.Steps
                };
            }
            if (!snapshot.Active) activeFolderTurnId = null;
        }
        Refresh();
    }

    public async Task StartFolderHelperAsync()
    {
        SyncFolderHelperApproval();
        if (!FolderHelperCanStart || folderHelperModel == null) return;
        var folder = folderHelperPath;
        var goal = folderHelperGoal;
        var model = folderHelperModel;
        var history = folderHelperTurns
            .Where(t => !string.IsNullOrWhiteSpace(t.FinalAnswer))
            .Select(t => new FolderHelperExchange(t.Question, t.FinalAnswer!))
            .ToArray();
        FolderHelperSubmitting = true;
        FolderHelperMessage = "Submitting your question to the queue…";
        Refresh();
        try
        {
            var admission = await Task.Run(() => new { Completion = session.FolderHelper.StartAsync(folder, goal, model, approved: true, history) });
            var admitted = !(admission.Completion.IsCompletedSuccessfully && admission.Completion.Result.TaskId == null);
            if (!admitted)
            {
                var reply = admission.Completion.Result;
                FolderHelperMessage = reply.Text ?? Explain(reply.Failure);
            }
            else
            {
                var snapshot = session.FolderHelper.Snapshot;
                var taskId = snapshot.TaskId ?? (admission.Completion.IsCompletedSuccessfully ? admission.Completion.Result.TaskId : null);
                var existing = taskId == null ? -1 : folderHelperTurns.FindIndex(t => t.TaskId == taskId);
                var turn = new FolderHelperTurn(taskId, goal, snapshot.Active, snapshot.Status,
                    snapshot.Message, snapshot.FinalAnswer, snapshot.Steps);
                if (existing >= 0) folderHelperTurns[existing] = turn;
                else folderHelperTurns.Add(turn);
                activeFolderTurnId = snapshot.Active ? taskId : null;
                FolderHelperState = snapshot;
                FolderHelperMessage = "";
                folderHelperGoal = "";
                folderHelperSetupOpen = false;
            }
        }
        catch (StorageException) { FolderHelperMessage = Explain(Failure.Storage); }
        finally
        {
            FolderHelperSubmitting = false;
            Refresh();
        }
    }

    public void CancelFolderHelper() => session.FolderHelper.CancelRun();

    public void NewFolderHelperChat()
    {
        if (!FolderHelperEditable) return;
        ResetFolderHelperChat();
        Refresh();
    }

    public void ToggleFolderHelperSetup()
    {
        folderHelperSetupOpen = !FolderHelperSetupOpen;
        Refresh();
    }

    public void DismissFolderHelper() => NewFolderHelperChat();
}
