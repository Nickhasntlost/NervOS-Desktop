using System.Text;
using NervOS.Application.Ports;
using NervOS.Core.Agents;
using NervOS.Core.Writing;

namespace NervOS.Application.Engine;

internal sealed partial class TaskManager
{
    private FolderHelperSnapshot folderSnapshot = new(null, false, "No Folder Helper run", "", null, Array.Empty<FolderHelperStep>());
    private Work? activeFolderHelper;
    private Action<FolderHelperSnapshot>? folderRunChanged;

    public FolderHelperSnapshot Snapshot { get { lock (state.Gate) return folderSnapshot; } }
    public event Action<FolderHelperSnapshot>? RunChanged
    {
        add { lock (state.Gate) folderRunChanged += value; }
        remove { lock (state.Gate) folderRunChanged -= value; }
    }

    public Task<Reply> StartAsync(string selectedFolder, string goal, Destination model, bool approved,
        IReadOnlyList<FolderHelperExchange>? history = null)
    {
        lock (state.Gate)
        {
            if (!approved) return Task.FromResult(new Reply(Failure.Stale));
            if (state.Stopping || folderFiles == null) return Task.FromResult(new Reply(Failure.Unavailable));
            if (activeFolderHelper != null) return Task.FromResult(new Reply(Failure.Overloaded));
            if (string.IsNullOrWhiteSpace(selectedFolder) || !FolderHelperProtocol.IsValidGoal(goal))
                return Task.FromResult(new Reply(Failure.Limit, $"Enter a plain-text goal of at most {FolderHelperProtocol.MaxGoalCharacters:N0} characters and {FolderHelperProtocol.MaxGoalBytes:N0} UTF-8 bytes."));
            var allowedLocal = model.Local && models.LocalModels.Contains(model);
            var allowedNumes = model.Provider == Provider.Numes && Destination.Supported.Contains(model) && !models.LocalOnly && models.CanUse(model);
            if ((!allowedLocal && !allowedNumes) || models.Authority(model) is not { } connection)
                return Task.FromResult(new Reply(
                    model.Provider == Provider.Numes && models.LocalOnly ? Failure.LocalOnly :
                    model.Provider == Provider.Numes ? Failure.MissingKey : Failure.LocalUnverified,
                    model.Provider == Provider.Numes && models.LocalOnly
                        ? "Numes is blocked by local-only mode. Turn off local-only mode or choose a local Ollama model."
                        : model.Provider == Provider.Numes
                            ? "Connect your Numes API key in Settings before running Folder Helper with Numes."
                            : "Choose a currently verified local Ollama model or connected Numes model."));
            if (toolManager.Permission(ToolAgent.FolderHelper, ToolRegistry.FolderList) == ToolPermission.Denied ||
                toolManager.Permission(ToolAgent.FolderHelper, ToolRegistry.FolderSearch) == ToolPermission.Denied ||
                toolManager.Permission(ToolAgent.FolderHelper, ToolRegistry.FolderRead) == ToolPermission.Denied)
                return Task.FromResult(new Reply(Failure.AccessDenied, "Allow all Folder Helper read-only tools before approving this run."));

            var prompt = FolderHelperProtocol.SystemPrompt;
            Review review;
            try
            {
                review = new Review(connection, goal, template: Template.Writing,
                    step: new AgentStep("Approved Folder Helper run", prompt));
            }
            catch (ArgumentException) { return Task.FromResult(new Reply(Failure.Limit)); }
            state.Pending = null;
            var copiedHistory = history?
                .Where(item => !string.IsNullOrWhiteSpace(item.Question) && !string.IsNullOrWhiteSpace(item.Answer))
                .ToArray() ?? [];
            var submission = new FolderHelperSubmission(selectedFolder, goal, copiedHistory);
            var completion = Admit(review, goal, true, null, out var admitted, submission);
            if (admitted == null) return completion;
            activeFolderHelper = queue.Single(w => w.Id == admitted);
            folderSnapshot = new(admitted, true, "Queued", model.Local ? "Approved. Waiting for the local worker." : "Approved. Waiting for the worker.", null, Array.Empty<FolderHelperStep>());
            PublishFolderSnapshot();
            return completion;
        }
    }

    public void CancelRun()
    {
        lock (state.Gate)
        {
            if (activeFolderHelper != null) RevokeWhere(work => work.Id == activeFolderHelper.Id);
        }
    }

    public void DismissRun()
    {
        lock (state.Gate)
        {
            if (activeFolderHelper != null) return;
            folderSnapshot = new(null, false, "No Folder Helper run", "", null, Array.Empty<FolderHelperStep>());
            PublishFolderSnapshot();
        }
    }

