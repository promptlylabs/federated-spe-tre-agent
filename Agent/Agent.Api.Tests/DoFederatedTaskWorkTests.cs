using System.Net;
using System.Text.Json;
using System.Text;
using Agent.Api.FederatedTasks;
using Agent.Api.Models;
using Agent.Api.Tests.FederatedTasks;
using Docker.DotNet;
using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;
using FiveSafesTes.Core.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Agent.Api.Tests;

public class DoFederatedTaskWorkTests
{
    private const string Csv = "person_id,age,sex\n1,34,F\n2,51,M\n3,47,F\n";
    private const string Code = "def site_analysis(df):\n    return {'n': len(df)}\n";
    private const string RunnerImage = FederatedTesProfile.ExampleRunnerImage;

    private const string T1 = "11111111-1111-1111-1111-111111111111";
    private const string T2 = "22222222-2222-2222-2222-222222222222";

    private sealed class FakeClient : IFederatedTaskClient
    {
        public bool IsConfigured { get; set; } = true;
        public List<TesTask> Pending { get; } = new();
        public List<(FederatedTaskResultReport Report, byte[]? Bytes)> Calls { get; } = new();
        public Queue<FederatedReportOutcome> Outcomes { get; } = new();
        public bool ThrowOnReport { get; set; }
        public int GetPendingCalls { get; private set; }
        public List<(string TaskId, FederatedTaskPhase Phase)> ProgressCalls { get; } = new();
        public Queue<FederatedReportOutcome> ProgressOutcomes { get; } = new();
        public bool ThrowOnProgress { get; set; }
        public List<string> Order { get; } = new();

        public List<FederatedTaskResultReport> Reports => Calls.Select(c => c.Report).ToList();

        /// <summary>Signs each task as it is handed out, as the orchestrator does; off to hand out unsigned tasks.</summary>
        public bool Sign { get; set; } = true;

        /// <summary>Runs on each task after it is signed: a change here is a change the signature doesn't cover.</summary>
        public Action<TesTask>? AfterSign { get; set; }

        public Task<List<TesTask>> GetPendingAsync()
        {
            GetPendingCalls++;
            foreach (var task in Pending)
            {
                if (Sign) TestTaskSigning.Sign(task);
                AfterSign?.Invoke(task);
            }
            return Task.FromResult(Pending);
        }

        public Task<FederatedReportOutcome> ReportProgressAsync(string taskId, FederatedTaskPhase phase)
        {
            if (ThrowOnProgress) throw new HttpRequestException("network down");
            ProgressCalls.Add((taskId, phase));
            Order.Add("progress:" + FederatedTaskPhases.ToWire(phase));
            return Task.FromResult(ProgressOutcomes.Count > 0 ? ProgressOutcomes.Dequeue() : new FederatedReportOutcome(200, null, null, null, null));
        }

        public Task<List<FederatedAggregationJob>> GetPendingAggregationsAsync() => throw new NotSupportedException();

        public Task<FederatedReportOutcome> ReportAggregationAsync(FederatedAggregationReport report, byte[]? pooledFile) =>
            throw new NotSupportedException();

        public Dictionary<string, TesState> States { get; } = new();

        public Task<TesState?> GetStateAsync(string taskId) =>
            Task.FromResult(States.TryGetValue(taskId, out var s) ? s : (TesState?)null);

        public List<(string TaskId, List<FederatedCleanupItem> Items)> CleanupCalls { get; } = new();
        public Queue<FederatedReportOutcome> CleanupOutcomes { get; } = new();

        public Task<FederatedReportOutcome> ReportCleanupAsync(string taskId, IReadOnlyList<FederatedCleanupItem> items)
        {
            CleanupCalls.Add((taskId, items.ToList()));
            return Task.FromResult(CleanupOutcomes.Count > 0 ? CleanupOutcomes.Dequeue() : new FederatedReportOutcome(200, null, null, null, null));
        }

        public Task<FederatedReportOutcome> ReportAsync(FederatedTaskResultReport report, byte[]? resultFile)
        {
            Order.Add("report:" + report.State);
            if (ThrowOnReport) throw new HttpRequestException("network down");
            Calls.Add((report, resultFile));
            return Task.FromResult(Outcomes.Count > 0 ? Outcomes.Dequeue() : new FederatedReportOutcome(200, null, null, null, null));
        }
    }

    private sealed class FakeResultOutputStore : IResultOutputStore
    {
        public Dictionary<string, byte[]> Files { get; } = new();
        public Dictionary<string, (string Key, string Sha)> Released { get; } = new();
        public bool FailSave { get; set; }
        public bool FailGet { get; set; }
        public bool FailMark { get; set; }
        public int Touches { get; private set; }

        public Task<byte[]?> TryGetAsync(string taskId, CancellationToken ct)
        {
            Touches++;
            if (FailGet) throw new IOException("get failed");
            return Task.FromResult(Files.TryGetValue(taskId, out var b) ? b : null);
        }

        public Task SaveAsync(string taskId, byte[] content, CancellationToken ct)
        {
            Touches++;
            if (FailSave) throw new IOException("save failed");
            Files[taskId] = content;
            return Task.CompletedTask;
        }

        public Task MarkReleasedAsync(string taskId, string resultKey, string resultSha256, CancellationToken ct)
        {
            Touches++;
            if (FailMark) throw new IOException("mark failed");
            Released[taskId] = (resultKey, resultSha256);
            return Task.CompletedTask;
        }

        public bool FailDelete { get; set; }

        public Task DeleteAsync(string taskId, CancellationToken ct)
        {
            Touches++;
            if (FailDelete) throw new IOException("delete failed");
            Files.Remove(taskId);
            ScanRecords.Remove(taskId);
            return Task.CompletedTask;
        }

        public Dictionary<string, ScanRecord> ScanRecords { get; } = new();

        public Task SaveScanRecordAsync(string taskId, ScanRecord record, CancellationToken ct)
        {
            ScanRecords[taskId] = record;
            return Task.CompletedTask;
        }

        public Task<ScanRecord?> GetScanRecordAsync(string taskId, CancellationToken ct) =>
            Task.FromResult(ScanRecords.TryGetValue(taskId, out var r) ? r : null);
    }

    /// <summary>Output approval stand-in. By default it approves every registration at once.</summary>
    private sealed class FakeOutputApproval : IOutputApproval
    {
        public bool AutoApprove { get; set; } = true;
        public bool ThrowOnRegister { get; set; }
        public Dictionary<string, OutputReview> Records { get; } = new();
        public Dictionary<string, EgressRegistration> Registered { get; } = new();
        /// <summary>Task ids with a registration marker (the Egress app has accepted the registration).</summary>
        public HashSet<string> Marked { get; } = new();
        public int RegisterCalls { get; private set; }

        public FakeOutputApproval Preset(string taskId, OutputReview review, bool registered = false)
        {
            Records[taskId] = review;
            if (registered) Marked.Add(taskId);
            return this;
        }

        public Task<OutputReview?> GetAsync(string taskId, CancellationToken ct) =>
            Task.FromResult(Records.TryGetValue(taskId, out var r) ? r : null);

        public Task<bool> IsRegisteredAsync(string taskId, CancellationToken ct) =>
            Task.FromResult(Marked.Contains(taskId));

        public Task<OutputReview> RegisterAsync(EgressRegistration r, CancellationToken ct)
        {
            RegisterCalls++;
            if (ThrowOnRegister) throw new HttpRequestException("egress down");
            Registered[r.TaskId] = r;
            if (Records.TryGetValue(r.TaskId, out var existing) && !existing.IsPending) return Task.FromResult(existing);

            var record = AutoApprove
                ? Approved(r.ResultSha256)
                : existing ?? OutputReview.Pending(r.ResultSha256, Now);
            Records[r.TaskId] = record;
            Marked.Add(r.TaskId);
            return Task.FromResult(record);
        }

        public Task<DecisionOutcome> RecordDecisionAsync(string taskId, ReviewDecision d, CancellationToken ct) =>
            throw new NotSupportedException();

        public HashSet<string> Withdrawn { get; } = new();

        public Task<bool> IsWithdrawnAsync(string taskId, CancellationToken ct) => Task.FromResult(Withdrawn.Contains(taskId));

        public int WithdrawCalls { get; private set; }

        public Task WithdrawAsync(string taskId, string reason, CancellationToken ct)
        {
            WithdrawCalls++;
            Withdrawn.Add(taskId);
            return Task.CompletedTask;
        }

        public int CloseCalls { get; private set; }
        public bool FailClose { get; set; }

        public Task WithdrawAndCloseAsync(string taskId, string reason, CancellationToken ct)
        {
            CloseCalls++;
            Withdrawn.Add(taskId);
            if (FailClose) throw new HttpRequestException("egress down");
            return Task.CompletedTask;
        }
    }

    private sealed class FakeEgressClient : IEgressReviewClient
    {
        public bool IsConfigured { get; set; } = true;

        public Task RegisterAsync(EgressRegistration r, CancellationToken ct) => throw new NotSupportedException();

        public List<string> Closed { get; } = new();
        public bool FailWithdraw { get; set; }

        public Task WithdrawAsync(string taskId, string reason, CancellationToken ct)
        {
            if (FailWithdraw) throw new HttpRequestException("egress down");
            Closed.Add(taskId);
            return Task.CompletedTask;
        }
    }

    private static OutputReview PendingReview(string sha) => OutputReview.Pending(sha, Now);

    private static OutputReview Approved(string sha) =>
        new(sha, Now, DisclosureCheckStatus.Completed, "reviewer", Now);

    private static OutputReview Rejected(string sha, string reason) =>
        new(sha, Now, DisclosureCheckStatus.Failed, "reviewer", Now, reason);

    private static readonly DateTimeOffset Now = new(2026, 11, 5, 10, 0, 0, TimeSpan.Zero);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Finds any dataset and its schema.json without touching a store.</summary>
    private sealed class FindingReader : IDatasetReader
    {
        public Task<DatasetResolveResult> ResolveAsync(string datasetName, CancellationToken ct) =>
            Task.FromResult(DatasetResolveResult.Ok($"dataset/{datasetName}/data.csv", $"dataset/{datasetName}/schema.json"));
    }

    /// <summary>A dataset with its data file and the schema.json its uploader puts next to it.</summary>
    private static FakeDatasetStore Store() => new FakeDatasetStore()
        .Add("dataset/cohort_2024/cohort.csv", Csv)
        .Add("dataset/cohort_2024/schema.json", "{}");

    /// <summary>The task as Submission hands it out after the orchestrator cancelled it.</summary>
    private static void Canceling(TesTask task)
    {
        task.State = TesState.CANCELINGEnum;
        task.Logs = [new TesTaskLog { Metadata = new Dictionary<string, string> { ["phase"] = "canceling" } }];
    }

    /// <summary>The task as Submission hands it out while its result waits for the hospital reviewer.</summary>
    private static void Waiting(TesTask task)
    {
        task.State = TesState.RUNNINGEnum;
        task.Logs = [new TesTaskLog { Metadata = new Dictionary<string, string> { ["phase"] = "waiting_for_output_approval" } }];
    }

    private static TesTask PendingTask(string id, string dataset = "cohort_2024")
    {
        var task = FederatedTesProfile.BuildCodeTask(dataset, Code, "study-1", "tre-a");
        task.Id = id;
        task.State = TesState.QUEUEDEnum;
        // Submission always sets it; a minute before FixedClock makes the task young enough to be retried.
        task.CreationTime = Now.AddMinutes(-1);
        return task;
    }

    private static DoFederatedTaskWork Work(FakeClient client, FakeDatasetStore store, string? treName = "tre-a", FakeResultOutputStore? outputs = null)
        => Work(client, new DatasetReader(store, new FederatedTaskSettings()), treName, outputs);

    private static DoFederatedTaskWork Work(FakeClient client, IDatasetReader reader, string? treName = "tre-a",
        FakeResultOutputStore? outputs = null, FederatedTaskSettings? settings = null, DateTimeOffset? startedAt = null,
        IFederatedTaskExecution? execution = null, FakeOutputApproval? approval = null, FakeEgressClient? egress = null,
        FakeCodeScanner? scanner = null, DockerFaultTimes? dockerFaults = null, TrustedTaskKeys? keys = null,
        FakeCleanupRecords? cleanup = null, IResultCipher? cipher = null, ReleaseSigner? signer = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TreName"] = treName })
            .Build();
        var clock = new FixedClock();
        // An Agent that started long ago, so the give-up window counts from when the task was queued. By default the
        // run succeeds at once with an analysis document for the task.
        return new DoFederatedTaskWork(client, reader, execution ?? Succeeding(),
            outputs ?? new FakeResultOutputStore(),
            approval ?? new FakeOutputApproval(), egress ?? new FakeEgressClient(), config, clock,
            settings ?? Approving(RunnerImage), new AgentStartTime(startedAt ?? Now.AddDays(-1)),
            scanner ?? new FakeCodeScanner(), keys ?? new TrustedTaskKeys(TestTaskSigning.Trusted), cipher ?? new PassThroughCipher(), cleanup ?? new FakeCleanupRecords(),
            signer ?? new ReleaseSigner(() => new ClientKey(Copy(ReleaseKey), "tre-a:1")), dockerFaults);
    }

    private static DoFederatedTaskWork Work(FakeClient client, FakeExecution execution, IDatasetReader? reader = null,
        FakeResultOutputStore? outputs = null, FakeOutputApproval? approval = null, FederatedTaskSettings? settings = null) =>
        Work(client, reader ?? new FindingReader(), outputs: outputs, settings: settings, execution: execution, approval: approval);

    private static FakeExecution Succeeding() => new(task => ExecutionResult.Ok(AnalysisDocument(task.Id!)));

    private static FederatedTaskSettings Approving(params string[] images) => new() { ApprovedImages = images };

