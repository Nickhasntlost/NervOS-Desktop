using System.ComponentModel;
using NervOS.Application.Engine;
using NervOS.Application.Ports;
using NervOS.Core.Agents;
using NervOS.Core.Writing;

namespace NervOS.Desktop.Shell;

public sealed partial class WritingViewModel(IAgentEngine session, ISignIn? signIn = null, ILocalRegistrations? registrations = null, IPackageFiles? packageFiles = null) : INotifyPropertyChanged
{
    private CancellationTokenSource? check;
    private Review? review;
    private string draft = "";
    private bool consent;
    private bool onPage;
    private Action<EngineEvent>? queueChanged;
    private Action<FolderHelperSnapshot>? folderHelperChanged;
    public void Detach()
    {
        if (queueChanged != null) session.Tasks.Changed -= queueChanged;
        if (folderHelperChanged != null) session.FolderHelper.RunChanged -= folderHelperChanged;
        queueChanged = null;
        folderHelperChanged = null;
    }
    private Destination selected = Destination.Supported[0];
    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<Destination> Models => Destination.Supported;
    public Destination Selected
    {
        get => selected;
        set
        {
            if (value == null || value == selected) return;
            selected = value;
            DiscardReview();
            ConnectionMessage = "Test this model with its own key to replace the active connection.";
            Refresh();
        }
    }

    public string Draft
    {
        get => draft;
        set
        {
            if (draft == value || !DraftIdle) return;
            justSaved = null;
            draft = value;
            draftVersion++;
            var reviewed = review != null;
            if (reviewed) DiscardReview();
            Message = "";
            if (!reviewed)
            {
                foreach (var property in new[] { nameof(SavedNotice), nameof(Draft), nameof(DraftLabel), nameof(TaskAction), nameof(Message), nameof(Reviewing), nameof(Consent), nameof(CanSubmit) })
                    PropertyChanged?.Invoke(this, new(property));
            }
            else Refresh();
        }
    }

    public bool Consent
    {
        get => consent;
        set
        {
            consent = value;
            PropertyChanged?.Invoke(this, new(nameof(CanSubmit)));
        }
    }

    public bool Ready => !ChangingPrivacy && current.Agent?.Enabled != false && Target != null && session.Models.CanUse(Target);
    public bool HasConnection => session.Models.Connection != null;
    public bool SameProvider => session.Models.Connected && session.Models.Connection?.Target.Provider == Selected.Provider;
    public string Active => session.Models.Connected ? $"Connected  ·  {session.Models.Connection!.Target}" +
        (session.Models.Connection.Remember ? "  ·  Remembered" : "  ·  This session") : "No verified connection";
    public bool CloudBusy { get; private set; }
    public bool ResultsBusy { get; private set; }
    public bool DraftBusy { get; private set; }
    public bool ProfileBusy { get; private set; }
    public bool ToolsBusy { get; private set; }
    public bool FolderHelperSubmitting { get; private set; }
    public bool ConnectionBusy => CloudBusy || Discovering;
    public bool CloudIdle => !ConnectionBusy;
    public bool LocalIdle => !ConnectionBusy;
    public bool ResultsIdle => !ResultsBusy;
    public bool CanDeleteResult => !ResultsBusy && !DraftBusy && !ConnectionBusy && !ProfileBusy;
    public bool DraftIdle => !DraftBusy && !ProfileBusy;
    public bool EditorIdle => !ProfileBusy && !DraftBusy && !ToolsBusy;
    public bool ToolsIdle => !ToolsBusy && !CallingTool && !ProfileBusy;
    public bool ApprovalIdle => !ToolsBusy && !CallingTool;
    public bool ExternalIdle => ToolsIdle;
    public bool Busy => ConnectionBusy || ResultsBusy || DraftBusy || ProfileBusy || ToolsBusy || ContactingServer || CallingTool || FolderHelperSubmitting;
    public bool Idle => !Busy;
    public bool Checking => check != null;
    public bool Sending => ActiveCount > 0;
    public string ReviewedText => review?.Text ?? "";
    public bool Reviewing => review != null;
    public bool Editing => !Comparing;
    public bool CanSubmit => Reviewing && consent && Ready && DraftIdle && !ConnectionBusy && !ResultsBusy && !Full;
    public string Instructions => review?.Prompt ?? current.Agent?.Instructions ?? current.Template.InstructionsFor(Concise);
    public string ConnectionMessage { get; private set; } = "";
    public string Message { get; private set; } = "";
    public string HistoryMessage { get; private set; } = "";
    public string Original { get; private set; } = "";
    public string Output { get; private set; } = "";
    public bool ShowOriginal => Original.Length > 0;
    public bool Comparing => Output.Length > 0;
    public string SavedText { get; private set; } = "";
    public Entry? Opened { get; private set; }
    public bool ShowingResult => Opened != null;
    public IReadOnlyList<Entry> History { get; private set; } = [];
    public IEnumerable<Entry> Results => History.Where(e => e.HasResult);
    public bool EmptyHistory => !History.Any();
    public bool EmptyResults => !Results.Any();
    public bool Unsaved { get; private set; }