    private Task<Reply> ExecuteFolderHelperAsync(Work work)
    {
        if (work.FolderHelper == null || folderFiles == null)
            return Task.FromResult(new Reply(Failure.Unavailable, "Folder Helper is unavailable."));
        UpdateFolderSnapshot(work, "Running", work.Review.Connection.Target.Local ? "The approved local run is active." : "The approved Numes run is active.");
        return FolderHelperLoop.RunAsync(work.FolderHelper, work.Review.Connection, folderFiles,
            (review, token) => GenerateFolderCallAsync(work, review, token),
            id => FolderActionAllowed(work, id),
            step => AddFolderStep(work, step), work.Stop.Token);
    }

    private async Task<Reply> GenerateFolderCallAsync(Work work, Review review, CancellationToken token)
    {
        string? key;
        var local = review.Connection.Target.Local;
        var free = review.Connection.Target.IsFree;
        lock (state.Gate)
        {
            if (token.IsCancellationRequested || state.Stopping) return new(Failure.Cancelled);
            if (review.Connection != work.Review.Connection) return new(Failure.Stale);
            var denied = models.Authorize(review.Connection, out key);
            if (denied != Failure.None) return new(denied);
            if (toolManager.Permission(ToolAgent.FolderHelper, ToolRegistry.FolderList) == ToolPermission.Denied ||
                toolManager.Permission(ToolAgent.FolderHelper, ToolRegistry.FolderSearch) == ToolPermission.Denied ||
                toolManager.Permission(ToolAgent.FolderHelper, ToolRegistry.FolderRead) == ToolPermission.Denied)
                return new(Failure.AccessDenied);

            var day = DateOnly.FromDateTime(DateTime.Now);
            var month = store.Month(day);
            var today = Usage.Sum(month.Where(row => row.Day == day));
            var blocked = Policy.Check(review, today, Usage.Sum(month));
            if (blocked != Failure.None) return new(blocked);
            var existing = month.SingleOrDefault(row => row.Day == day && row.Agent == AgentKeys.FolderHelper)
                ?? new Usage(day, AgentKeys.FolderHelper);
            work.Meter = existing.Start(local, free);
            work.Rates = Policy;
            store.RecordUsage(work.Meter, prune: true);
            work.FolderModelCalls++;
        }

        var response = await host.ExecuteAsync(review, key, token).ConfigureAwait(false);
        if (response.Usage != null)
        {
            lock (state.Gate)
            {
                if (work.Meter != null)
                {
                    work.Meter = work.Meter.Finish(local, work.Rates, response.Usage, free);
                    store.RecordUsage(work.Meter);
                }
            }
        }
        return response;
    }

    private bool FolderActionAllowed(Work work, string toolId)
    {
        lock (state.Gate)
            return !state.Stopping && !work.Stop.IsCancellationRequested && activeFolderHelper == work &&
                toolId is ToolRegistry.FolderList or ToolRegistry.FolderSearch or ToolRegistry.FolderRead &&
                toolManager.Permission(ToolAgent.FolderHelper, toolId) != ToolPermission.Denied;
    }

    private void AddFolderStep(Work work, FolderHelperStep step)
    {
        lock (state.Gate)
        {
            if (folderSnapshot.TaskId != work.Id) return;
            var steps = folderSnapshot.Steps.Append(step).ToArray();
            folderSnapshot = folderSnapshot with { Status = $"Step {step.Number} of {FolderHelperProtocol.MaxSteps}", Message = step.Detail, Steps = Array.AsReadOnly(steps) };
            PublishFolderSnapshot();
        }
    }

    private void UpdateFolderSnapshot(Work work, string status, string message)
    {
        lock (state.Gate)
        {
            if (folderSnapshot.TaskId != work.Id) return;
            folderSnapshot = folderSnapshot with { Status = status, Message = message };
            PublishFolderSnapshot();
        }
    }

    private void FinishFolderHelper(Work work, Failure failure, string? result)
    {
        if (folderSnapshot.TaskId != work.Id) return;
        var succeeded = failure == Failure.None;
        folderSnapshot = folderSnapshot with
        {
            Active = false,
            Status = succeeded ? "Completed" : failure == Failure.Cancelled ? "Cancelled" : "Stopped",
            Message = succeeded ? "Step details and the final answer remain in memory for this session; they are not saved to task history." : result ?? $"Stopped ({failure}).",
            FinalAnswer = succeeded ? result : null
        };
        activeFolderHelper = null;
        PublishFolderSnapshot();
    }

    private void PublishFolderSnapshot()
    {
        var snapshot = folderSnapshot;
        foreach (var handler in folderRunChanged?.GetInvocationList().Cast<Action<FolderHelperSnapshot>>() ?? [])
        {
            try { handler(snapshot); }
            catch (Exception) { /* A view observer must not affect queued work. */ }
        }
    }
}