    private static DoFederatedTaskWork Work(FakeClient client, FakeDatasetStore store, FederatedTaskSettings settings,
        FakeResultOutputStore? outputs = null)
        => Work(client, new DatasetReader(store, new FederatedTaskSettings()), outputs: outputs, settings: settings);

    [Fact]
    public async Task Execute_unapproved_image_is_rejected_by_input_checks()
    {
        var store = Store();
        var client = new FakeClient();
        client.Pending.Add(PendingTask(T1));

        await Work(client, store, Approving("other:1")).Execute();

        var report = Assert.Single(client.Reports);
        Assert.Equal(TesState.CANCELEDEnum, report.State);
        Assert.Equal("input_checks", report.RejectedAt);
        Assert.Equal("image_not_approved", report.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(report.ErrorMessage));
        Assert.Empty(client.ProgressCalls);
        Assert.Equal(0, store.ListCalls);
    }

    [Fact]
    public async Task Execute_running_task_whose_image_is_no_longer_approved_is_rejected()
    {
        var client = new FakeClient();
        var task = PendingTask(T1);
        task.State = TesState.RUNNINGEnum;
        client.Pending.Add(task);

        await Work(client, Store(), Approving("other:1")).Execute();

        var report = Assert.Single(client.Reports);
        Assert.Equal(TesState.CANCELEDEnum, report.State);
        Assert.Equal("image_not_approved", report.ErrorCode);
        Assert.Empty(client.ProgressCalls);
    }

    [Fact]
    public async Task Execute_without_approved_images_holds_tasks_and_reports_nothing()
    {
        var store = Store();
        var client = new FakeClient();
        client.Pending.Add(PendingTask(T1));

        await Work(client, store, Approving()).Execute();

        Assert.Empty(client.Reports);
        Assert.Empty(client.ProgressCalls);
        Assert.Equal(0, store.ListCalls);
    }

    [Fact]
    public async Task Execute_without_approved_images_still_releases_a_saved_result()
    {
        var client = new FakeClient();
        client.Pending.Add(PendingTask(T1));
        var outputs = new FakeResultOutputStore();
        outputs.Files[T1] = Encoding.UTF8.GetBytes("{\"schemaVersion\":1}");

        await Work(client, new FindingReader(), outputs: outputs, settings: Approving()).Execute();

        var report = Assert.Single(client.Reports);
        Assert.Equal(TesState.COMPLETEEnum, report.State);
    }

    [Fact]
    public async Task Execute_task_outside_profile_is_rejected_as_invalid_task_before_the_image_check()
    {
        var client = new FakeClient();
        var task = PendingTask(T1);
        task.Executors[0].Command = ["bash", "-c", "cat /data/cohort_2024/*"];
        client.Pending.Add(task);

        await Work(client, Store(), Approving("other:1")).Execute();

        var report = Assert.Single(client.Reports);
        Assert.Equal("invalid_task", report.ErrorCode);
    }

    [Theory]
    [InlineData("code changed")]
    [InlineData("tag changed")]
    public async Task Code_whose_hash_no_longer_matches_is_refused_without_reading_data(string tampering)
    {
        var client = new FakeClient();
        var task = PendingTask(T1);
        if (tampering == "code changed")
            task.Inputs!.Single(i => i.Path == "/code/analysis.py").Content += "\n# x";
        else
            task.Tags!["fed.code_sha256"] = new string('0', 64);
        client.Pending.Add(task);

        // The dataset lookup throws, so a task that got past the hash check would not get this report: the exact
        // message below proves the hash check stopped it before any data access.
        await Work(client, new FailingResolveReader(), settings: Approving(RunnerImage)).Execute();

        var report = Assert.Single(client.Reports);
        Assert.Equal("code_hash_mismatch", report.ErrorCode);
        // A refusal, not a failed run: nothing ran.
        Assert.Equal((TesState.CANCELEDEnum, FederatedRejectedAt.InputChecks), (report.State, report.RejectedAt));
        Assert.Empty(client.ProgressCalls);
    }

    [Fact]
    public async Task Execute_valid_task_reports_complete()
    {
        var client = new FakeClient();
        client.Pending.Add(PendingTask(T1));

        await Work(client, Store()).Execute();

        var report = Assert.Single(client.Reports);
        Assert.Equal(T1, report.TaskId);
        Assert.Equal(TesState.COMPLETEEnum, report.State);
        Assert.Null(report.ErrorCode);
    }

    [Fact]
    public async Task Execute_missing_dataset_reports_rejected_by_input_checks()
    {
        var client = new FakeClient();
        client.Pending.Add(PendingTask(T1, "nope"));

        await Work(client, Store()).Execute();

        var report = Assert.Single(client.Reports);
        Assert.Equal(TesState.CANCELEDEnum, report.State);
        Assert.Equal("input_checks", report.RejectedAt);
        Assert.Equal("dataset_not_found", report.ErrorCode);
        // Rejected before it was marked running: the history has no running phase.
        Assert.Empty(client.ProgressCalls);
        Assert.False(string.IsNullOrWhiteSpace(report.ErrorMessage));
    }

    [Fact]
    public async Task Execute_TaskOutsideProfile_ReportsInvalidTask()
    {
        var client = new FakeClient();
        var task = PendingTask(T1);
        task.Executors[0].Command = ["bash", "-c", "cat /data/cohort_2024/*"];
        client.Pending.Add(task);

        await Work(client, Store()).Execute();

        var report = Assert.Single(client.Reports);
        Assert.Equal(TesState.CANCELEDEnum, report.State);
        Assert.Equal("input_checks", report.RejectedAt);
        Assert.Equal("invalid_task", report.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(report.ErrorMessage));
    }

    [Fact]
    public async Task Execute_OneTaskThrows_OthersStillReported()
    {
        var client = new FakeClient();
        var failing = PendingTask(T1);
        failing.CreationTime = Now.AddMinutes(-60); // old enough that the read failure is reported, not retried
        client.Pending.Add(failing);
        client.Pending.Add(PendingTask(T2));
        var execution = new FakeExecution(task => task.Id == T1
            ? throw new DatasetStoreException("Reading dataset file 'dataset/other/other.csv' failed", new IOException("down"))
            : ExecutionResult.Ok(AnalysisDocument(task.Id!)));

        await Work(client, execution, new DatasetReader(Store(), new FederatedTaskSettings())).Execute();

        Assert.Equal(2, client.Reports.Count);
        Assert.Equal(TesState.SYSTEMERROREnum, client.Reports[0].State);
        Assert.Equal("internal_error", client.Reports[0].ErrorCode);
        Assert.DoesNotContain("dataset/other", client.Reports[0].ErrorMessage);
        Assert.Equal(TesState.COMPLETEEnum, client.Reports[1].State);
    }

    [Fact]
    public async Task Execute_NotConfigured_DoesNothing()
    {
        var client = new FakeClient { IsConfigured = false };
        client.Pending.Add(PendingTask(T1));

        await Work(client, Store()).Execute();

        Assert.Equal(0, client.GetPendingCalls);
        Assert.Empty(client.Reports);
    }

    [Fact]
    public async Task Execute_TaskForOtherTre_NotRunAndNotReported()
    {
        var store = Store();
        var client = new FakeClient();
        var task = PendingTask(T1);
        task.Tags!["fed.sites"] = "tre-b";
        client.Pending.Add(task);
        client.Pending.Add(PendingTask(T2));

        await Work(client, store).Execute();

        // t1 keeps its phase on the server; t2 still runs.
        var report = Assert.Single(client.Reports);
        Assert.Equal(T2, report.TaskId);
        Assert.Equal(TesState.COMPLETEEnum, report.State);
        Assert.Equal(1, store.ListCalls);
    }

    [Fact]
    public async Task Execute_TaskForSeveralSites_IsNotRun()
    {
        var store = Store();
        var client = new FakeClient();
        var task = PendingTask(T1);
        task.Tags!["fed.sites"] = "tre-a|tre-b";
        client.Pending.Add(task);

        await Work(client, store).Execute();

        Assert.Empty(client.Reports);
        Assert.Equal(0, store.ListCalls);
    }

    [Fact]
    public async Task Execute_TreNameMatchesCaseInsensitively()
    {
        var client = new FakeClient();
        client.Pending.Add(PendingTask(T1));

        await Work(client, Store(), " TRE-A ").Execute();

        Assert.Equal(TesState.COMPLETEEnum, Assert.Single(client.Reports).State);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task Execute_TreNameNotConfigured_DoesNothing(string? treName)
    {
        var client = new FakeClient();
        client.Pending.Add(PendingTask(T1));

        await Work(client, Store(), treName).Execute();

        Assert.Equal(0, client.GetPendingCalls);
        Assert.Empty(client.Reports);
    }

    [Fact]
    public async Task Execute_DatasetNotFound_ReportsNullDatasetSha256()
    {
        var client = new FakeClient();
        client.Pending.Add(PendingTask(T1, "nope"));

        await Work(client, Store()).Execute();

        Assert.Null(Assert.Single(client.Reports).DatasetSha256);
    }

    private static FakeClient OneTask(TesState state = TesState.QUEUEDEnum)
    {
        var client = new FakeClient();
        var task = PendingTask(T1);
        task.State = state;
        client.Pending.Add(task);
        return client;
    }

    [Fact]
    public async Task Success_saves_then_releases_same_bytes()
    {
        var client = OneTask();
        var outputs = new FakeResultOutputStore();

        await Work(client, Store(), outputs: outputs).Execute();

        var call = Assert.Single(client.Calls);
        Assert.Equal(TesState.COMPLETEEnum, call.Report.State);
        Assert.Equal(outputs.Files[T1], call.Bytes);
        Assert.Equal(FederatedResultDocumentJson.SerializeAnalysis(AnalysisDocument()), call.Bytes);
    }

    // The Agent's own key (the one it logs in with); the signer gets a copy each time, as it disposes the key it loads.
    private static readonly System.Security.Cryptography.ECDsa ReleaseKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);

    private static System.Security.Cryptography.ECDsa Copy(System.Security.Cryptography.ECDsa key)
    {
        var copy = System.Security.Cryptography.ECDsa.Create();
        copy.ImportParameters(key.ExportParameters(true));
        return copy;
    }

    [Fact]
    public async Task An_approved_result_is_released_signed()
    {
        var client = OneTask();

        await Work(client, Store()).Execute();

        // The hospital signs what leaves: the ciphertext's hash, the approved plaintext's hash and the dataset's, for this task.
        var (report, sent) = Assert.Single(client.Calls);
        var expected = ReleaseStatement.Claims(T1, "tre-a", FederatedResultDocumentJson.Sha256Hex(sent!), report.ResultSha256!, report.DatasetSha256, 0);
        expected.Remove("iat");
        Assert.NotNull(report.DatasetSha256);
        Assert.Null(ReleaseStatement.Verify(report.Signature, new Dictionary<string, System.Security.Cryptography.ECDsa> { ["tre-a:1"] = ReleaseKey }, expected, out var kid));
        Assert.Equal("tre-a:1", kid);
    }

    [Fact]
    public async Task Success_marks_released_when_sha_matches()
    {
        var client = OneTask();
        var outputs = new FakeResultOutputStore();
        var work = Work(client, Store(), outputs: outputs);
        // Run once to learn the sha, then release on a second poll using the saved file.
        await work.Execute();
        var sha = FederatedResultDocumentJson.Sha256Hex(outputs.Files[T1]);
        client.Calls.Clear();
        client.Outcomes.Enqueue(new FederatedReportOutcome(200, null, null, $"1/{T1}/{sha}.json", sha));

        await work.Execute();

        Assert.Equal(($"1/{T1}/{sha}.json", sha), outputs.Released[T1]);
    }

    [Fact]
    public async Task Sha_mismatch_does_not_mark_released()
    {
        var client = OneTask();
        client.Outcomes.Enqueue(new FederatedReportOutcome(200, null, null, "k", new string('a', 64)));
        var outputs = new FakeResultOutputStore();

        await Work(client, Store(), outputs: outputs).Execute();

        Assert.Empty(outputs.Released);
    }

    [Fact]
    public async Task Ok_with_null_key_or_sha_does_not_mark_released()
    {
        var client = OneTask();
        client.Outcomes.Enqueue(new FederatedReportOutcome(200, null, null, null, null));
        var outputs = new FakeResultOutputStore();

        await Work(client, Store(), outputs: outputs).Execute();

        Assert.Empty(outputs.Released);
    }

