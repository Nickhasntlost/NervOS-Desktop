using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using NervOS.Application.Engine;
using NervOS.Application.Ports;
using NervOS.Application.Settings;
using NervOS.Core.Agents;
using NervOS.Core.Writing;
using NervOS.Desktop.Shell;
using NervOS.Infrastructure;
using NervOS.Infrastructure.Persistence;
using NervOS.Infrastructure.Security;
using Xunit;
using static NervOS.IntegrationTests.CandidateAccessibilityTests;

namespace NervOS.IntegrationTests;

public sealed class UiCleanupTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("NervOS-uicleanup-").FullName;
    private readonly WritingStore innerStore;
    private readonly GatedStore store;
    private readonly GatedCloud cloud = new();
    private readonly GatedDocuments docs = new();
    private readonly AgentEngine session;
    private static readonly Destination Model = Destination.Supported[0];
    private string Database => Path.Combine(root, "Data", "nervos.db");

    public UiCleanupTests()
    {
        new SqlitePreferences(root).Open();
        innerStore = new WritingStore(root);
        store = new GatedStore(innerStore);
        session = new AgentEngine(store, new WindowsCredentials(root), cloud, documents: docs, organizer: new NervOS.Infrastructure.Documents.LocalDocuments(root));
    }

    private sealed class GatedCloud : ICloud
    {
        public int Checks;
        public TaskCompletionSource<bool> CheckStarted { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<Failure> CheckRelease { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HoldCheck;

        public void ResetGate()
        {
            CheckStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            CheckRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public Task<Failure> TestAsync(string key, Destination target, CancellationToken token)
        {
            Interlocked.Increment(ref Checks);
            if (!HoldCheck) return Task.FromResult(Failure.None);
            CheckStarted.TrySetResult(true);
            return CheckRelease.Task;
        }

        public Task<Reply> WriteAsync(string key, Review review, CancellationToken token) =>
            Task.FromResult(new Reply(Failure.None, "Synthetic reply"));
    }

    private sealed class GatedDocuments : IDocuments
    {
        public int Reads;
        public TaskCompletionSource<bool> ReadStarted { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<DocumentInput> ReadRelease { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HoldRead;

        public void ResetGate()
        {
            ReadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ReadRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public DocumentInput Read(string path)
        {
            Interlocked.Increment(ref Reads);
            if (!HoldRead) return new DocumentInput("sample.txt", 12, "Synthetic doc");
            ReadStarted.TrySetResult(true);
            return ReadRelease.Task.GetAwaiter().GetResult();
        }

        public DocumentInput Metadata(string path) => new("sample.txt", 12, "metadata");
        public ExportState Export(string path, string output, bool confirmed, bool requireNew) => ExportState.Saved;
    }

    private sealed class GatedStore(IWritingStore inner) : IWritingStore
    {
        public int ResultReads;
        public bool HoldResultRead;
        public TaskCompletionSource<bool> ResultReadStarted { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string?> ResultReadRelease { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ResetGate()
        {
            ResultReadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ResultReadRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public string? Result(Guid id)
        {
            Interlocked.Increment(ref ResultReads);
            if (!HoldResultRead) return inner.Result(id);
            ResultReadStarted.TrySetResult(true);
            return ResultReadRelease.Task.GetAwaiter().GetResult();
        }

        public Limits Limits() => inner.Limits();
        public void SetLimits(Limits value) => inner.SetLimits(value);
        public List<Usage> Month(DateOnly day) => inner.Month(day);
        public DesktopOptions Options() => inner.Options();
        public void SetOptions(DesktopOptions options) => inner.SetOptions(options);
        public List<TaskEvent> Events(Guid id) => inner.Events(id);
        public Connection? Current() => inner.Current();
        public void SetConnection(Connection? connection) => inner.SetConnection(connection);
        public void Begin(Guid id, Guid reviewId, Connection connection, AgentProfile? agent = null, Template template = Template.Writing, StepTag? step = null, string? historyAgent = null, string? historyKey = null)
            => inner.Begin(id, reviewId, connection, agent, template, step, historyAgent, historyKey);
        public bool LocalOnly() => inner.LocalOnly();
        public void SetLocalOnly(bool enabled) => inner.SetLocalOnly(enabled);
        public List<AgentProfile> Profiles() => inner.Profiles();
        public void SaveProfile(AgentProfile profile) => inner.SaveProfile(profile);
        public void RemoveProfile(Guid id, int version) => inner.RemoveProfile(id, version);
        public void Move(Guid id, Stage from, Stage to, Failure failure = Failure.None, string? result = null, string? sourceName = null, Usage? usage = null, bool saveResult = true)
            => inner.Move(id, from, to, failure, result, sourceName, usage, saveResult);
        public void RecordUsage(Usage usage, bool prune = false) => inner.RecordUsage(usage, prune);
        public List<Entry> History() => inner.History();
        public void Delete(Guid id, bool includeHistory) => inner.Delete(id, includeHistory);
    }

    [Fact]
    public async Task TimelineShowsAttemptOnlyWhenAboveOne()
    {
        Assert.Equal(Failure.None, await session.Models.ConnectAsync(Model, "synthetic", false, default));
        var id = Guid.NewGuid();
        innerStore.Begin(id, Guid.NewGuid(), session.Models.Connection!);
        using (var db = SqlitePreferences.Connect(Database, SqliteOpenMode.ReadWrite))
        using (var context = SqlitePreferences.Context(db))
        {
            context.TaskEvents.AddRange(
                new WritingEvent { TaskId = id, Sequence = 2, AtUtc = new DateTime(2026, 12, 28, 10, 0, 2, DateTimeKind.Utc), Stage = Stage.Running, Failure = Failure.None, Attempt = 1 },
                new WritingEvent { TaskId = id, Sequence = 3, AtUtc = new DateTime(2026, 12, 28, 10, 0, 3, DateTimeKind.Utc), Stage = Stage.Running, Failure = Failure.None, Attempt = 2 });
            context.SaveChanges();
        }

        var vm = new WritingViewModel(session);
        await vm.InspectAsync(Assert.Single(innerStore.History()));
        var lines = vm.Timeline.Split('\n');
        Assert.Equal(4, lines.Length);
        Assert.DoesNotContain("Attempt", lines[1]); // Queued (attempt 1)
        Assert.DoesNotContain("Attempt", lines[2]); // Running (attempt 1)
        Assert.Contains("Attempt 2", lines[3]);      // Running (attempt 2)
    }

    [Fact]
    public async Task ScopedBusyFlagsKeepUnrelatedAreasOpenAndBlockSharedDependencies()
    {
        var vm = new WritingViewModel(session);
        await vm.InitializeAsync();
        await vm.ConnectAsync("synthetic", false);
        var seed = await session.Tasks.SubmitAsync(session.Tasks.Prepare("Seed text")!, "Seed text", true);
        Assert.Equal(Failure.None, seed.Failure);
        await vm.Reload();
        var savedEntry = Assert.Single(vm.Results);
        vm.Draft = "Draft for review";
        vm.Prepare();
        vm.Consent = true;
        Assert.True(vm.CanSubmit);
        Assert.True(vm.CanDeleteResult);

        // 1. Hold cloud connection check open.
        var checksBefore = cloud.Checks;
        cloud.HoldCheck = true;
        cloud.ResetGate();
        var connectTask = vm.ConnectAsync("synthetic-2", false);
        await cloud.CheckStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(vm.CloudBusy);
        Assert.False(vm.CloudIdle);
        Assert.False(vm.LocalIdle);
        Assert.False(vm.CloudAllowed);
        Assert.False(vm.CanSubmit);
        Assert.False(vm.CanDeleteResult);
        Assert.False(vm.FolderHelperCanStart);
        // Unrelated areas stay usable.
        Assert.True(vm.ResultsIdle);
        Assert.True(vm.DraftIdle);
        Assert.True(vm.ToolsIdle);
        Assert.True(vm.CanOrganize);
        Assert.True(vm.CanConnectServer);
        // Double actions and dependent delete are blocked.
        await vm.ConnectAsync("synthetic-3", false);
        await vm.DiscoverAsync();
        await vm.DeleteAsync(savedEntry, history: true, confirmed: true);
        Assert.Equal(checksBefore + 1, cloud.Checks);
        Assert.Single(innerStore.History());

        cloud.CheckRelease.SetResult(Failure.None);
        await connectTask;
        cloud.HoldCheck = false;

        // 2. Hold saved-result read open.
        store.HoldResultRead = true;
        store.ResetGate();
        vm.Draft = "Draft again";
        vm.Prepare();
        vm.Consent = true;
        var openTask = vm.OpenAsync(savedEntry);
        await store.ResultReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(vm.ResultsBusy);
        Assert.False(vm.ResultsIdle);
        Assert.False(vm.CanDeleteResult);
        Assert.False(vm.CanSubmit);
        // Unrelated areas stay usable.
        Assert.True(vm.DraftIdle);
        Assert.True(vm.CloudIdle);
        Assert.True(vm.LocalIdle);
        Assert.True(vm.ToolsIdle);
        Assert.True(vm.CanOrganize);
        Assert.True(vm.CanConnectServer);
        // Double open and delete during result read are blocked.
        var readsBefore = store.ResultReads;
        await vm.OpenAsync(savedEntry);
        await vm.DeleteAsync(savedEntry, history: true, confirmed: true);
        Assert.Equal(readsBefore, store.ResultReads);
        Assert.Single(innerStore.History());

        store.ResultReadRelease.SetResult("Seed result");
        await openTask;
        store.HoldResultRead = false;

        // 3. Hold document import open (draft changing).
        docs.HoldRead = true;
        docs.ResetGate();
        var importTask = vm.ImportAsync(["sample.txt"], () => true);
        await docs.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(vm.DraftBusy);
        Assert.False(vm.DraftIdle);
        Assert.False(vm.CanSubmit);
        Assert.False(vm.CanDeleteResult);
        // Unrelated areas stay usable.
        Assert.True(vm.ResultsIdle);
        Assert.True(vm.CloudIdle);
        Assert.True(vm.LocalIdle);
        Assert.True(vm.ToolsIdle);
        Assert.True(vm.CanOrganize);
        Assert.True(vm.CanConnectServer);
        // Dependent delete is blocked while draft is changing.
        await vm.DeleteAsync(savedEntry, history: true, confirmed: true);
        Assert.Single(innerStore.History());

        docs.ReadRelease.SetResult(new DocumentInput("sample.txt", 12, "Imported text"));
        await importTask;
        docs.HoldRead = false;
        Assert.True(vm.Idle);
    }

    [Fact]
    public Task UiCleanupCopyAndLayoutMatchAuditFixes() => TrayJourneyTests.OnDispatcher(async () =>
    {
        var appearance = new Appearance(new SqlitePreferences(root));
        var vm = new WritingViewModel(session);
        await vm.InitializeAsync();
        Assert.Contains("Numes", vm.KeyLifetime);

        var row = vm.ResolveAgent(AgentKeys.Writing)!;
        Assert.Contains("Does not remember earlier messages", row.ChatHint);

        var shell = new ShellViewModel(appearance, await appearance.LoadAsync(), vm);
        var window = new MainWindow(shell, new WindowsMonitor());
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var homeText = Visuals<TextBlock>(window.Home.Content as DependencyObject ?? window.Tabs)
                .Select(t => t.Text)
                .ToArray();
            Assert.Contains(homeText, t => t.Contains("OpenAI, Gemini and Numes", StringComparison.Ordinal));

            window.ManagerLink.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var managerText = Visuals<TextBlock>(window.ManagerPanel).Select(t => t.Text).ToArray();
            Assert.DoesNotContain("CPU", managerText);
            Assert.DoesNotContain("RAM", managerText);
            var rowGrids = Visuals<Grid>(window.ManagerRows).Where(g => g.ColumnDefinitions.Count > 0).ToArray();
            Assert.NotEmpty(rowGrids);
            Assert.All(rowGrids, g => Assert.Equal(5, g.ColumnDefinitions.Count));

            var actionsButton = Visuals<Button>(window.ManagerRows)
                .First(b => (b.Content as string) == "•••");
            actionsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var menu = actionsButton.ContextMenu;
            Assert.NotNull(menu);
            var headers = menu.Items.OfType<MenuItem>().Select(i => i.Header?.ToString() ?? "").ToArray();
            Assert.DoesNotContain(headers, h => h.Contains("Disable automation", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(headers, h => h.StartsWith("Ask quick question", StringComparison.Ordinal));
            menu.IsOpen = false;

            Assert.Equal("Quick question", window.ChatLink.Content as string);
        }
        finally
        {
            window.Close();
        }
    });

    public void Dispose() => Directory.Delete(root, true);
}