    private void Refresh()
    {
        SyncFolderHelperApproval();
        SyncRun();
        SyncExternal();
        PropertyChanged?.Invoke(this, new(null));
    }

    public async Task InitializeAsync()
    {
        var state = await Task.Run(session.Restore);
        Options = await Task.Run(session.Options);
        startAtSignIn = await Task.Run(() => signIn?.Enabled == true);
        if (SynchronizationContext.Current is System.Windows.Threading.DispatcherSynchronizationContext ui)
        {
            Detach();
            queueChanged = _ => ui.Post(async _ => { if (queueChanged != null) await Reload(); }, null);
            session.Tasks.Changed += queueChanged;
            folderHelperChanged = snapshot => ui.Post(_ => ApplyFolderHelperSnapshot(snapshot), null);
            session.FolderHelper.RunChanged += folderHelperChanged;
            FolderHelperState = session.FolderHelper.Snapshot;
        }
        selected = Destination.Supported.FirstOrDefault(m => m == session.Models.Connection?.Target) ?? selected;
        builtInTarget = session.Models.Connected ? selected : null;
        RefreshProfiles(null);
        RefreshTargets();
        ConnectionMessage = Explain(state);
        await Reload();
    }

    // A first close can save tray preferences while the new task refreshes Home.
    // Serialize these short database operations without holding a gate during generation.
    private readonly SemaphoreSlim viewStateGate = new(1);
    public async Task Reload()
    {
        // A queue event can request another refresh while a result is opening.
        // Each awaited refresh must publish its snapshot before its caller resumes.
        await viewStateGate.WaitAsync();
        try
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            var snapshot = await Task.Run(() => (session.History(), session.Month(today)));
            (History, usage, usageDay) = (snapshot.Item1, snapshot.Item2, today);
            if (!ReferenceEquals(registered, session.Registry.Instances))
            {
                var selectedAgent = current;
                var instances = session.Registry.Instances;
                if (registered != null && registered.Where(x => !x.Connected).SequenceEqual(instances.Where(x => !x.Connected)))
                    registered = instances;
                else
                {
                    RefreshProfiles(selectedAgent.Agent?.Id);
                    if (selectedAgent.Agent == null) current = selectedAgent;
                }
            }
            IndexHistory();
            if (StorageUnavailable) HistoryMessage = "";
            StorageUnavailable = false;
            if (Opened != null && !Results.Any(e => e.Id == Opened.Id)) CloseResult();
        }
        catch (StorageException) { StorageUnavailable = true; HistoryMessage = "Couldn’t load history. Check local storage and reopen NervOS."; }
        finally { viewStateGate.Release(); }
        Refresh();
    }

    public async Task ConnectAsync(string? key, bool remember)
    {
        if (ConnectionBusy) return;
        DiscardReview();
        CloudBusy = true;
        check = new CancellationTokenSource();
        ConnectionMessage = "Checking model access…";
        Refresh();
        try
        {
            var target = Selected;
            var response = await Task.Run(() => key == null
                ? session.Models.TestExistingAsync(target, check.Token)
                : session.Models.ConnectAsync(target, key, remember, check.Token));
            cloudChecked = response == Failure.None;
            if (response == Failure.None && builtInTarget?.Local != true) builtInTarget = target;
            ConnectionMessage = response == Failure.None ? "Model access verified." : Explain(response);
        }
        catch (StorageException) { ConnectionMessage = Explain(Failure.Storage); }
        finally
        {
            check.Dispose();
            check = null;
            CloudBusy = false;
            Refresh();
        }
    }

    public async Task DisconnectAsync()
    {
        if (ConnectionBusy) return;
        CloudBusy = true;
        DiscardReview();
        Refresh();
        try
        {
            await Task.Run(session.Models.Disconnect);
            ConnectionMessage = "Connection removed.";
        }
        catch (CredentialException) { ConnectionMessage = Explain(Failure.Credentials); }
        catch (StorageException) { ConnectionMessage = Explain(Failure.Storage); }
        finally { CloudBusy = false; Refresh(); }
    }

    private void DiscardReview()
    {
        session.Tasks.Discard();
        review = null;
        consent = false;
    }

    public void Prepare()
    {
        if (!DraftIdle || ConnectionBusy) return;
        DiscardReview();
        if (HasDocument && !AcceptsDocuments)
        {
            Message = "This agent accepts pasted text only. Remove the document or select another agent.";
            Refresh();
            return;
        }
        if (Ready) review = session.Tasks.Prepare(draft, current.Agent, Target, current.Template, sourceName, Concise);
        Message = current.Agent?.Enabled == false ? "Enable this agent before reviewing a task." :
            !Ready && LocalOnly && !Local ? "Local-only mode blocks cloud models. Choose a local model." :
            !Ready && Local ? "Check Ollama in Settings. If the model changed, edit the agent and select it again." :
            !Ready ? "Choose a model and verify the matching connection in Settings." :
            review == null ? "Enter 1 to 20,000 characters of nonblank text." : "";
        Refresh();
    }

    public void Cancel()
    {
        if (Checking) check!.Cancel();
        else
        {
            DiscardReview();
            if (HasDocument)
            {
                sourceName = null;
                draft = "";
            }
            Message = "Review cancelled. Nothing sent.";
        }
        Refresh();
    }

    public async Task SubmitAsync()
    {
        if (!CanSubmit) return;
        var submitted = review!;
        var input = draft;
        var approved = consent;
        var generation = ++draftVersion;
        review = null;
        consent = false;
        DraftBusy = true;
        Refresh();
        var admission = await Task.Run(() => new { Completion = session.Tasks.SubmitAsync(submitted, input, approved) });
        DraftBusy = false;
        if (admission.Completion.IsCompletedSuccessfully && admission.Completion.Result.TaskId == null)
        {
            Message = Explain(admission.Completion.Result.Failure);
            Refresh();
            return;
        }
        draft = "";
        sourceName = null;
        Message = "Accepted. Track or cancel this task in Activity.";
        Refresh();
        await Reload();
        var reply = await admission.Completion;
        if (reply.Failure == Failure.Storage && reply.Text != null)
        {
            rescued.Enqueue(reply.Text);
            ShowRescue();
        }
        else if (generation == draftVersion && !Unsaved)
        {
            Message = reply.Failure == Failure.None ? "Result saved. Reopen it offline in Results." : Explain(reply.Failure);
            if (onPage && reply.Text != null)
            {
                if (submitted.Agent == null && submitted.Template == Template.Writing) Original = submitted.Text;
                Output = reply.Text;
            }
        }
        await Reload();
        if (reply.Failure == Failure.None && reply.TaskId is Guid id && !Options.MuteNotifications)
            ResultReady?.Invoke(id);
    }

    private readonly Queue<string> rescued = new();
    private void ShowRescue()
    {
        if (!rescued.TryPeek(out var text)) return;
        DiscardReview();
        Original = "";
        Output = text;
        Unsaved = true;
        Message = "Save failed. Copy or export this result before leaving. It is only in memory.";
        Refresh();
    }

    public sealed record Turn(string Question, string Answer);
    public IReadOnlyList<Turn> Conversation { get; private set; } = [];
    public bool ChatPending { get; private set; }
    public bool ChatReady => !ChatPending && DraftIdle && !ConnectionBusy && !ResultsBusy && !Unsaved;

    public async Task SendChatAsync()
    {
        if (!CanSubmit || !ChatReady) return;
        var question = ReviewedText;
        var expected = draftVersion + 1;
        ChatPending = true;
        try
        {
            await SubmitAsync();
            if (expected == draftVersion && onPage && !Unsaved && Output.Length > 0)
            {
                Conversation = [new Turn(question, Output), .. Conversation.Take(4)];
                ClearComparison();
            }
        }
        finally { ChatPending = false; Refresh(); }
    }

    public void Navigate(bool writing)
    {
        approvedStep = null;
        onPage = writing;
        if (!writing)
        {
            Conversation = [];
            draftVersion++;
            Original = "";
            if (!Unsaved) Output = "";
            if (Reviewing) DiscardReview();
        }
        CloseResult();
        HistoryMessage = "";
        Refresh();
    }

    public void ClearComparison()
    {
        if (Unsaved) rescued.Dequeue();
        Original = Output = Message = "";
        Unsaved = false;
        ShowRescue();
        Refresh();
    }

    public void Copy(string source, Action<string> writeText)
    {
        var text = source switch
        {
            nameof(Original) => Original,
            nameof(Output) => Output,
            nameof(SavedText) => SavedText,
            _ => ""
        };
        if (!string.IsNullOrEmpty(text)) writeText(text);
    }

    private int readVersion;
    private Entry? failedRead;
    public bool CanRetryRead => failedRead != null && ResultsIdle;
    public Task RetryReadAsync() => failedRead is { } entry ? OpenAsync(entry) : Task.CompletedTask;

    public void CloseResult()
    {
        readVersion++;
        failedRead = null;
        SavedText = "";
        Opened = null;
        Refresh();
    }

    public async Task OpenAsync(Entry entry)
    {
        if (!entry.HasResult) { CloseResult(); return; }
        if (ResultsBusy) return;
        var version = ++readVersion;
        failedRead = null;
        Opened = null;
        SavedText = "";
        HistoryMessage = "";
        ResultsBusy = true;
        Refresh();
        try
        {
            var text = await Task.Run(() => session.ReadResult(entry.Id)) ?? "";
            if (version != readVersion) return;
            SavedText = text;
            Opened = SavedText.Length > 0 ? entry : null;
            HistoryMessage = Opened == null ? "Result unavailable." : "";
        }
        catch (StorageException)
        {
            if (version != readVersion) return;
            failedRead = entry;
            HistoryMessage = "Couldn’t open the saved result. Check local storage and try again.";
        }
        finally { ResultsBusy = false; Refresh(); }
    }

    public async Task DeleteAsync(Entry entry, bool history, bool confirmed)
    {
        if (!confirmed || !CanDeleteResult) return;
        ResultsBusy = true;
        Refresh();
        try
        {
            await Task.Run(() => session.Delete(entry.Id, history, confirmed));
            if (Opened?.Id == entry.Id) { Opened = null; SavedText = ""; }
            HistoryMessage = history ? "Task history removed." : "Result deleted. Task history retained.";
            await Reload();
        }
        catch (StorageException) { HistoryMessage = "Couldn’t delete this item. Check storage and try again."; }
        finally { ResultsBusy = false; Refresh(); }
    }

    public static string Explain(Failure failure) => failure switch
    {
        Failure.None => "",
        Failure.CallLimit => "Daily call limit reached. Check the agent’s Advanced settings and shared limits in System Monitor.",
        Failure.Budget => "Cloud request blocked. Check agent and shared budgets. The request may exceed a limit, or prices or past costs may be missing in System Monitor.",
        Failure.QueueFull => "Queue full. Wait for a task to finish or cancel one in Activity, then review again.",
        Failure.LocalOnly => "Cloud access is blocked by local-only mode.",
        Failure.LocalUnavailable => "Cannot reach Ollama. Start it on 127.0.0.1:11434 and check again.",
        Failure.NoModels => "Ollama has no installed models. Install a local text model separately and check again.",
        Failure.LocalUnverified => "Local model identity couldn’t be verified. Disable Ollama cloud features, restart Ollama and check for a local GGUF text model.",
        Failure.MissingKey => "Enter a key and test the connection. Session keys expire when you exit.",
        Failure.AccessDenied => "Access denied. Check your key and model permissions, then test again.",
        Failure.ModelUnavailable => "Model unavailable. Choose a different model and test access.",
        Failure.RateLimited => "Rate limited. Wait before starting a new review.",
        Failure.Refused => "The provider declined this request. Check the text before a new review.",
        Failure.Limit => "Input or output limit reached. Review a shorter passage.",
        Failure.Timeout => "Timed out. The provider may have processed the request. No automatic retry.",
        Failure.Uncertain => "Response lost or unreadable. Processing or billing is possible. No automatic retry.",
        Failure.Server => "The provider returned a server error. Processing is uncertain. No automatic retry.",
        Failure.Overloaded => "The provider is temporarily unavailable (503). Processing is uncertain. No automatic retry.",
        Failure.Network => "The network request failed. The provider may have received it. No automatic retry.",
        Failure.Malformed => "The response format was unexpected. The provider may have billed it. No automatic retry.",
        Failure.InvalidAction => "The model returned an unsupported Folder Helper action. The run stopped without executing it.",
        Failure.DataCollectionDenied => "Numes rejected data_collection: \"deny\" for this model. No automatic retry and the privacy setting was not relaxed.",
        Failure.Empty => "No usable result returned. Start a fresh review.",
        Failure.Cancelled => "Cancelled. A submitted request may still be processed or billed.",
        Failure.Stale => "Review expired. Check the connection and review again.",
        Failure.Storage => "Local save failed. Check free space and permissions. No automatic retry.",
        Failure.Credentials => "Couldn’t access protected credentials. Check permissions and reconnect.",
        _ => "Couldn’t verify model access. Check your network and test again."
    };
}