    [Fact]
    public async Task Save_failure_does_not_report()
    {
        var client = OneTask();
        client.Pending.Add(PendingTask(T2));
        var outputs = new FakeResultOutputStore { FailSave = true };

        await Work(client, Store(), outputs: outputs).Execute();

        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Get_failure_does_not_report()
    {
        var client = OneTask();
        var outputs = new FakeResultOutputStore { FailGet = true };

        await Work(client, Store(), outputs: outputs).Execute();

        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Report_failure_is_isolated_per_task_and_task_stays_queued()
    {
        var client = OneTask();
        client.ThrowOnReport = true;
        var outputs = new FakeResultOutputStore();

        await Work(client, Store(), outputs: outputs).Execute();

        Assert.Empty(client.Calls);
        Assert.Empty(outputs.Released);
        Assert.True(outputs.Files.ContainsKey(T1));
    }

    [Fact]
    public async Task Retry_reuses_saved_file_and_does_not_recompute()
    {
        var client = OneTask();
        var outputs = new FakeResultOutputStore();
        var saved = Encoding.UTF8.GetBytes("{\"schemaVersion\":1}");
        outputs.Files[T1] = saved;
        var execution = new FakeExecution();

        await Work(client, execution, outputs: outputs).Execute();

        var call = Assert.Single(client.Calls);
        Assert.Equal(saved, call.Bytes);
        Assert.Equal(TesState.COMPLETEEnum, call.Report.State);
        Assert.Empty(execution.Runs);
    }

    [Fact]
    public async Task Storage_unavailable_503_leaves_task_for_retry_and_sends_no_follow_up()
    {
        var client = OneTask();
        client.Outcomes.Enqueue(new FederatedReportOutcome(503, "storage_unavailable", "down", null, null));

        await Work(client, Store()).Execute();

        Assert.Single(client.Calls);
    }

    [Theory]
    [InlineData("invalid_result")]
    [InlineData("result_too_large")]
    public async Task Rejected_result_400_sends_follow_up_executor_error(string code)
    {
        var client = OneTask();
        client.Outcomes.Enqueue(new FederatedReportOutcome(400, code, new string('x', 2000), null, null));

        await Work(client, Store()).Execute();

        Assert.Equal(2, client.Calls.Count);
        var follow = client.Calls[1];
        Assert.Equal(TesState.EXECUTORERROREnum, follow.Report.State);
        Assert.Equal(code, follow.Report.ErrorCode);
        Assert.Null(follow.Bytes);
        Assert.True(follow.Report.ErrorMessage!.Length <= FederatedResultLimits.MaxErrorMessageLength);
        var saved = JsonDocument.Parse(client.Calls[0].Bytes!).RootElement.GetProperty("datasetSha256").GetString();
        Assert.Equal(64, saved!.Length);
        Assert.Equal(saved, follow.Report.DatasetSha256);
    }

    [Fact]
    public async Task Other_400_sends_no_follow_up()
    {
        var client = OneTask();
        client.Outcomes.Enqueue(new FederatedReportOutcome(400, "invalid_task", "bad", null, null));

        await Work(client, Store()).Execute();

        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task Conflict_409_with_matching_sha_marks_released()
    {
        var client = OneTask();
        var outputs = new FakeResultOutputStore();
        var work = Work(client, Store(), outputs: outputs);
        await work.Execute();
        var sha = FederatedResultDocumentJson.Sha256Hex(outputs.Files[T1]);
        client.Outcomes.Enqueue(new FederatedReportOutcome(409, "conflict", "already", $"1/{T1}/{sha}.json", sha));

        await work.Execute();

        Assert.Equal(sha, outputs.Released[T1].Sha);
    }

    [Fact]
    public async Task Conflict_409_without_sha_does_not_mark_released_and_sends_nothing_more()
    {
        var client = OneTask();
        client.Outcomes.Enqueue(new FederatedReportOutcome(409, "task_already_reported", "already", null, null));
        var outputs = new FakeResultOutputStore();

        await Work(client, Store(), outputs: outputs).Execute();

        Assert.Single(client.Calls);
        Assert.Empty(outputs.Released);
    }

    [Fact]
    public async Task Conflict_409_with_other_sha_does_not_mark_released()
    {
        var client = OneTask();
        client.Outcomes.Enqueue(new FederatedReportOutcome(409, "conflict", "already", "k", new string('b', 64)));
        var outputs = new FakeResultOutputStore();

        await Work(client, Store(), outputs: outputs).Execute();

        Assert.Empty(outputs.Released);
    }

    [Fact]
    public async Task Error_task_reports_without_file_and_saves_nothing()
    {
        var client = new FakeClient();
        client.Pending.Add(PendingTask(T1, "nope"));
        var outputs = new FakeResultOutputStore();

        await Work(client, Store(), outputs: outputs).Execute();

        var call = Assert.Single(client.Calls);
        Assert.Equal("dataset_not_found", call.Report.ErrorCode);
        Assert.Null(call.Bytes);
        Assert.Empty(outputs.Files);
    }

    [Fact]
    public async Task Error_message_is_truncated_to_limit()
    {
        var client = new FakeClient();
        client.Pending.Add(PendingTask(T1));

        await Work(client, new FakeExecution(ExecutionResult.RunFailed(FederatedTaskErrorCodes.RunFailed, new string('m', 2000)))).Execute();

        Assert.True(Assert.Single(client.Calls).Report.ErrorMessage!.Length <= 512);
    }

    [Fact]
    public async Task Internal_error_does_not_leak_exception_text()
    {
        var client = new FakeClient();
        client.Pending.Add(PendingTask(T1));

        await Work(client, new FakeExecution(() => throw new InvalidOperationException("bucket secret-host:9000 unreachable"))).Execute();

        var report = Assert.Single(client.Calls).Report;
        Assert.Equal("internal_error", report.ErrorCode);
        Assert.DoesNotContain("secret-host", report.ErrorMessage);
    }

    [Fact]
    public async Task Overlong_study_id_reports_invalid_task_without_reading_data()
    {
        var client = new FakeClient();
        var task = FederatedTesProfile.BuildCodeTask("cohort_2024", Code, new string('s', 1025), "tre-a");
        task.Id = T1;
        task.State = TesState.QUEUEDEnum;
        client.Pending.Add(task);
        var outputs = new FakeResultOutputStore();
        var execution = new FakeExecution(() => throw new InvalidOperationException("dataset must not be read"));

        await Work(client, execution, outputs: outputs).Execute();

        var call = Assert.Single(client.Calls);
        Assert.Equal(TesState.CANCELEDEnum, call.Report.State);
        Assert.Equal("invalid_task", call.Report.ErrorCode);
        Assert.Null(call.Bytes);
        Assert.Empty(outputs.Files);
    }

    [Fact]
    public async Task Non_guid_task_id_reports_invalid_task_without_storage_access()
    {
        var client = new FakeClient();
        client.Pending.Add(PendingTask("../evil"));
        var outputs = new FakeResultOutputStore();

        await Work(client, Store(), outputs: outputs).Execute();

        var call = Assert.Single(client.Calls);
        Assert.Equal("invalid_task", call.Report.ErrorCode);
        Assert.Equal(0, outputs.Touches);
    }

    [Fact]
    public async Task Error_message_control_characters_are_replaced()
    {
        var client = new FakeClient();
        client.Pending.Add(PendingTask(T1));

        await Work(client, new FakeExecution(ExecutionResult.RunFailed(FederatedTaskErrorCodes.RunFailed, "name 'a\nb\tc' is not defined"))).Execute();

        var message = Assert.Single(client.Calls).Report.ErrorMessage;
        Assert.Equal("name 'a b c' is not defined", message);
        Assert.True(FederatedResultLimits.IsValidErrorMessage(message));
    }

    [Fact]
    public async Task Rejected_error_report_does_not_stop_the_loop()
    {
        var client = new FakeClient();
        client.Pending.Add(PendingTask(T1, "nope"));
        client.Pending.Add(PendingTask(T2, "nope"));
        client.Outcomes.Enqueue(new FederatedReportOutcome(400, "invalid_task", "bad", null, null));

        await Work(client, Store()).Execute();

        Assert.Equal(2, client.Calls.Count);
    }

    [Fact]
    public async Task Execute_queued_task_reports_running_before_result()
    {
        var client = OneTask();

        await Work(client, Store()).Execute();

        var progress = Assert.Single(client.ProgressCalls);
        Assert.Equal((T1, FederatedTaskPhase.Running), progress);
        Assert.Equal(new[] { "progress:running", "report:COMPLETEEnum" }, client.Order);
    }

    [Fact]
    public async Task Execute_running_task_is_resumed_without_reporting_running()
    {
        var client = OneTask();
        client.Pending[0].State = TesState.RUNNINGEnum;

        await Work(client, Store()).Execute();

        Assert.Empty(client.ProgressCalls);
        Assert.Equal(TesState.COMPLETEEnum, Assert.Single(client.Reports).State);
    }

    [Fact]
    public async Task Checks_ScannerFailed_InternalError()
    {
        var client = OneTask();
        var execution = Succeeding();
        var scanner = new FakeCodeScanner
        {
            Result = new CodeScanResult(CodeScanKind.ScannerFailed, [], "v1", FakeCodeScanner.Sha, "exit 2: boom")
        };

        await Work(client, Reader(), execution: execution, scanner: scanner).Execute();

        var report = Assert.Single(client.Reports);
        Assert.Equal(TesState.SYSTEMERROREnum, report.State);
        Assert.Equal("internal_error", report.ErrorCode);
        Assert.Null(report.RejectedAt);
        Assert.Empty(client.ProgressCalls);
        Assert.Empty(execution.Runs);
    }

    [Fact]
    public async Task Poll_UnsafeCode_RejectedWithRules()
    {
        var client = OneTask();
        var outputs = new FakeResultOutputStore();
        var execution = Succeeding();
        var scanner = new FakeCodeScanner
        {
            Result = new CodeScanResult(CodeScanKind.Findings,
                [new CodeScanFinding("import-not-allowed", 1, "'socket' is not allowed")], "v1", FakeCodeScanner.Sha, null)
        };

        await Work(client, Reader(), outputs: outputs, execution: execution, scanner: scanner).Execute();

        var report = Assert.Single(client.Reports);
        Assert.Equal(TesState.CANCELEDEnum, report.State);
        Assert.Equal("input_checks", report.RejectedAt);
        Assert.Equal("unsafe_code", report.ErrorCode);
        Assert.Equal("v1", report.ScanRulesVersion);
        Assert.Equal(FakeCodeScanner.Sha, report.ScanRulesSha256);
        Assert.Equal(new ScanRecord("v1", FakeCodeScanner.Sha), outputs.ScanRecords[T1]);
        Assert.Empty(client.ProgressCalls);
        Assert.Empty(execution.Runs);
    }

    [Fact]
    public async Task Release_ReportsRulesFromScanTime()
    {
        var client = OneTask();
        var outputs = new FakeResultOutputStore();
        var approval = new FakeOutputApproval { AutoApprove = false };
        var scanner = new FakeCodeScanner { Result = new CodeScanResult(CodeScanKind.Clean, [], "v1", FakeCodeScanner.Sha, null) };
        var work = Work(client, Reader(), outputs: outputs, approval: approval, scanner: scanner);

        await work.Execute();
        Assert.Empty(client.Calls);

        // The hospital changes its rules while the result waits; the reviewer then approves it.
        scanner.Result = scanner.Result with { RulesVersion = "v2" };
        Waiting(client.Pending[0]);
        approval.Records[T1] = Approved(approval.Records[T1].ResultSha256);
        await work.Execute();

        var report = Assert.Single(client.Reports);
        Assert.Equal(TesState.COMPLETEEnum, report.State);
        Assert.Equal("v1", report.ScanRulesVersion);
        Assert.Equal(FakeCodeScanner.Sha, report.ScanRulesSha256);
    }

    private static IDatasetReader Reader() => new DatasetReader(Store(), new FederatedTaskSettings());

    private static FakeResultOutputStore Saved(string content = "{\"schemaVersion\":1}")
    {
        var outputs = new FakeResultOutputStore();
        outputs.Files[T1] = Encoding.UTF8.GetBytes(content);
        return outputs;
    }

    private static string ShaOf(byte[] bytes) => FederatedResultDocumentJson.Sha256Hex(bytes);

    [Fact]
    public async Task Computed_result_is_registered_and_reported_waiting_not_uploaded()
    {
        var client = OneTask();
        var outputs = new FakeResultOutputStore();
        var approval = new FakeOutputApproval { AutoApprove = false };

        await Work(client, Reader(), outputs: outputs, approval: approval).Execute();

        Assert.Equal((T1, FederatedTaskPhase.WaitingForOutputApproval), client.ProgressCalls[^1]);
        Assert.DoesNotContain(client.Reports, r => r.State == TesState.COMPLETEEnum);
        Assert.Empty(client.Calls);
        Assert.Equal(ShaOf(outputs.Files[T1]), approval.Registered[T1].ResultSha256);
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("3", 3)]
    [InlineData(null, null)]
    // Informational: a value the Agent can't read is left out, and the review is still registered.
    [InlineData("abc", null)]
    [InlineData("0", null)]
    public async Task Registration_carries_study_code_and_result(string? hospitalsTag, int? hospitals)
    {
        var client = OneTask();
        if (hospitalsTag != null) client.Pending[0].Tags!["fed.hospitals"] = hospitalsTag;
        var outputs = new FakeResultOutputStore();
        var approval = new FakeOutputApproval { AutoApprove = false };

        await Work(client, Reader(), outputs: outputs, approval: approval).Execute();

        var r = approval.Registered[T1];
        Assert.Equal(T1, r.TaskId);
        Assert.Equal("study-1", r.StudyId);
        const string command = "run-analysis /code/analysis.py /data/cohort_2024 /outputs/result.json";
        // The researcher's own code under the command, so the reviewer can read it, aggregate() included.
        var code = client.Pending[0].Inputs!.Single(i => i.Path == "/code/analysis.py").Content;
        Assert.Equal($"{RunnerImage} {command}\n\n{code}", r.Code);
        Assert.Equal($"Federated task {T1}: {command} code sha256 {client.Pending[0].Tags!["fed.code_sha256"]}", r.Name);
        Assert.Equal(Encoding.UTF8.GetString(outputs.Files[T1]), r.ResultContent);
        Assert.Equal(new FederatedTaskSettings().OutputBucket, r.OutputBucket);
        Assert.Equal(hospitals, r.Hospitals);
    }

    // Informational for the reviewer: a task without them still runs and registers. Read through the profile, so a tag
    // spelled with other case is still shown.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Registration_carries_researcher_and_permit(bool tagged)
    {
        var client = OneTask();
        if (tagged)
        {
            client.Pending[0].Tags!["Fed.Permit_Id"] = "PERMIT-1";
            client.Pending[0].Tags!["fed.requested_by"] = "ana.silva";
        }
        var approval = new FakeOutputApproval { AutoApprove = false };

        await Work(client, Reader(), outputs: new FakeResultOutputStore(), approval: approval).Execute();

        var r = approval.Registered[T1];
        Assert.Equal(tagged ? ("PERMIT-1", "ana.silva") : (null, null), (r.PermitId, r.Researcher));
    }

    // The orchestrator signs every task; a task without a valid signature is refused before anything is read or run, and
    // the reason stays in the Agent's log.
    [Theory]
    [InlineData("unsigned")]
    [InlineData("altered after signing")]
    [InlineData("no trusted key")]
    public async Task Unsigned_or_altered_task_is_refused_before_any_data(string what)
    {
        var client = OneTask();
        if (what == "unsigned") client.Sign = false;
        if (what == "altered after signing") client.AfterSign = t => t.Tags![FederatedTesProfile.PermitIdTag] = "PERMIT-OTHER";
        var keys = what == "no trusted key" ? new TrustedTaskKeys(new Dictionary<string, System.Security.Cryptography.ECDsa>()) : null;

        await Work(client, new FailingResolveReader(), settings: Approving(RunnerImage), keys: keys).Execute();

        var report = Assert.Single(client.Reports);
        Assert.Equal(("invalid_signature", TesState.CANCELEDEnum, FederatedRejectedAt.InputChecks),
            (report.ErrorCode, report.State, report.RejectedAt));
        Assert.Equal("the task's signature is missing or does not match; it did not run", report.ErrorMessage);
        Assert.Empty(client.ProgressCalls);
    }

    // Every poll that acts on a task checks it, not only the run: a result waiting for review is not released for a task
    // whose signature fails, or that can't be read well enough to check its signature (a tag repeated in another case),
    // and its review is withdrawn.
    [Theory]
    [InlineData("unsigned", "invalid_signature")]
    [InlineData("a tag repeated in another case", "invalid_task")]
    public async Task A_result_is_not_released_for_a_task_whose_signature_fails(string what, string code)
    {
        var client = OneTask(TesState.RUNNINGEnum);
        Waiting(client.Pending[0]);
        if (what == "unsigned") client.Sign = false;
        else client.AfterSign = t => t.Tags!["FED.SITES"] = t.Tags[FederatedTesProfile.SitesTag];
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, PendingReview(ShaOf(outputs.Files[T1])), registered: true);
        var execution = new FakeExecution(ExecutionResult.InProgress()) { HasRun = true };

        await Work(client, new FindingReader(), outputs: outputs, approval: approval, execution: execution).Execute();

        Assert.Contains(T1, approval.Withdrawn);
        Assert.Equal(code, Assert.Single(client.Reports).ErrorCode);
        Assert.Empty(outputs.Released);
        // Cleaned up as any other end: the run stopped and removed, the saved result deleted.
        Assert.Contains(T1, execution.Removed);
        Assert.Empty(outputs.Files);
    }

    [Fact]
    public async Task Canceling_task_with_pending_review_is_withdrawn_deleted_and_reported_canceled()
    {
        var client = OneTask();
        Canceling(client.Pending[0]);
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, PendingReview(ShaOf(outputs.Files[T1])), registered: true);

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        Assert.Contains(T1, approval.Withdrawn);
        Assert.Equal(1, approval.CloseCalls);
        Assert.Equal(0, approval.WithdrawCalls);
        Assert.Empty(outputs.Files);
        Assert.Equal([(T1, FederatedTaskPhase.Canceled)], client.ProgressCalls);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Canceling_task_already_withdrawn_is_not_withdrawn_again()
    {
        var client = OneTask();
        Canceling(client.Pending[0]);
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, PendingReview(ShaOf(outputs.Files[T1])), registered: true);
        approval.Withdrawn.Add(T1);

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        Assert.Equal(0, approval.WithdrawCalls);
        Assert.Empty(outputs.Files);
        Assert.Equal([(T1, FederatedTaskPhase.Canceled)], client.ProgressCalls);
    }

    [Fact]
    public async Task Canceling_task_approved_before_the_cancel_is_never_released()
    {
        var client = OneTask();
        Canceling(client.Pending[0]);
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Approved(ShaOf(outputs.Files[T1])));

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        Assert.Empty(client.Calls);
        Assert.Equal(0, approval.WithdrawCalls);
        Assert.Empty(outputs.Files);
        Assert.Equal([(T1, FederatedTaskPhase.Canceled)], client.ProgressCalls);
    }

    [Fact]
    public async Task Canceling_task_without_result_or_review_is_reported_canceled_without_running()
    {
        var client = OneTask();
        Canceling(client.Pending[0]);
        var outputs = new FakeResultOutputStore();
        var approval = new FakeOutputApproval { AutoApprove = false };

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        Assert.Equal(0, approval.WithdrawCalls);
        Assert.Equal(0, approval.RegisterCalls);
        Assert.Equal([(T1, FederatedTaskPhase.Canceled)], client.ProgressCalls);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Canceling_task_whose_egress_request_cannot_be_closed_is_not_confirmed()
    {
        var client = OneTask();
        Canceling(client.Pending[0]);
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false, FailClose = true }.Preset(T1, PendingReview(ShaOf(outputs.Files[T1])), registered: true);

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        Assert.Contains(T1, approval.Withdrawn);
        Assert.True(outputs.Files.ContainsKey(T1));
        Assert.Empty(client.ProgressCalls);
    }

    [Fact]
    public async Task Canceling_task_already_withdrawn_still_has_its_egress_request_closed()
    {
        var client = OneTask();
        Canceling(client.Pending[0]);
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, PendingReview(ShaOf(outputs.Files[T1])), registered: true);
        approval.Withdrawn.Add(T1);

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        Assert.Equal(1, approval.CloseCalls);
        Assert.Equal([(T1, FederatedTaskPhase.Canceled)], client.ProgressCalls);
    }

    [Fact]
    public async Task Canceling_state_without_a_phase_is_still_cleaned_up_and_never_run()
    {
        var client = OneTask();
        client.Pending[0].State = TesState.CANCELINGEnum;
        client.Pending[0].Logs = null;
        var outputs = new FakeResultOutputStore();

        await Work(client, new FindingReader(), outputs: outputs, approval: new FakeOutputApproval { AutoApprove = false }).Execute();

        Assert.Equal([(T1, FederatedTaskPhase.Canceled)], client.ProgressCalls);
        Assert.Empty(client.Calls);
        Assert.Empty(outputs.Files);
    }

    [Fact]
    public async Task Canceling_task_whose_result_cannot_be_deleted_is_not_confirmed()
    {
        var client = OneTask();
        Canceling(client.Pending[0]);
        var outputs = Saved();
        outputs.FailDelete = true;
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, PendingReview(ShaOf(outputs.Files[T1])), registered: true);

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        Assert.Contains(T1, approval.Withdrawn);
        Assert.True(outputs.Files.ContainsKey(T1));
        Assert.Empty(client.ProgressCalls);
    }

    [Fact]
    public async Task Release_refused_because_the_task_is_canceling_reports_nothing_more()
    {
        var client = OneTask();
        var outputs = Saved();
        var sha = ShaOf(outputs.Files[T1]);
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Approved(sha));
        client.Outcomes.Enqueue(new FederatedReportOutcome(409, FederatedTaskErrorCodes.TaskCanceling, "the task is being cancelled", null, null));

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).ActOnDecision(T1);

        var report = Assert.Single(client.Calls).Report;
        Assert.Equal(TesState.COMPLETEEnum, report.State);
        Assert.Empty(outputs.Released);
        Assert.True(outputs.Files.ContainsKey(T1));
    }

    [Fact]
    public async Task Waiting_task_without_decision_reports_nothing()
    {
        var client = OneTask();
        Waiting(client.Pending[0]);
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, PendingReview(ShaOf(outputs.Files[T1])), registered: true);

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        Assert.Empty(client.ProgressCalls);
        Assert.Empty(client.Calls);
        Assert.Equal(0, approval.RegisterCalls);
    }

    [Fact]
    public async Task Waiting_task_without_file_or_record_is_skipped_without_computing()
    {
        var client = OneTask();
        Waiting(client.Pending[0]);
        var outputs = new FakeResultOutputStore();
        var approval = new FakeOutputApproval { AutoApprove = false };

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        Assert.Empty(client.ProgressCalls);
        Assert.Empty(client.Calls);
        Assert.Empty(outputs.Files);
        Assert.Equal(0, approval.RegisterCalls);
    }

    [Fact]
    public async Task Waiting_approved_task_is_released_with_the_reviewed_sha()
    {
        var client = OneTask();
        Waiting(client.Pending[0]);
        var outputs = Saved();
        var sha = ShaOf(outputs.Files[T1]);
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Approved(sha));
        client.Outcomes.Enqueue(new FederatedReportOutcome(200, null, null, $"1/{T1}/{sha}.json", sha));

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        var call = Assert.Single(client.Calls);
        Assert.Equal(TesState.COMPLETEEnum, call.Report.State);
        Assert.Equal(sha, ShaOf(call.Bytes!));
        Assert.Equal(($"1/{T1}/{sha}.json", sha), outputs.Released[T1]);
        Assert.Empty(client.ProgressCalls);
        // A decided record means the Egress app has the row, even without a registration marker.
        Assert.Equal(0, approval.RegisterCalls);
    }

    [Fact]
    public async Task Approved_task_whose_file_changed_is_failed_and_not_uploaded()
    {
        var client = OneTask();
        Waiting(client.Pending[0]);
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Approved(ShaOf(outputs.Files[T1])));
        outputs.Files[T1] = Encoding.UTF8.GetBytes("{\"schemaVersion\":2}");

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        var call = Assert.Single(client.Calls);
        Assert.Equal(TesState.SYSTEMERROREnum, call.Report.State);
        Assert.Equal("result_changed_after_review", call.Report.ErrorCode);
        Assert.Equal("the saved result no longer matches the reviewed result", call.Report.ErrorMessage);
        Assert.Null(call.Report.RejectedAt);
        Assert.Null(call.Bytes);
        Assert.Empty(outputs.Released);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pending_task_whose_file_changed_since_the_review_record_is_failed_not_registered_or_waiting(bool registered)
    {
        var client = OneTask();
        client.Pending[0].State = TesState.RUNNINGEnum;
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, PendingReview(new string('d', 64)), registered);

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        var call = Assert.Single(client.Calls);
        Assert.Equal(TesState.SYSTEMERROREnum, call.Report.State);
        Assert.Equal("result_changed_after_review", call.Report.ErrorCode);
        Assert.Equal("the saved result no longer matches the reviewed result", call.Report.ErrorMessage);
        Assert.Null(call.Bytes);
        Assert.Equal(0, approval.RegisterCalls);
        Assert.Empty(client.ProgressCalls);
        Assert.Empty(outputs.Released);
        Assert.Contains(T1, approval.Withdrawn);
    }

    [Fact]
    public async Task Pending_task_whose_file_is_gone_is_withdrawn_and_failed()
    {
        var client = OneTask();
        Waiting(client.Pending[0]);
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, PendingReview(new string('c', 64)), true);

        await Work(client, new FindingReader(), approval: approval).Execute();

        var call = Assert.Single(client.Calls);
        Assert.Equal("result_changed_after_review", call.Report.ErrorCode);
        Assert.Contains(T1, approval.Withdrawn);
    }

    [Fact]
    public async Task Approved_task_whose_file_is_gone_is_failed_without_recomputing()
    {
        var client = OneTask();
        client.Pending[0].State = TesState.RUNNINGEnum;
        var outputs = new FakeResultOutputStore();
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Approved(new string('c', 64)));

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        var call = Assert.Single(client.Calls);
        Assert.Equal(TesState.SYSTEMERROREnum, call.Report.State);
        Assert.Equal("result_changed_after_review", call.Report.ErrorCode);
        Assert.Null(call.Bytes);
        Assert.Empty(outputs.Files);
        Assert.Equal(0, approval.RegisterCalls);
        // Decided reviews are not withdrawn: the decision already reached the Agent.
        Assert.Empty(approval.Withdrawn);
    }

    [Fact]
    public async Task Rejected_task_reports_rejection_at_output_approval_with_reason()
    {
        var client = OneTask();
        Waiting(client.Pending[0]);
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Rejected(ShaOf(outputs.Files[T1]), "small cells"));

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        var call = Assert.Single(client.Calls);
        Assert.Equal(TesState.CANCELEDEnum, call.Report.State);
        Assert.Equal("output_approval", call.Report.RejectedAt);
        Assert.Equal("rejected_by_reviewer", call.Report.ErrorCode);
        Assert.Equal("small cells", call.Report.ErrorMessage);
        Assert.Null(call.Bytes);
        Assert.Empty(outputs.Released);
    }

    // After a part ends, what never left the hospital is deleted and what left is kept, each recorded for the clean-up report.
    [Fact]
    public async Task A_rejected_result_is_deleted_after_its_report()
    {
        var client = OneTask();
        Waiting(client.Pending[0]);
        var outputs = Saved();
        var sha = ShaOf(outputs.Files[T1]);
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Rejected(sha, "small cells"));
        var cleanup = new FakeCleanupRecords();

        await Work(client, new FindingReader(), outputs: outputs, approval: approval, cleanup: cleanup).Execute();

        Assert.Single(client.Calls);
        Assert.False(outputs.Files.ContainsKey(T1));
        var record = cleanup.Records[T1];
        Assert.True(record.Ended);
        var item = Assert.Single(record.Items);
        Assert.Equal(("result", "deleted", sha), (item.Item, item.Action, item.Sha256));
    }

    [Fact]
    public async Task A_failed_result_deletion_is_recorded_with_its_reason()
    {
        var client = OneTask();
        Waiting(client.Pending[0]);
        var outputs = Saved();
        outputs.FailDelete = true;
        var sha = ShaOf(outputs.Files[T1]);
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Rejected(sha, "small cells"));
        var cleanup = new FakeCleanupRecords();

        await Work(client, new FindingReader(), outputs: outputs, approval: approval, cleanup: cleanup).Execute();

        var item = Assert.Single(cleanup.Records[T1].Items);
        Assert.Equal(("result", "failed", sha, "the TRE storage did not answer"), (item.Item, item.Action, item.Sha256, item.Reason));
        Assert.True(cleanup.Records[T1].Ended);
    }

    [Fact]
    public async Task A_part_refused_before_any_run_ends_with_nothing_to_clean()
    {
        var client = OneTask();
        var cleanup = new FakeCleanupRecords();
        var scanner = new FakeCodeScanner
        {
            Result = new CodeScanResult(CodeScanKind.Findings,
                [new CodeScanFinding("import-not-allowed", 1, "'socket' is not allowed")], "v1", FakeCodeScanner.Sha, null)
        };

        await Work(client, Reader(), scanner: scanner, cleanup: cleanup).Execute();

        Assert.True(cleanup.Records[T1].Ended);
        Assert.Empty(cleanup.Records[T1].Items);
    }

    // A released result is kept, as the hospital's record of what left. The dataset copy was recorded days earlier, maybe
    // before a restart: the record lives in the bucket, so a new Agent finds it and adds the result.
    [Fact]
    public async Task A_released_result_is_kept_and_the_earlier_record_survives_a_restart()
    {
        var client = OneTask();
        var outputs = new FakeResultOutputStore();
        var approval = new FakeOutputApproval { AutoApprove = false };
        var cleanup = new FakeCleanupRecords();
        await Work(client, Reader(), outputs: outputs, approval: approval, cleanup: cleanup).Execute();
        cleanup.Records[T1] = new CleanupRecord
        {
            Items = [new FederatedCleanupItem { Item = "dataset_copy", Action = "deleted", Sha256 = new string('d', 64), At = Now.UtcDateTime }]
        };

        Waiting(client.Pending[0]);
        approval.Records[T1] = Approved(approval.Records[T1].ResultSha256);
        await Work(client, Reader(), outputs: outputs, approval: approval, cleanup: cleanup).Execute();

        var record = cleanup.Records[T1];
        Assert.True(record.Ended);
        Assert.Equal(new[] { ("dataset_copy", "deleted"), ("result", "kept") }, record.Items.Select(i => (i.Item!, i.Action!)));
        Assert.Equal(approval.Records[T1].ResultSha256, record.Items.Single(i => i.Item == "result").Sha256);
        Assert.True(outputs.Files.ContainsKey(T1));
    }

    [Fact]
    public async Task A_cancel_records_the_result_deletion()
    {
        var client = OneTask();
        Canceling(client.Pending[0]);
        var outputs = Saved();
        var sha = ShaOf(outputs.Files[T1]);
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, PendingReview(sha), registered: true);
        var cleanup = new FakeCleanupRecords();

        await Work(client, new FindingReader(), outputs: outputs, approval: approval, cleanup: cleanup).Execute();

        var item = Assert.Single(cleanup.Records[T1].Items);
        Assert.Equal(("result", "deleted", sha), (item.Item, item.Action, item.Sha256));
        Assert.True(cleanup.Records[T1].Ended);
    }

    // The record goes to Submission in the poll its part ends, and once accepted it isn't sent again.
    [Fact]
    public async Task An_ended_record_is_reported_once_accepted()
    {
        var client = OneTask();
        Waiting(client.Pending[0]);
        var outputs = Saved();
        var sha = ShaOf(outputs.Files[T1]);
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Rejected(sha, "small cells"));
        var cleanup = new FakeCleanupRecords();
        var work = Work(client, new FindingReader(), outputs: outputs, approval: approval, cleanup: cleanup);

        await work.Execute();
        client.Pending.Clear();
        await work.Execute();

        var call = Assert.Single(client.CleanupCalls);
        Assert.Equal(T1, call.TaskId);
        var item = Assert.Single(call.Items);
        Assert.Equal(("result", "deleted", sha), (item.Item, item.Action, item.Sha256));
        Assert.True(cleanup.Records[T1].Reported);
    }

    [Fact]
    public async Task A_refused_cleanup_report_is_sent_again_at_the_next_poll()
    {
        var client = OneTask();
        Waiting(client.Pending[0]);
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Rejected(ShaOf(outputs.Files[T1]), "small cells"));
        var cleanup = new FakeCleanupRecords();
        var work = Work(client, new FindingReader(), outputs: outputs, approval: approval, cleanup: cleanup);
        client.CleanupOutcomes.Enqueue(new FederatedReportOutcome(503, null, null, null, null));

        await work.Execute();
        Assert.False(cleanup.Records[T1].Reported);
        client.Pending.Clear();
        await work.Execute();

        Assert.Equal(2, client.CleanupCalls.Count);
        Assert.True(cleanup.Records[T1].Reported);
    }

    [Fact]
    public async Task A_failed_deletion_is_retried_and_reported_again()
    {
        var client = OneTask();
        Waiting(client.Pending[0]);
        var outputs = Saved();
        outputs.FailDelete = true;
        var sha = ShaOf(outputs.Files[T1]);
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Rejected(sha, "small cells"));
        var cleanup = new FakeCleanupRecords();
        var work = Work(client, new FindingReader(), outputs: outputs, approval: approval, cleanup: cleanup);

        await work.Execute();
        outputs.FailDelete = false;
        client.Pending.Clear();
        await work.Execute();

        Assert.False(outputs.Files.ContainsKey(T1));
        Assert.Equal(new[] { "failed", "deleted" }, client.CleanupCalls.Select(c => Assert.Single(c.Items).Action));
        Assert.Equal(sha, client.CleanupCalls[1].Items[0].Sha256);
        Assert.True(cleanup.Records[T1].Reported);
    }

    // T1 waits for its review (its part hasn't ended); T2 was released. Neither result is deleted, and only an ended
    // record is sent.
    [Fact]
    public async Task The_retry_never_deletes_a_result_waiting_for_review_or_released()
    {
        var client = new FakeClient();
        var outputs = Saved();
        outputs.Files[T2] = Encoding.UTF8.GetBytes("{\"schemaVersion\":1}");
        var cleanup = new FakeCleanupRecords();
        cleanup.Records[T1] = new CleanupRecord
        {
            Items = [new FederatedCleanupItem { Item = "dataset_copy", Action = "deleted", Sha256 = new string('d', 64), At = Now.UtcDateTime }]
        };
        cleanup.Records[T2] = new CleanupRecord
        {
            Items = [new FederatedCleanupItem { Item = "result", Action = "kept", Sha256 = ShaOf(outputs.Files[T2]), At = Now.UtcDateTime }],
            Ended = true
        };

        await Work(client, new FindingReader(), outputs: outputs, cleanup: cleanup).Execute();

        Assert.True(outputs.Files.ContainsKey(T1));
        Assert.True(outputs.Files.ContainsKey(T2));
        Assert.Equal(T2, Assert.Single(client.CleanupCalls).TaskId);
        Assert.False(cleanup.Records[T1].Reported);
    }

    // Submission recorded the part's final report but its answer was lost: the task is final there, so it is no longer
    // pending and its end never ran here. The record is ended from the part's state: a released result kept, any other
    // deleted.
    [Theory]
    [InlineData(TesState.CANCELEDEnum, "deleted", false)]
    [InlineData(TesState.COMPLETEEnum, "kept", true)]
    public async Task A_part_whose_final_answer_was_lost_is_ended_from_its_state(TesState state, string action, bool fileKept)
    {
        var client = new FakeClient();
        var outputs = Saved();
        var sha = ShaOf(outputs.Files[T1]);
        var cleanup = new FakeCleanupRecords();
        cleanup.Records[T1] = new CleanupRecord
        {
            Items = [new FederatedCleanupItem { Item = "dataset_copy", Action = "deleted", Sha256 = new string('d', 64), At = Now.UtcDateTime }]
        };
        client.States[T1] = state;

        await Work(client, new FindingReader(), outputs: outputs, cleanup: cleanup).Execute();

        Assert.True(cleanup.Records[T1].Ended);
        Assert.Equal(("result", action, sha), cleanup.Records[T1].Items.Where(i => i.Item == "result").Select(i => (i.Item!, i.Action!, i.Sha256!)).Single());
        Assert.Equal(fileKept, outputs.Files.ContainsKey(T1));
        Assert.Equal(T1, Assert.Single(client.CleanupCalls).TaskId);
    }

    /// <summary>Leaves the bytes as they are, so tests that don't look at encryption read the released result.</summary>
    private sealed class PassThroughCipher : IResultCipher
    {
        public Task<byte[]> EncryptAsync(byte[] plaintext, CancellationToken ct) => Task.FromResult(plaintext);
        public Task<byte[]?> DecryptAsync(byte[] ciphertext, CancellationToken ct) => Task.FromResult<byte[]?>(ciphertext);
    }

    /// <summary>Marks what it encrypts, or fails as a missing aggregator key does.</summary>
    private sealed class MarkingCipher(bool noKey = false) : IResultCipher
    {
        public Task<byte[]> EncryptAsync(byte[] plaintext, CancellationToken ct) => noKey
            ? throw new ResultCipherException("FederatedTaskSettings:AggregatorPublicKeyPath is not set or the file does not exist")
            : Task.FromResult(Encoding.UTF8.GetBytes("crypt4gh:").Concat(plaintext).ToArray());
        public Task<byte[]?> DecryptAsync(byte[] ciphertext, CancellationToken ct) => throw new NotSupportedException();
    }

    // Only the aggregator can read what leaves: the approved bytes are encrypted, sent with the hash the reviewer approved,
    // and the TRE copy stays as it was and is marked released.
    [Fact]
    public async Task An_approved_result_is_released_encrypted_with_its_approved_hash()
    {
        var client = OneTask();
        client.Pending.Clear();
        var outputs = Saved("{\"schemaVersion\":1,\"datasetSha256\":\"" + new string('b', 64) + "\"}");
        var plain = outputs.Files[T1];
        var sha = ShaOf(plain);
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Approved(sha));
        client.Outcomes.Enqueue(new FederatedReportOutcome(200, null, null, $"1/{T1}/{sha}.c4gh", sha));

        await Work(client, new FindingReader(), outputs: outputs, approval: approval, cipher: new MarkingCipher()).ActOnDecision(T1);

        var call = Assert.Single(client.Calls);
        Assert.Equal(Encoding.UTF8.GetBytes("crypt4gh:").Concat(plain), call.Bytes);
        Assert.Equal(sha, call.Report.ResultSha256);
        // The dataset's hash is not a data value: it travels in clear, as on an error report, for the audit.
        Assert.Equal(new string('b', 64), call.Report.DatasetSha256);
        Assert.Equal(plain, outputs.Files[T1]);
        Assert.Equal(($"1/{T1}/{sha}.c4gh", sha), outputs.Released[T1]);
    }

    // Without the aggregator's key nothing leaves, and nothing leaves in clear: the decision stays recorded and the
    // release is tried again later.
    [Fact]
    public async Task Without_the_aggregators_key_the_release_is_held()
    {
        var client = OneTask();
        client.Pending.Clear();
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Approved(ShaOf(outputs.Files[T1])));

        await Assert.ThrowsAsync<ResultCipherException>(() =>
            Work(client, new FindingReader(), outputs: outputs, approval: approval, cipher: new MarkingCipher(noKey: true)).ActOnDecision(T1));

        Assert.Empty(client.Calls);
        Assert.False(outputs.Released.ContainsKey(T1));
        Assert.True(outputs.Files.ContainsKey(T1));
    }

    [Fact]
    public async Task Rejected_task_whose_file_is_gone_still_reports_the_rejection()
    {
        var client = OneTask();
        Waiting(client.Pending[0]);
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Rejected(new string('c', 64), "small cells"));

        await Work(client, new FindingReader(), approval: approval).Execute();

        var call = Assert.Single(client.Calls);
        Assert.Equal(TesState.CANCELEDEnum, call.Report.State);
        Assert.Equal("rejected_by_reviewer", call.Report.ErrorCode);
        Assert.Null(call.Bytes);
    }

    [Fact]
    public async Task ActOnDecision_releases_an_approved_task_that_is_not_in_the_pending_list()
    {
        var client = OneTask();
        client.Pending.Clear();
        var outputs = Saved();
        var sha = ShaOf(outputs.Files[T1]);
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Approved(sha));
        client.Outcomes.Enqueue(new FederatedReportOutcome(200, null, null, $"1/{T1}/{sha}.json", sha));

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).ActOnDecision(T1.ToUpperInvariant());

        var call = Assert.Single(client.Calls);
        Assert.Equal(T1, call.Report.TaskId);
        Assert.Equal(TesState.COMPLETEEnum, call.Report.State);
        Assert.Equal(sha, ShaOf(call.Bytes!));
        Assert.Equal(($"1/{T1}/{sha}.json", sha), outputs.Released[T1]);
    }

    [Fact]
    public async Task ActOnDecision_reports_a_rejection_with_its_reason()
    {
        var client = OneTask();
        client.Pending.Clear();
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Rejected(ShaOf(outputs.Files[T1]), "small cells"));

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).ActOnDecision(T1);

        var call = Assert.Single(client.Calls);
        Assert.Equal(TesState.CANCELEDEnum, call.Report.State);
        Assert.Equal("rejected_by_reviewer", call.Report.ErrorCode);
        Assert.Equal("small cells", call.Report.ErrorMessage);
        Assert.Null(call.Bytes);
    }

    [Fact]
    public async Task ActOnDecision_fails_an_approved_task_whose_file_changed()
    {
        var client = OneTask();
        client.Pending.Clear();
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Approved(ShaOf(outputs.Files[T1])));
        outputs.Files[T1] = Encoding.UTF8.GetBytes("{\"schemaVersion\":2}");

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).ActOnDecision(T1);

        var call = Assert.Single(client.Calls);
        Assert.Equal("result_changed_after_review", call.Report.ErrorCode);
        Assert.Null(call.Bytes);
        Assert.Empty(outputs.Released);
    }

    [Fact]
    public async Task ActOnDecision_does_nothing_for_a_pending_or_unknown_review()
    {
        var client = OneTask();
        client.Pending.Clear();
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, PendingReview(ShaOf(outputs.Files[T1])), true);

        var work = Work(client, new FindingReader(), outputs: outputs, approval: approval);
        await work.ActOnDecision(T1);
        await work.ActOnDecision("22222222-2222-2222-2222-222222222222");
        await work.ActOnDecision("not-a-guid");

        Assert.Empty(client.Calls);
        Assert.Empty(client.ProgressCalls);
        Assert.Empty(outputs.Released);
    }

    [Fact]
    public async Task Rejection_reason_is_cleaned_and_truncated()
    {
        var client = OneTask();
        Waiting(client.Pending[0]);
        var outputs = Saved();
        var reason = "small\ncells\t" + new string('r', 2000);
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, Rejected(ShaOf(outputs.Files[T1]), reason));

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        var message = Assert.Single(client.Calls).Report.ErrorMessage!;
        Assert.Equal(FederatedResultLimits.MaxErrorMessageLength, message.Length);
        Assert.StartsWith("small cells r", message);
        Assert.True(FederatedResultLimits.IsValidErrorMessage(message));
    }

    [Fact]
    public async Task Running_task_with_unregistered_record_registers_again()
    {
        var client = OneTask();
        client.Pending[0].State = TesState.RUNNINGEnum;
        var outputs = Saved();
        var sha = ShaOf(outputs.Files[T1]);
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, PendingReview(sha), registered: false);

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        Assert.Equal(sha, approval.Registered[T1].ResultSha256);
        Assert.Contains(T1, approval.Marked);
        Assert.Equal((T1, FederatedTaskPhase.WaitingForOutputApproval), Assert.Single(client.ProgressCalls));
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Running_task_with_registered_pending_record_reports_waiting_without_registering()
    {
        var client = OneTask();
        client.Pending[0].State = TesState.RUNNINGEnum;
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false }.Preset(T1, PendingReview(ShaOf(outputs.Files[T1])), registered: true);

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        Assert.Equal(0, approval.RegisterCalls);
        Assert.Equal((T1, FederatedTaskPhase.WaitingForOutputApproval), Assert.Single(client.ProgressCalls));
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Egress_not_configured_holds_the_result_and_uploads_nothing()
    {
        var client = OneTask();
        var outputs = new FakeResultOutputStore();
        var approval = new FakeOutputApproval { AutoApprove = false };

        await Work(client, Reader(), outputs: outputs, approval: approval, egress: new FakeEgressClient { IsConfigured = false }).Execute();

        Assert.Empty(client.Calls);
        Assert.DoesNotContain(client.ProgressCalls, p => p.Phase == FederatedTaskPhase.WaitingForOutputApproval);
        Assert.True(outputs.Files.ContainsKey(T1));
        Assert.Equal(0, approval.RegisterCalls);
    }

    [Fact]
    public async Task Registration_failure_leaves_task_running_for_next_poll()
    {
        var client = OneTask();
        var outputs = new FakeResultOutputStore();
        var approval = new FakeOutputApproval { AutoApprove = false, ThrowOnRegister = true };

        await Work(client, Reader(), outputs: outputs, approval: approval).Execute();

        Assert.Equal((T1, FederatedTaskPhase.Running), Assert.Single(client.ProgressCalls));
        Assert.Empty(client.Calls);
        Assert.True(outputs.Files.ContainsKey(T1));
    }

    [Theory]
    [InlineData(23 * 60, false)]   // first sent for review 23 hours ago: still an outage
    [InlineData(25 * 60, true)]    // 25 hours ago: past the one-day default
    public async Task Registration_failing_since_the_result_was_first_sent_gives_up_after_the_limit(int minutesAgo, bool givesUp)
    {
        var client = OneTask();
        client.Pending[0].State = TesState.RUNNINGEnum;
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false, ThrowOnRegister = true }
            .Preset(T1, OutputReview.Pending(ShaOf(outputs.Files[T1]), Now.AddMinutes(-minutesAgo)));

        await Work(client, new FindingReader(), outputs: outputs, approval: approval, startedAt: Now.AddDays(-3)).Execute();

        if (givesUp)
        {
            var call = Assert.Single(client.Calls);
            Assert.Equal(TesState.SYSTEMERROREnum, call.Report.State);
            Assert.Equal("internal_error", call.Report.ErrorCode);
            Assert.Null(call.Bytes);
            Assert.Contains(T1, approval.Withdrawn);
        }
        else
        {
            Assert.Empty(client.Calls);
            Assert.Empty(approval.Withdrawn);
        }
        Assert.Empty(client.ProgressCalls);
        Assert.Empty(outputs.Released);
    }

    [Fact]
    public async Task Withdrawn_pending_review_is_reported_failed_and_not_registered_again()
    {
        // Registration gave up and withdrew the review, but the failure report did not get through.
        var client = OneTask();
        client.Pending[0].State = TesState.RUNNINGEnum;
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false }
            .Preset(T1, OutputReview.Pending(ShaOf(outputs.Files[T1]), Now.AddDays(-2)));
        approval.Withdrawn.Add(T1);

        await Work(client, new FindingReader(), outputs: outputs, approval: approval).Execute();

        var call = Assert.Single(client.Calls);
        Assert.Equal(TesState.SYSTEMERROREnum, call.Report.State);
        Assert.Equal("internal_error", call.Report.ErrorCode);
        Assert.Equal(0, approval.RegisterCalls);
        Assert.Empty(client.ProgressCalls);
    }

    [Fact]
    public async Task Registration_failure_limit_counts_from_agent_start_when_that_is_later()
    {
        var client = OneTask();
        client.Pending[0].State = TesState.RUNNINGEnum;
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false, ThrowOnRegister = true }
            .Preset(T1, OutputReview.Pending(ShaOf(outputs.Files[T1]), Now.AddDays(-3)));

        await Work(client, new FindingReader(), outputs: outputs, approval: approval, startedAt: Now.AddHours(-1)).Execute();

        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Registration_failure_with_a_zero_limit_gives_up_at_once()
    {
        var client = OneTask();
        var outputs = new FakeResultOutputStore();
        var approval = new FakeOutputApproval { AutoApprove = false, ThrowOnRegister = true };
        var settings = Approving(RunnerImage);
        settings.EgressUnreachableGiveUpMinutes = 0;

        await Work(client, Reader(), outputs: outputs, approval: approval, settings: settings, startedAt: Now.AddDays(-1)).Execute();

        var call = Assert.Single(client.Calls);
        Assert.Equal("internal_error", call.Report.ErrorCode);
    }

    [Fact]
    public async Task Execute_running_report_network_failure_leaves_task_for_next_poll()
    {
        var client = OneTask();
        client.ThrowOnProgress = true;

        await Work(client, new FindingReader()).Execute();

        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Execute_running_report_409_already_final_skips_task()
    {
        var client = OneTask();
        client.ProgressOutcomes.Enqueue(new FederatedReportOutcome(409, "task_already_reported", "final", null, null));

        await Work(client, new FindingReader()).Execute();

        Assert.Single(client.ProgressCalls);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Execute_task_for_other_tre_does_not_report_running()
    {
        var client = new FakeClient();
        var task = PendingTask(T1);
        task.Tags!["fed.sites"] = "tre-b";
        client.Pending.Add(task);

        await Work(client, new FindingReader()).Execute();

        Assert.Empty(client.ProgressCalls);
        Assert.Empty(client.Calls);
    }

    [Theory]
    [InlineData(TesState.COMPLETEEnum)]
    [InlineData(TesState.CANCELEDEnum)]
    [InlineData(TesState.EXECUTORERROREnum)]
    [InlineData(TesState.UNKNOWNEnum)]
    public async Task Execute_task_in_unexpected_state_is_skipped(TesState state)
    {
        var client = OneTask();
        client.Pending[0].State = state;

        await Work(client, new FindingReader()).Execute();

        Assert.Empty(client.ProgressCalls);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Execute_ambiguous_dataset_is_rejected_without_reporting_running()
    {
        var client = new FakeClient();
        client.Pending.Add(PendingTask(T1));
        var store = Store().Add("dataset/cohort_2024/second.csv", Csv);

        await Work(client, store).Execute();

        Assert.Empty(client.ProgressCalls);
        var report = Assert.Single(client.Reports);
        Assert.Equal(TesState.CANCELEDEnum, report.State);
        Assert.Equal("ambiguous_dataset", report.ErrorCode);
    }

    [Fact]
    public async Task Execute_store_failure_while_finding_dataset_leaves_task_for_next_poll()
    {
        var client = OneTask();
        client.Pending.Add(PendingTask(T2));

        await Work(client, new FailingResolveReader()).Execute();

        // Nothing is reported for either task, and the failure of the first does not stop the second being tried.
        Assert.Empty(client.ProgressCalls);
        Assert.Empty(client.Calls);
    }

    private sealed class FailingResolveReader : IDatasetReader
    {
        public Task<DatasetResolveResult> ResolveAsync(string datasetName, CancellationToken ct) => throw new IOException("store down");
    }

    [Fact]
    public async Task Execute_running_report_409_task_busy_leaves_task_for_next_poll()
    {
        var client = OneTask();
        client.ProgressOutcomes.Enqueue(new FederatedReportOutcome(409, "task_busy", "busy", null, null));

        await Work(client, new FindingReader()).Execute();

        Assert.Single(client.ProgressCalls);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Result_409_task_busy_does_not_mark_released_and_keeps_the_saved_file()
    {
        var client = OneTask();
        client.Outcomes.Enqueue(new FederatedReportOutcome(409, "task_busy", "busy", null, null));
        var outputs = new FakeResultOutputStore();

        await Work(client, Store(), outputs: outputs).Execute();

        // One release attempt, no follow-up report, the TRE copy is kept untagged for the next poll to release.
        Assert.Single(client.Calls);
        Assert.Empty(outputs.Released);
        Assert.Single(outputs.Files);
    }

    [Fact]
    public async Task Error_report_409_task_busy_sends_nothing_more()
    {
        var client = new FakeClient();
        client.Pending.Add(PendingTask(T1, "nope"));
        client.Outcomes.Enqueue(new FederatedReportOutcome(409, "task_busy", "busy", null, null));
        var outputs = new FakeResultOutputStore();

        await Work(client, Store(), outputs: outputs).Execute();

        Assert.Single(client.Calls);
        Assert.Empty(outputs.Files);
    }

    [Fact]
    public async Task Execute_dataset_bucket_unreachable_soon_after_agent_start_retries_a_long_queued_task()
    {
        // Queued 10 hours ago, for example held while ApprovedImages was missing; the Agent was restarted a minute ago.
        var client = OneTask();
        client.Pending[0].CreationTime = Now.AddMinutes(-600);

        await Work(client, new FailingResolveReader(), startedAt: Now.AddMinutes(-1)).Execute();

        Assert.Empty(client.Reports);
    }

    [Fact]
    public async Task Execute_dataset_bucket_unreachable_gives_up_once_the_agent_has_run_for_the_whole_window()
    {
        var client = OneTask();
        client.Pending[0].CreationTime = Now.AddMinutes(-600);

        await Work(client, new FailingResolveReader(), startedAt: Now.AddMinutes(-60)).Execute();

        Assert.Equal("internal_error", Assert.Single(client.Reports).ErrorCode);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(600)]
    public async Task Execute_dataset_bucket_unreachable_for_too_long_reports_internal_error(int ageMinutes)
    {
        var client = OneTask();
        client.Pending[0].CreationTime = Now.AddMinutes(-ageMinutes);

        await Work(client, new FailingResolveReader()).Execute();

        Assert.Empty(client.ProgressCalls);
        var report = Assert.Single(client.Reports);
        Assert.Equal(TesState.SYSTEMERROREnum, report.State);
        Assert.Equal("internal_error", report.ErrorCode);
        Assert.Null(report.RejectedAt);
        Assert.DoesNotContain("store down", report.ErrorMessage);
    }

    [Fact]
    public async Task Execute_dataset_bucket_unreachable_uses_the_configured_give_up_time()
    {
        var client = OneTask();
        client.Pending[0].CreationTime = Now.AddMinutes(-10);

        await Work(client, new FailingResolveReader(), settings: new FederatedTaskSettings { DatasetUnreachableGiveUpMinutes = 5, ApprovedImages = [RunnerImage] }).Execute();

        Assert.Equal("internal_error", Assert.Single(client.Reports).ErrorCode);
    }

    [Fact]
    public async Task Execute_dataset_bucket_unreachable_without_creation_time_reports_internal_error()
    {
        var client = OneTask();
        client.Pending[0].CreationTime = null;

        await Work(client, new FailingResolveReader()).Execute();

        Assert.Equal("internal_error", Assert.Single(client.Reports).ErrorCode);
    }

    [Fact]
    public async Task Execute_dataset_listing_fails_on_a_young_queued_task_reports_nothing_and_retries_next_poll()
    {
        var client = OneTask();
        var store = Store();
        store.ThrowOnList = true;

        await Work(client, store).Execute();

        // A storage outage while the input checks look for the dataset is retried, not failed as internal_error.
        Assert.Empty(client.Calls);
        Assert.Empty(client.ProgressCalls);
    }

    [Fact]
    public async Task Execute_dataset_listing_fails_for_too_long_reports_internal_error()
    {
        var client = OneTask();
        client.Pending[0].CreationTime = Now.AddMinutes(-60);
        var store = Store();
        store.ThrowOnList = true;

        await Work(client, store).Execute();

        // Like a read failure, a listing failure gives up after the retry window instead of waiting for ever.
        var report = Assert.Single(client.Reports);
        Assert.Equal(TesState.SYSTEMERROREnum, report.State);
        Assert.Equal("internal_error", report.ErrorCode);
        // The scan ran before the listing failed, so the report names its rules.
        Assert.Equal("test", report.ScanRulesVersion);
        Assert.Equal(FakeCodeScanner.Sha, report.ScanRulesSha256);
    }

    [Fact]
    public async Task Execute_dataset_read_fails_on_a_young_queued_task_marks_it_running_and_reports_nothing_else()
    {
        var client = OneTask();
        var outputs = new FakeResultOutputStore();

        await Work(client, new FakeExecution(() => throw new DatasetStoreException("read failed", new IOException("store down"))), outputs: outputs).Execute();

        // Marked running before the read; the failed read leaves it running for the next poll to resume.
        Assert.Single(client.ProgressCalls);
        Assert.Empty(client.Calls);
        Assert.Empty(outputs.Files);
    }

    [Fact]
    public async Task Execute_dataset_read_fails_on_a_young_running_task_reports_nothing()
    {
        var client = OneTask();
        client.Pending[0].State = TesState.RUNNINGEnum;

        await Work(client, new FakeExecution(() => throw new DatasetStoreException("read failed", new IOException("store down")))).Execute();

        Assert.Empty(client.ProgressCalls);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Execute_dataset_read_fails_for_too_long_reports_internal_error()
    {
        var client = OneTask();
        client.Pending[0].State = TesState.RUNNINGEnum;
        client.Pending[0].CreationTime = Now.AddMinutes(-60);

        await Work(client, new FakeExecution(() => throw new DatasetStoreException("read failed", new IOException("store down")))).Execute();

        var report = Assert.Single(client.Reports);
        Assert.Equal(TesState.SYSTEMERROREnum, report.State);
        Assert.Equal("internal_error", report.ErrorCode);
        Assert.DoesNotContain("store down", report.ErrorMessage);
    }

    [Fact]
    public async Task Execute_run_failure_on_a_young_task_is_still_reported_at_once()
    {
        var client = OneTask();

        await Work(client, new FakeExecution(ExecutionResult.RunFailed(FederatedTaskErrorCodes.RunFailed, "the code raised an error"))).Execute();

        Assert.Equal("run_failed", Assert.Single(client.Reports).ErrorCode);
    }

    [Fact]
    public async Task Execute_dataset_read_fault_that_is_not_the_bucket_is_reported_at_once()
    {
        var client = OneTask();

        await Work(client, new FakeExecution(() => throw new InvalidOperationException("parser bug"))).Execute();

        // A young task: a bucket failure would be retried, but waiting cannot fix a fault in the TRE.
        Assert.Single(client.ProgressCalls);
        var report = Assert.Single(client.Reports);
        Assert.Equal(TesState.SYSTEMERROREnum, report.State);
        Assert.Equal("internal_error", report.ErrorCode);
    }

    /// <summary>
    /// Stands in for the task execution; records what it was asked to do. By default no run exists and a run can
    /// start. Queued results are returned first, then <c>run</c>.
    /// </summary>
    private sealed class FakeExecution(Func<TesTask, ExecutionResult> run) : IFederatedTaskExecution
    {
        public FakeExecution(Func<ExecutionResult> run) : this(_ => run())
        {
        }

        public FakeExecution(params ExecutionResult[] results) : this(() => throw new InvalidOperationException("no result queued"))
        {
            foreach (var r in results) Results.Enqueue(r);
        }

        public Queue<ExecutionResult> Results { get; } = new();
        public bool HasRun { get; set; }
        public bool CanStart { get; set; } = true;
        public Exception? HasRunFault { get; set; }
        public Exception? CanStartFault { get; set; }
        public bool ThrowOnSweep { get; set; }
        /// <summary>When set, each removal records whether the task's result was saved at that moment.</summary>
        public FakeResultOutputStore? Outputs { get; set; }

        public List<(string? TaskId, FederatedTaskSpec Spec, string? FileKey)> Runs { get; } = new();
        public List<string> HasRunCalls { get; } = new();
        public int CanStartCalls { get; private set; }
        public List<string> Removed { get; } = new();
        public List<bool> SavedWhenRemoved { get; } = new();
        public List<IReadOnlyCollection<string>> Sweeps { get; } = new();

        public Task<bool> HasRunAsync(string taskId, CancellationToken ct)
        {
            HasRunCalls.Add(taskId);
            if (HasRunFault != null) throw HasRunFault;
            return Task.FromResult(HasRun);
        }

        public Task<bool> CanStartAsync(FederatedTaskSpec spec, CancellationToken ct)
        {
            CanStartCalls++;
            if (CanStartFault != null) throw CanStartFault;
            return Task.FromResult(CanStart);
        }

        public Task<ExecutionResult> RunAsync(TesTask task, FederatedTaskSpec spec, string? fileKey, CancellationToken ct)
        {
            Runs.Add((task.Id, spec, fileKey));
            return Task.FromResult(Results.Count > 0 ? Results.Dequeue() : run(task));
        }

        public Task RemoveRunAsync(string taskId, CancellationToken ct)
        {
            Removed.Add(taskId);
            if (Outputs != null) SavedWhenRemoved.Add(Outputs.Files.ContainsKey(taskId));
            return Task.CompletedTask;
        }

        public Task SweepAsync(IReadOnlyCollection<string> pendingTaskIds, CancellationToken ct)
        {
            Sweeps.Add(pendingTaskIds.ToList());
            if (ThrowOnSweep) throw new HttpRequestException("docker down");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Execute_substituted_execution_result_is_saved_and_released()
    {
        var client = OneTask();
        var outputs = new FakeResultOutputStore();
        var document = AnalysisDocument();
        var execution = new FakeExecution(() => ExecutionResult.Ok(document));

        // The reader only finds the dataset for the input checks; the substitute does not read it.
        await Work(client, new FindingReader(), outputs: outputs, execution: execution).Execute();

        var run = Assert.Single(execution.Runs);
        Assert.Equal(T1, run.TaskId);
        Assert.Equal("run-analysis", run.Spec.Operation);
        Assert.Equal("dataset/cohort_2024/data.csv", run.FileKey);
        Assert.Equal(new[] { "progress:running", "report:COMPLETEEnum" }, client.Order);

        var expected = FederatedResultDocumentJson.SerializeAnalysis(document);
        Assert.Equal(expected, outputs.Files[T1]);
        var call = Assert.Single(client.Calls);
        Assert.Equal(TesState.COMPLETEEnum, call.Report.State);
        Assert.Equal(expected, call.Bytes);
    }

    [Fact]
    public async Task Execute_substituted_execution_error_is_reported_as_executor_error()
    {
        var client = OneTask();
        var outputs = new FakeResultOutputStore();
        var sha = new string('b', 64);
        var execution = new FakeExecution(() => ExecutionResult.Fail(FederatedTaskErrorCodes.RunFailed, "the code raised an error", sha));

        await Work(client, new FindingReader(), outputs: outputs, execution: execution).Execute();

        var report = Assert.Single(client.Reports);
        Assert.Equal(TesState.EXECUTORERROREnum, report.State);
        Assert.Null(report.RejectedAt);
        Assert.Equal("run_failed", report.ErrorCode);
        Assert.Equal("the code raised an error", report.ErrorMessage);
        Assert.Equal(sha, report.DatasetSha256);
        Assert.Empty(outputs.Files);
    }

    [Fact]
    public async Task Execute_substituted_execution_does_not_run_when_input_checks_reject_the_task()
    {
        var client = OneTask();
        var execution = new FakeExecution(() => ExecutionResult.Ok(AnalysisDocument()));

        await Work(client, new FindingReader(), settings: Approving("other:1"), execution: execution).Execute();

        Assert.Empty(execution.Runs);
        Assert.Equal("image_not_approved", Assert.Single(client.Reports).ErrorCode);
    }

    private static Exception RunFault(string fault) => fault switch
    {
        "store" => new DatasetStoreException("read failed", new IOException("store down")),
        "docker-500" => new DockerApiException(HttpStatusCode.InternalServerError, "daemon restarting"),
        "docker-socket" => new HttpRequestException("connection refused"),
        "docker-404" => new DockerApiException(HttpStatusCode.NotFound, "no such image"),
        _ => new InvalidOperationException("container crashed")
    };

    [Theory]
    [InlineData("store")]
    [InlineData("docker-500")]
    [InlineData("docker-socket")]
    public async Task Execute_substituted_execution_fault_that_may_pass_keeps_a_young_task_running_and_its_run(string fault)
    {
        var client = OneTask();
        var execution = new FakeExecution(() => throw RunFault(fault));

        await Work(client, new FindingReader(), execution: execution).Execute();

        Assert.Single(client.ProgressCalls);
        Assert.Empty(client.Calls);
        Assert.Empty(execution.Removed);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(61, true)]
    public async Task Execute_docker_fault_window_counts_from_the_first_fault_not_the_queue(int faultMinutesAgo, bool givenUp)
    {
        // Queued long ago (a dataset outage this old would be given up at once), but Docker only now went away.
        var client = OneTask();
        client.Pending[0].CreationTime = Now.AddMinutes(-600);
        var faults = new DockerFaultTimes();
        if (faultMinutesAgo > 0) faults.FirstSeen(T1, Now.AddMinutes(-faultMinutesAgo));
        var execution = new FakeExecution(() => throw RunFault("docker-500"));

        await Work(client, new FindingReader(), execution: execution, dockerFaults: faults).Execute();

        Assert.Equal(givenUp ? new[] { "internal_error" } : [], client.Reports.Select(r => r.ErrorCode));
        Assert.Equal(givenUp ? 1 : 0, execution.Removed.Count);
    }

    /// <summary>
    /// A Docker fault before the run starts (checking for a run, or for room to start one) is handled like one during
    /// the run: one that may pass keeps the task's phase until the window ends, any other is reported at once. A wrong
    /// DockerEndpoint must not leave the task queued for ever with nothing the orchestrator can see.
    /// </summary>
    [Theory]
    [InlineData("has-run", "docker-socket", 0, false)]
    [InlineData("has-run", "docker-socket", 61, true)]
    [InlineData("has-run", "docker-404", 0, true)]
    [InlineData("can-start", "docker-500", 0, false)]
    [InlineData("can-start", "docker-500", 61, true)]
    [InlineData("can-start", "docker-404", 0, true)]
    public async Task Execute_docker_fault_before_the_run_is_retried_then_reported(string call, string fault,
        int faultMinutesAgo, bool reported)
    {
        var client = OneTask();
        var faults = new DockerFaultTimes();
        if (faultMinutesAgo > 0) faults.FirstSeen(T1, Now.AddMinutes(-faultMinutesAgo));
        var execution = new FakeExecution(ExecutionResult.InProgress());
        if (call == "has-run") execution.HasRunFault = RunFault(fault);
        else execution.CanStartFault = RunFault(fault);

        await Work(client, new FindingReader(), execution: execution, dockerFaults: faults).Execute();

        Assert.Empty(execution.Runs);
        Assert.Equal(reported ? new[] { "internal_error" } : [], client.Reports.Select(r => r.ErrorCode));
    }

    [Theory]
    [InlineData("other")]
    [InlineData("docker-404")]
    public async Task Execute_substituted_execution_that_throws_reports_internal_error(string fault)
    {
        var client = OneTask();
        var execution = new FakeExecution(() => throw RunFault(fault));

        await Work(client, new FindingReader(), execution: execution).Execute();

        var report = Assert.Single(client.Reports);
        Assert.Equal(TesState.SYSTEMERROREnum, report.State);
        Assert.Equal("internal_error", report.ErrorCode);
    }

    // Code tasks: the poll moves the run one step per poll (start, check, collect) and never waits for it.

    private static FederatedAnalysisResultDocument AnalysisDocument(string taskId = T1) => new()
    {
        TaskId = taskId,
        Tre = "tre-a",
        StudyId = "study-1",
        Operation = FederatedTesProfile.RunAnalysisCommand,
        Dataset = "cohort_2024",
        DatasetSha256 = new string('a', 64),
        CompletedAt = Now,
        Result = new FederatedAnalysisResult { N = 3, Value = JsonDocument.Parse("{\"n\":3}").RootElement.Clone() }
    };

    [Fact]
    public async Task QueuedTask_IsMarkedRunningAndStarted()
    {
        var client = OneTask();
        var execution = new FakeExecution(ExecutionResult.InProgress());

        await Work(client, execution).Execute();

        var run = Assert.Single(execution.Runs);
        Assert.Equal(T1, run.TaskId);
        Assert.Equal(client.Pending[0].Tags!["fed.code_sha256"], run.Spec.CodeSha256);
        Assert.Equal("dataset/cohort_2024/data.csv", run.FileKey);
        Assert.Equal(new[] { (T1, FederatedTaskPhase.Running) }, client.ProgressCalls);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task InProgress_KeepsPhaseAndSendsNoReport()
    {
        var client = OneTask(TesState.RUNNINGEnum);
        var outputs = new FakeResultOutputStore();
        var execution = new FakeExecution(ExecutionResult.InProgress()) { HasRun = true };

        await Work(client, execution, outputs: outputs).Execute();

        Assert.Single(execution.Runs);
        Assert.Empty(client.Calls);
        Assert.Empty(client.ProgressCalls);
        Assert.Empty(outputs.Files);
        Assert.Empty(execution.Removed);
    }

    [Fact]
    public async Task ExistingRun_SkipsInputChecksAndRunningReport()
    {
        var client = OneTask(TesState.RUNNINGEnum);
        var execution = new FakeExecution(ExecutionResult.InProgress()) { HasRun = true };
        var store = new FakeDatasetStore();

        // The dataset store is empty: input checks that ran would reject the task with dataset_not_found.
        await Work(client, execution, new DatasetReader(store, new FederatedTaskSettings())).Execute();

        Assert.Equal(new[] { T1 }, execution.HasRunCalls);
        var run = Assert.Single(execution.Runs);
        Assert.Null(run.FileKey);
        Assert.Equal(0, execution.CanStartCalls);
        Assert.Equal(0, store.ListCalls);
        Assert.Empty(client.ProgressCalls);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task AtCapacity_NoRunningReportAndNoStart()
    {
        var client = OneTask();
        var execution = new FakeExecution(ExecutionResult.InProgress()) { CanStart = false };

        await Work(client, execution).Execute();

        Assert.Equal(1, execution.CanStartCalls);
        Assert.Empty(execution.Runs);
        Assert.Empty(client.ProgressCalls);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task RunFailure_WithInputCheckCode_IsExecutorError()
    {
        var client = OneTask(TesState.RUNNINGEnum);
        var execution = new FakeExecution(ExecutionResult.RunFailed("dataset_not_found", "the runner found no dataset")) { HasRun = true };

        await Work(client, execution).Execute();

        var report = Assert.Single(client.Reports);
        Assert.Equal(TesState.EXECUTORERROREnum, report.State);
        Assert.Null(report.RejectedAt);
        Assert.Equal("dataset_not_found", report.ErrorCode);
    }

    [Fact]
    public async Task ErrorReportNotAccepted_KeepsRun()
    {
        var client = OneTask(TesState.RUNNINGEnum);
        client.Outcomes.Enqueue(new FederatedReportOutcome(503, null, null, null, null));
        var execution = new FakeExecution(ExecutionResult.RunFailed(FederatedTaskErrorCodes.Timeout, "the run took too long")) { HasRun = true };

        await Work(client, execution).Execute();

        Assert.Single(client.Reports);
        Assert.Empty(execution.Removed);
    }

    [Theory]
    [InlineData(200, null)]
    [InlineData(409, FederatedTaskErrorCodes.TaskAlreadyReported)]
    [InlineData(409, FederatedTaskErrorCodes.TaskCanceling)]
    public async Task ErrorReportAccepted_RemovesRun(int status, string? errorCode)
    {
        var client = OneTask(TesState.RUNNINGEnum);
        client.Outcomes.Enqueue(new FederatedReportOutcome(status, errorCode, null, null, null));
        var execution = new FakeExecution(ExecutionResult.RunFailed(FederatedTaskErrorCodes.Timeout, "the run took too long")) { HasRun = true };

        await Work(client, execution).Execute();

        Assert.Equal(TesState.EXECUTORERROREnum, Assert.Single(client.Reports).State);
        Assert.Equal(new[] { T1 }, execution.Removed);
    }

    [Fact]
    public async Task ErrorReportBusy_KeepsRun()
    {
        var client = OneTask(TesState.RUNNINGEnum);
        client.Outcomes.Enqueue(new FederatedReportOutcome(409, FederatedTaskErrorCodes.TaskBusy, null, null, null));
        var execution = new FakeExecution(ExecutionResult.RunFailed(FederatedTaskErrorCodes.RunFailed, "the code failed")) { HasRun = true };

        await Work(client, execution).Execute();

        Assert.Empty(execution.Removed);
    }

    [Fact]
    public async Task AnalysisSuccess_SavedThenRunRemoved()
    {
        var client = OneTask(TesState.RUNNINGEnum);
        var outputs = new FakeResultOutputStore();
        var document = AnalysisDocument();
        var execution = new FakeExecution(ExecutionResult.Ok(document)) { HasRun = true, Outputs = outputs };

        await Work(client, execution, outputs: outputs).Execute();

        var expected = FederatedResultDocumentJson.SerializeAnalysis(document);
        Assert.Equal(expected, outputs.Files[T1]);
        Assert.Equal(new[] { T1 }, execution.Removed);
        Assert.Equal(new[] { true }, execution.SavedWhenRemoved);
        var call = Assert.Single(client.Calls);
        Assert.Equal(TesState.COMPLETEEnum, call.Report.State);
        Assert.Equal(expected, call.Bytes);
    }

    [Fact]
    public async Task Cancel_RemovesRun()
    {
        var client = OneTask(TesState.RUNNINGEnum);
        Canceling(client.Pending[0]);
        var outputs = new FakeResultOutputStore();
        outputs.Files[T1] = Encoding.UTF8.GetBytes("{\"schemaVersion\":1}");
        var execution = new FakeExecution { HasRun = true, Outputs = outputs };

        await Work(client, execution, outputs: outputs).Execute();

        Assert.Equal(new[] { T1 }, execution.Removed);
        // The run is removed before the result.
        Assert.Equal(new[] { true }, execution.SavedWhenRemoved);
        Assert.Empty(outputs.Files);
        Assert.Empty(execution.Runs);
        Assert.Equal(new[] { (T1, FederatedTaskPhase.Canceled) }, client.ProgressCalls);
    }

    [Fact]
    public async Task Cancel_RemovesRunEvenWhenWithdrawalFails()
    {
        var client = OneTask(TesState.RUNNINGEnum);
        Canceling(client.Pending[0]);
        var outputs = Saved();
        var approval = new FakeOutputApproval { AutoApprove = false, FailClose = true }.Preset(T1, PendingReview(ShaOf(outputs.Files[T1])), registered: true);
        var execution = new FakeExecution { HasRun = true };

        await Work(client, execution, outputs: outputs, approval: approval).Execute();

        Assert.Equal(new[] { T1 }, execution.Removed);
        Assert.Empty(client.ProgressCalls);
    }

    [Fact]
    public async Task RunThatThrows_ReportsInternalErrorAndRemovesRun()
    {
        var client = OneTask(TesState.RUNNINGEnum);
        var execution = new FakeExecution(() => throw new InvalidOperationException("docker crashed")) { HasRun = true };

        await Work(client, execution).Execute();

        var report = Assert.Single(client.Reports);
        Assert.Equal(TesState.SYSTEMERROREnum, report.State);
        Assert.Equal("internal_error", report.ErrorCode);
        Assert.Equal(new[] { T1 }, execution.Removed);
    }

    [Fact]
    public async Task RunThatThrows_ErrorReportNotAccepted_KeepsRun()
    {
        var client = OneTask(TesState.RUNNINGEnum);
        client.Outcomes.Enqueue(new FederatedReportOutcome(503, null, null, null, null));
        var execution = new FakeExecution(() => throw new InvalidOperationException("docker crashed")) { HasRun = true };

        await Work(client, execution).Execute();

        Assert.Single(client.Reports);
        Assert.Empty(execution.Removed);
    }

    [Fact]
    public async Task RunStoreFailure_PastGiveUpWindow_ReportsAndRemovesRun()
    {
        var client = OneTask(TesState.RUNNINGEnum);
        client.Pending[0].CreationTime = Now.AddMinutes(-600);
        var execution = new FakeExecution(() => throw new DatasetStoreException("staging failed", new IOException("store down"))) { HasRun = true };

        await Work(client, execution).Execute();

        Assert.Equal("internal_error", Assert.Single(client.Reports).ErrorCode);
        Assert.Equal(new[] { T1 }, execution.Removed);
    }

    [Fact]
    public async Task RunStoreFailure_WithinGiveUpWindow_KeepsRun()
    {
        var client = OneTask(TesState.RUNNINGEnum);
        var execution = new FakeExecution(() => throw new DatasetStoreException("staging failed", new IOException("store down"))) { HasRun = true };

        await Work(client, execution).Execute();

        Assert.Empty(client.Calls);
        Assert.Empty(execution.Removed);
    }

    [Fact]
    public async Task RunningCodeTask_WithoutRun_IsStartedAgain()
    {
        var client = OneTask(TesState.RUNNINGEnum);
        var execution = new FakeExecution(ExecutionResult.InProgress());

        await Work(client, execution).Execute();

        var run = Assert.Single(execution.Runs);
        Assert.Equal("dataset/cohort_2024/data.csv", run.FileKey);
        Assert.Empty(client.ProgressCalls);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Sweep_GetsThePendingTaskIdsInCanonicalForm()
    {
        var client = new FakeClient();
        var task = PendingTask(T1.ToUpperInvariant());
        client.Pending.Add(task);
        var bad = PendingTask("not-a-guid");
        client.Pending.Add(bad);
        var execution = new FakeExecution(ExecutionResult.InProgress());

        await Work(client, execution).Execute();

        Assert.Equal(new[] { T1 }, Assert.Single(execution.Sweeps));
    }

    [Fact]
    public async Task Sweep_RunsWhenNothingIsPending()
    {
        var client = new FakeClient();
        var execution = new FakeExecution();

        await Work(client, execution).Execute();

        Assert.Empty(Assert.Single(execution.Sweeps));
    }

    [Fact]
    public async Task SweepFailure_DoesNotStopPoll()
    {
        var client = OneTask();
        var execution = new FakeExecution(ExecutionResult.InProgress()) { ThrowOnSweep = true };

        await Work(client, execution).Execute();

        Assert.Single(execution.Sweeps);
        Assert.Single(execution.Runs);
    }

    [Fact]
    public async Task EgressRegistration_IncludesCodeSha()
    {
        var client = OneTask(TesState.RUNNINGEnum);
        var approval = new FakeOutputApproval();
        var execution = new FakeExecution(ExecutionResult.Ok(AnalysisDocument())) { HasRun = true };

        await Work(client, execution, approval: approval).Execute();

        var codeSha = client.Pending[0].Tags!["fed.code_sha256"];
        Assert.EndsWith($" code sha256 {codeSha}", approval.Registered[T1].Name);
    }

    /// <summary>
    /// Tests that read the log. They swap Serilog's global logger, so they run alone in GlobalLoggerCollection; the rest
    /// of this class runs in parallel as usual.
    /// </summary>
    [Collection(GlobalLoggerCollection.Name)]
    public class LogTests
    {
        private sealed class CollectingSink : Serilog.Core.ILogEventSink
        {
            public List<Serilog.Events.LogEvent> Events { get; } = new();

            public void Emit(Serilog.Events.LogEvent logEvent)
            {
                lock (Events) Events.Add(logEvent);
            }
        }

        /// <summary>Runs the work with a collecting global logger; returns the events whose template contains the text.</summary>
        private static async Task<List<Serilog.Events.LogEvent>> Logged(string text, Func<Task> work)
        {
            var sink = new CollectingSink();
            var previous = Serilog.Log.Logger;
            Serilog.Log.Logger = new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
            try
            {
                await work();
            }
            finally
            {
                Serilog.Log.Logger = previous;
            }

            lock (sink.Events) return sink.Events.Where(e => e.MessageTemplate.Text.Contains(text)).ToList();
        }

        private static FakeResultOutputStore SavedResult()
        {
            var outputs = new FakeResultOutputStore();
            outputs.Files[T1] = Encoding.UTF8.GetBytes("{\"schemaVersion\":1}");
            return outputs;
        }

        [Fact]
        public async Task RunningCodeTask_WithoutRun_LogsRestartWarning()
        {
            var client = OneTask(TesState.RUNNINGEnum);
            var execution = new FakeExecution(ExecutionResult.InProgress());

            var events = await Logged("starting it again", () => Work(client, execution).Execute());

            Assert.Equal(Serilog.Events.LogEventLevel.Warning, Assert.Single(events).Level);
        }

        [Theory]
        [InlineData(TesState.QUEUEDEnum, false)]
        [InlineData(TesState.RUNNINGEnum, true)]
        public async Task RestartWarning_OnlyForRunningCodeTaskWithoutRun(TesState state, bool hasRun)
        {
            var client = OneTask(state);
            var execution = new FakeExecution(ExecutionResult.InProgress()) { HasRun = hasRun };

            var events = await Logged("starting it again", () => Work(client, execution).Execute());

            Assert.Empty(events);
        }

        [Fact]
        public async Task Execute_without_approved_images_logs_once_per_poll()
        {
            var client = new FakeClient();
            client.Pending.Add(PendingTask(T1));
            client.Pending.Add(PendingTask(T2));
            client.Pending.Add(PendingTask("33333333-3333-3333-3333-333333333333"));

            var events = await Logged("ApprovedImages", () => Work(client, Store(), Approving()).Execute());

            Assert.Equal(Serilog.Events.LogEventLevel.Error, Assert.Single(events).Level);
        }

        [Fact]
        public async Task Execute_without_egress_credentials_logs_once_per_poll()
        {
            var client = new FakeClient();
            client.Pending.Add(PendingTask(T1));
            client.Pending.Add(PendingTask(T2));

            var events = await Logged("FederatedEgressSettings", () =>
                Work(client, Reader(), approval: new FakeOutputApproval { AutoApprove = false },
                    egress: new FakeEgressClient { IsConfigured = false }).Execute());

            var e = Assert.Single(events);
            Assert.Equal(Serilog.Events.LogEventLevel.Error, e.Level);
            Assert.Equal("2", e.Properties["Count"].ToString());
        }

        [Fact]
        public async Task Execute_saved_result_whose_image_is_no_longer_approved_is_released_with_a_warning()
        {
            var client = new FakeClient();
            client.Pending.Add(PendingTask(T1));

            var events = await Logged("no longer approved", () =>
                Work(client, new FindingReader(), outputs: SavedResult(), settings: Approving("other:1")).Execute());

            // Releasing is output approval's call, not the input checks'; the site is told the image check was skipped.
            Assert.Equal(TesState.COMPLETEEnum, Assert.Single(client.Reports).State);
            Assert.Equal(Serilog.Events.LogEventLevel.Warning, Assert.Single(events).Level);
        }

        [Fact]
        public async Task Execute_saved_result_whose_image_is_approved_is_released_without_a_warning()
        {
            var client = new FakeClient();
            client.Pending.Add(PendingTask(T1));

            var events = await Logged("no longer approved", () =>
                Work(client, new FindingReader(), outputs: SavedResult()).Execute());

            Assert.Equal(TesState.COMPLETEEnum, Assert.Single(client.Reports).State);
            Assert.Empty(events);
        }
    }
}
