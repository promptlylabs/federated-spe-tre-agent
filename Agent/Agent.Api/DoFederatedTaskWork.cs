using Agent.Api.Models;
using Agent.Api.FederatedTasks;
using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;
using Hangfire;
using Microsoft.Extensions.Configuration;
using Serilog;

namespace Agent.Api
{
    public interface IDoFederatedTaskWork
    {
        [AutomaticRetry(Attempts = 0)]
        [DisableConcurrentExecution(timeoutInSeconds: 300)]
        Task Execute();

        /// <summary>
        /// Releases or rejects one task as soon as its reviewer's decision is recorded, without waiting for the task
        /// to come up in a poll. Retried by Hangfire on a transport failure; the poll acts on the decision too.
        /// </summary>
        Task ActOnDecision(string taskId);
    }

    /// <summary>
    /// Polls Submission for pending federated tasks, runs each against its dataset and reports the result.
    /// </summary>
    public class DoFederatedTaskWork : IDoFederatedTaskWork
    {
        private readonly IFederatedTaskClient _client;
        private readonly IFederatedTaskExecution _execution;
        private readonly IResultOutputStore _outputs;
        private readonly IOutputApproval _approval;
        private readonly IEgressReviewClient _egress;
        private readonly IConfiguration _config;
        private readonly TimeProvider _clock;
        private readonly FederatedTaskSettings _settings;
        private readonly FederatedInputChecks _checks;
        private readonly AgentStartTime _startedAt;
        private readonly DockerFaultTimes _dockerFaults;
        private readonly TrustedTaskKeys _trustedKeys;

        public DoFederatedTaskWork(IFederatedTaskClient client, IDatasetReader reader, IFederatedTaskExecution execution,
            IResultOutputStore outputs, IOutputApproval approval, IEgressReviewClient egress, IConfiguration config,
            TimeProvider clock, FederatedTaskSettings settings, AgentStartTime startedAt, ICodeScanner scanner,
            TrustedTaskKeys trustedKeys, IResultCipher cipher, ICleanupRecordStore cleanup, ReleaseSigner signer,
            DockerFaultTimes? dockerFaults = null)
        {
            _signer = signer;
            _cipher = cipher;
            _cleanup = cleanup;
            _trustedKeys = trustedKeys;
            _dockerFaults = dockerFaults ?? new DockerFaultTimes();
            _client = client;
            _execution = execution;
            _outputs = outputs;
            _approval = approval;
            _egress = egress;
            _config = config;
            _clock = clock;
            _settings = settings;
            _checks = new FederatedInputChecks(reader, settings, scanner);
            _startedAt = startedAt;
        }

        public async Task Execute()
        {
            // Don't execute if no credentials have been uploaded.
            if (!_client.IsConfigured)
            {
                Log.Warning("Federated tasks: the TRE service account is not configured (ConfigInputMethod Upload with ClientId, and PrivateKeyPath and KeyId or ClientSecret); not polling");
                return;
            }

            // Without its own name the agent cannot tell which tasks are addressed to it; leave them QUEUED.
            var treName = _config["TreName"];
            if (string.IsNullOrWhiteSpace(treName))
            {
                Log.Error("Federated tasks: TreName is not configured, not running any task");
                return;
            }

            var pending = await _client.GetPendingAsync() ?? new List<TesTask>();

            var pendingIds = pending
                .Select(t => Guid.TryParse(t.Id, out var g) ? g.ToString("D") : null)
                .OfType<string>()
                .ToList();

            // Runs of researcher code outlive the poll that starts them. Those that are provably finished are removed
            // first, even when nothing is pending; a run still in use is left alone. A failure here must not stop the
            // poll: the next sweep tries again.
            try
            {
                await _execution.SweepAsync(pendingIds, CancellationToken.None);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Federated tasks: finished code runs could not be removed this poll; they are tried again at the next poll");
            }

            if (pending.Count > 0) await HandlePendingAsync(pending, treName.Trim());

            // After the tasks, so a part that ended in this poll is reported in the same poll.
            await SendPendingCleanupAsync(pendingIds);
        }

        private async Task HandlePendingAsync(List<TesTask> pending, string treName)
        {
            Log.Information("Federated tasks: {Count} pending task(s)", pending.Count);
            var held = 0;
            var heldForEgress = 0;

            foreach (var task in pending)
            {
                // Only QUEUED, RUNNING and CANCELING tasks are handed out. A RUNNING task is either running or waiting
                // for the hospital's output approval; its phase says which.
                if (task.State is not (TesState.QUEUEDEnum or TesState.RUNNINGEnum or TesState.CANCELINGEnum))
                {
                    Log.Warning("Federated tasks: task {TaskId} is pending in unexpected state {State}; skipping it", task.Id, task.State);
                    continue;
                }

                try
                {
                    switch (await ProcessAsync(task, treName))
                    {
                        case Hold.InputChecks: held++; break;
                        case Hold.Egress: heldForEgress++; break;
                    }
                }
                catch (Exception ex)
                {
                    // A task whose save or report failed keeps its phase on the server and is retried on the next poll.
                    Log.Error(ex, "Federated tasks: task {TaskId} could not be completed this poll; it keeps its phase", task.Id);
                }
            }

            // One line per poll, not per task, so a backlog does not flood the log.
            if (held > 0)
                Log.Error("Federated tasks: FederatedTaskSettings:ApprovedImages is not configured or the code-scan rule file is not usable (see the errors above); {Count} task(s) were not checked or run and keep their phase",
                    held);
            if (heldForEgress > 0)
                Log.Error("Federated tasks: FederatedEgressSettings BaseUrl/ClientId/ClientSecret are not configured; {Count} result(s) are held for output approval and not released",
                    heldForEgress);
        }

        /// <summary>
        /// Goes through the clean-up records: for a part that has ended, retries a result deletion that failed (only those:
        /// a result is deletable when its part ended without a release, which the failed item already says; a result waiting
        /// for review or released has no such item) and sends a record Submission hasn't accepted yet. A failure on one
        /// record is logged and tried again at the next poll.
        /// </summary>
        private async Task SendPendingCleanupAsync(IReadOnlyCollection<string> pendingIds)
        {
            List<string> taskIds;
            try
            {
                taskIds = await _cleanup.ListTaskIdsAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error(ex, "Federated tasks: could not list the clean-up records; they are tried again at the next poll");
                return;
            }

            foreach (var taskId in taskIds)
            {
                try
                {
                    var record = await _cleanup.GetAsync(taskId, CancellationToken.None);
                    if (record == null) continue;
                    if (!record.Ended)
                    {
                        // Not pending yet not ended here: maybe Submission recorded the final report and its answer was
                        // lost. Its state there says how the part ended.
                        if (pendingIds.Contains(taskId) || !await EndFromStateAsync(taskId)) continue;
                        record = await _cleanup.GetAsync(taskId, CancellationToken.None);
                        if (record is not { Ended: true }) continue;
                    }

                    var failed = record.Items.FirstOrDefault(i =>
                        i.Item == FederatedCleanupItem.Result && i.Action == FederatedCleanupItem.Failed);
                    if (failed != null && await RetryResultDeletionAsync(taskId, failed))
                        record = await _cleanup.GetAsync(taskId, CancellationToken.None) ?? record;

                    if (record.Reported) continue;

                    var outcome = await _client.ReportCleanupAsync(taskId, record.Items);
                    if (!outcome.Accepted)
                    {
                        Log.Warning("Federated tasks: Submission did not accept the clean-up report for task {TaskId} (status {Status}, {ErrorCode}); it is sent again at the next poll",
                            taskId, outcome.StatusCode, outcome.ErrorCode);
                        continue;
                    }

                    record.Reported = true;
                    await _cleanup.SaveAsync(taskId, record, CancellationToken.None);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Error(ex, "Federated tasks: the clean-up of task {TaskId} could not be reported this poll; it is tried again at the next poll", taskId);
                }
            }
        }

        /// <summary>
        /// Ends the part from its TES state at Submission when that is final: a released result (COMPLETE) is kept, any
        /// other end deletes it. False when the part isn't final there, or Submission doesn't know it.
        /// </summary>
        private async Task<bool> EndFromStateAsync(string taskId)
        {
            var state = await _client.GetStateAsync(taskId);
            if (state is not (TesState.COMPLETEEnum or TesState.CANCELEDEnum or TesState.EXECUTORERROREnum or TesState.SYSTEMERROREnum))
            {
                return false;
            }

            Log.Information("Federated tasks: task {TaskId} ended at Submission ({State}) without its answer reaching this Agent; its clean-up is finished now",
                taskId, state);
            if (state != TesState.COMPLETEEnum)
            {
                await EndWithoutReleaseAsync(taskId);
                return true;
            }

            var kept = await _outputs.TryGetAsync(taskId, CancellationToken.None) is { } bytes
                ? CleanupRecords.Item(FederatedCleanupItem.Result, FederatedCleanupItem.Kept, FederatedResultDocumentJson.Sha256Hex(bytes),
                    _clock.GetUtcNow().UtcDateTime)
                : null;
            await _cleanup.RecordAsync(taskId, kept, ended: true, CancellationToken.None);
            return true;
        }

        /// <summary>Deletes a result whose earlier deletion failed; true when it now succeeded (and was recorded).</summary>
        private async Task<bool> RetryResultDeletionAsync(string taskId, FederatedCleanupItem failed)
        {
            try
            {
                await _outputs.DeleteAsync(taskId, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning(ex, "Federated tasks: could not delete the result of task {TaskId} again; it is tried at the next poll", taskId);
                return false;
            }

            await _cleanup.RecordAsync(taskId, CleanupRecords.Item(FederatedCleanupItem.Result, FederatedCleanupItem.Deleted,
                failed.Sha256!, _clock.GetUtcNow().UtcDateTime), ended: true, CancellationToken.None);
            return true;
        }

        /// <summary>Why a task was left without a report because the site has not configured something.</summary>
        private enum Hold
        {
            None,
            InputChecks,
            Egress
        }

        /// <summary>
        /// Compute, save, submit for output approval, then release, reject or verify one task. Returns which
        /// unconfigured setting held it, so the caller can log that once per poll. Throws on storage, approval or
        /// report transport failure.
        /// </summary>
        private async Task<Hold> ProcessAsync(TesTask task, string treName)
        {
            var taskId = task.Id ?? string.Empty;

            // The id becomes an object key; only a GUID is accepted, and it is stored in its canonical form.
            if (!Guid.TryParse(taskId, out var guid))
            {
                await ReportErrorAsync(Error(taskId, FederatedTaskErrorCodes.InvalidTask, "the task id is not a valid GUID"), null);
                return Hold.None;
            }
            var storeKey = guid.ToString("D");

            if (task.State == TesState.CANCELINGEnum || FederatedTaskPhases.PhaseOf(task) == FederatedTaskPhase.Canceling)
            {
                await CancelAsync(taskId, storeKey);
                return Hold.None;
            }

            // Every poll that acts on a task reads it and checks the orchestrator's signature first: before running it,
            // registering its result for review or acting on a decision. Only cancelling (above) is exempt, so clean-up is
            // never blocked. A task for another TRE is not touched. A task that can't be read, or whose signature fails, is
            // refused: its signature can't be trusted, so nothing it carries is acted on.
            var prepared = Prepare(task, taskId, treName);
            if (prepared.Skip) return Hold.None;
            var refusal = prepared.ErrorReport;
            if (refusal == null && SignatureProblem(task, prepared.Spec!, treName) is { } problem)
            {
                Log.Error("Federated tasks: task {TaskId} refused: {Problem}; it is not run and nothing is released", taskId, problem);
                refusal = Error(taskId, FederatedTaskErrorCodes.InvalidSignature, "the task's signature is missing or does not match; it did not run");
            }
            if (refusal != null)
            {
                if (await _approval.GetAsync(storeKey, CancellationToken.None) is { IsPending: true })
                    await WithdrawPendingReviewAsync(storeKey, SignatureFailedReason);
                // Cleaned up as any other end, once the refusal is accepted: the run (if one was started) is stopped and
                // removed, and a saved result is deleted.
                if (await ReportErrorAsync(refusal, null))
                {
                    await _execution.RemoveRunAsync(storeKey, CancellationToken.None);
                    await _outputs.DeleteAsync(storeKey, CancellationToken.None);
                }
                return Hold.None;
            }

            // The rules the task's code was scanned with, for every final report. This poll's checks set them;
            // otherwise they are read from the store once, when a report needs them. A store error throws.
            ScanRecord? scan = null;
            var scanKnown = false;
            async Task<ScanRecord?> ScanRecordAsync()
            {
                if (!scanKnown)
                {
                    scan = await _outputs.GetScanRecordAsync(storeKey, CancellationToken.None);
                    scanKnown = true;
                }
                return scan;
            }

            // The review is read before the result: once a result has been reviewed, it is never computed again.
            var review = await _approval.GetAsync(storeKey, CancellationToken.None);

            // A file saved by an earlier poll is used as it is; the result is never computed twice.
            var bytes = await _outputs.TryGetAsync(storeKey, CancellationToken.None);

            if (bytes == null && review != null)
            {
                if (review.IsPending)
                {
                    Log.Error("Federated tasks: the saved result of task {TaskId} (reviewed sha256 {Reviewed}) is missing; not releasing it",
                        taskId, review.ResultSha256);
                    await WithdrawPendingReviewAsync(storeKey, ResultChangedReason);
                    await ReportErrorAsync(ResultChanged(taskId), await ScanRecordAsync());
                    return Hold.None;
                }

                await ActOnDecidedAsync(taskId, storeKey, review, null, await ScanRecordAsync());
                return Hold.None;
            }

            var waiting = FederatedTaskPhases.PhaseOf(task) == FederatedTaskPhase.WaitingForOutputApproval;
            if (bytes == null && waiting)
            {
                Log.Warning("Federated tasks: task {TaskId} is waiting for output approval, but the TRE has no saved result and no review for it; skipping it",
                    taskId);
                return Hold.None;
            }

            if (bytes == null)
            {
                // A run of researcher code started by an earlier poll passed the input checks and was marked running
                // then; it is only checked now. Without a run, the task is checked and started.
                string? fileKey = null;
                bool hasRun;
                try
                {
                    hasRun = await _execution.HasRunAsync(storeKey, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    await RetryOrReportDockerFaultAsync(taskId, storeKey, ex, ScanRecordAsync);
                    return Hold.None;
                }

                if (!hasRun)
                {
                    // The hospital's input checks run before the task is marked running and before any data is read.
                    // A task that fails one is rejected; one the TRE cannot judge now keeps its phase.
                    InputCheckOutcome checkOutcome;
                    try
                    {
                        checkOutcome = await _checks.RunAsync(task, prepared.Spec!, CancellationToken.None);
                    }
                    catch (InputCheckStoreException ex)
                    {
                        // The scan ran before the dataset store failed: its rules are kept for the give-up report.
                        scan = ex.Scan;
                        scanKnown = true;
                        await _outputs.SaveScanRecordAsync(storeKey, scan, CancellationToken.None);
                        await RetryOrGiveUpAsync(task, taskId, ex.InnerException!, "listed", ScanRecordAsync);
                        return Hold.None;
                    }
                    catch (Exception ex)
                    {
                        await RetryOrGiveUpAsync(task, taskId, ex, "listed", ScanRecordAsync);
                        return Hold.None;
                    }

                    if (checkOutcome.Kind == InputCheckKind.Held) return Hold.InputChecks;

                    // The rules the scan used are saved before any report, so a later poll reports the same ones even
                    // if the hospital's rule file has changed by then. A task refused before the scan has none.
                    scan = checkOutcome is { ScanRulesVersion: { } version, ScanRulesSha256: { } rulesSha }
                        ? new ScanRecord(version, rulesSha)
                        : null;
                    scanKnown = true;
                    if (scan != null) await _outputs.SaveScanRecordAsync(storeKey, scan, CancellationToken.None);

                    if (checkOutcome.Kind == InputCheckKind.Rejected)
                    {
                        await ReportErrorAsync(Error(taskId, checkOutcome.ErrorCode!, checkOutcome.ErrorMessage), scan);
                        return Hold.None;
                    }

                    fileKey = checkOutcome.FileKey!;

                    // At the TRE's limit of runs at the same time, the task is not started and keeps its phase. This
                    // comes before the running report, so a QUEUED task stays QUEUED while it waits.
                    bool canStart;
                    try
                    {
                        canStart = await _execution.CanStartAsync(prepared.Spec!, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        await RetryOrReportDockerFaultAsync(taskId, storeKey, ex, ScanRecordAsync);
                        return Hold.None;
                    }

                    if (!canStart)
                    {
                        Log.Information("Federated tasks: task {TaskId} is not started this poll; the TRE is at its limit of runs at the same time",
                            taskId);
                        return Hold.None;
                    }

                    // A QUEUED task is marked running before its data is read. A RUNNING one was marked by an earlier
                    // poll and is resumed. A transport failure here throws and leaves the task for the next poll.
                    if (task.State == TesState.QUEUEDEnum && !await ReportRunningAsync(taskId))
                        return Hold.None;

                    // A RUNNING task with no run and no saved result lost its run (the Agent lost it, or the start
                    // failed). It is started again, which runs the code again, so say so.
                    if (task.State == TesState.RUNNINGEnum)
                        Log.Warning("Federated tasks: task {TaskId} is running but has no run at this TRE; starting it again", taskId);
                }

                // The task is running now. If the bucket fails during the read, it stays running and is resumed at the
                // next poll, under the same time limit as a failed listing. If Docker has a fault that may pass by itself
                // (see DockerCodeRunner.IsTransient), it is resumed too, for DatasetUnreachableGiveUpMinutes from the
                // first such fault; a finished run is kept meanwhile, so its result is collected once Docker is back. Any
                // other fault cannot be fixed by waiting, so it is reported at once. Once a report is settled, the task's
                // run (if any) is removed: it is removed after every run, whatever the outcome.
                ExecutionResult executed;
                try
                {
                    executed = await _execution.RunAsync(task, prepared.Spec!, fileKey, CancellationToken.None);
                    _dockerFaults.Clear(taskId);
                }
                catch (DatasetStoreException ex)
                {
                    if (await RetryOrGiveUpAsync(task, taskId, ex, "read", ScanRecordAsync))
                        await _execution.RemoveRunAsync(storeKey, CancellationToken.None);
                    return Hold.None;
                }
                catch (Exception ex)
                {
                    await RetryOrReportDockerFaultAsync(taskId, storeKey, ex, ScanRecordAsync);
                    return Hold.None;
                }

                // A run that has not finished keeps the task's phase; the next poll checks it again.
                if (executed.IsInProgress) return Hold.None;

                if (!executed.IsSuccess)
                {
                    // The run is removed only once the report is settled, so a lost report does not run the code
                    // again: the next poll finds the run and reports its outcome once more.
                    var settled = await ReportErrorAsync(Error(taskId, executed.ErrorCode!, executed.ErrorMessage,
                        executed.DatasetSha256, executed.IsRunFailure), await ScanRecordAsync());
                    if (settled) await _execution.RemoveRunAsync(storeKey, CancellationToken.None);
                    return Hold.None;
                }

                bytes = FederatedResultDocumentJson.SerializeAnalysis(executed.AnalysisDocument!);
                await _outputs.SaveAsync(storeKey, bytes, CancellationToken.None);

                // The saved result means the task is never run again, so its run can go. If the Agent stops before
                // this, the sweep removes the run.
                await _execution.RemoveRunAsync(storeKey, CancellationToken.None);
            }
            else
            {
                // A saved result passed the input checks on an earlier poll, so they don't run again: releasing it is
                // output approval's decision. If the site has since removed the task's image, say so in the log.
                var image = FederatedInputChecks.ImageOf(task);
                if (image != null && _checks.IsConfigured && !_checks.IsImageApproved(image))
                    Log.Warning("Federated tasks: the saved result of task {TaskId} goes on to output approval, although its image {Image} is no longer approved at this TRE; the input checks passed before the result was saved",
                        taskId, image);
            }

            var sha = FederatedResultDocumentJson.Sha256Hex(bytes);
            Log.Information("Federated tasks: saved result for {TaskId} sha256 {Sha}", taskId, sha);

            // A review that is still pending was made for one set of bytes. If the saved file differs, registering or
            // waiting would end in a SHA-256 mismatch at every decision, so the task is failed now.
            if (review is { IsPending: true } && !string.Equals(sha, review.ResultSha256, StringComparison.Ordinal))
            {
                Log.Error("Federated tasks: the saved result of task {TaskId} (sha256 {Saved}) does not match the pending review (sha256 {Reviewed}); not registering or waiting",
                    taskId, sha, review.ResultSha256);
                await WithdrawPendingReviewAsync(storeKey, ResultChangedReason);
                await ReportErrorAsync(ResultChanged(taskId), await ScanRecordAsync());
                return Hold.None;
            }

            // The hospital approves each result before it leaves. A result not yet sent for review is registered with
            // the Egress app; a registration that failed part-way (pending record, no registration marker) is sent
            // again. A decided review came from the Egress app, so it needs no marker.
            if (review == null || (review.IsPending && !await _approval.IsRegisteredAsync(storeKey, CancellationToken.None)))
            {
                // A review withdrawn earlier (registration gave up, but reporting the failure did not get through) is
                // never registered again: no decision would be accepted, so the task would wait for good.
                if (review is { IsPending: true } && await _approval.IsWithdrawnAsync(storeKey, CancellationToken.None))
                {
                    Log.Error("Federated tasks: the review of task {TaskId} was withdrawn; reporting the task as failed", taskId);
                    await ReportErrorAsync(InternalError(taskId, null), await ScanRecordAsync());
                    return Hold.None;
                }

                if (!_egress.IsConfigured) return Hold.Egress;
                // The pending record is written before the first attempt, so its time is when the result was first
                // sent for review.
                var firstSentAt = review?.StartTime ?? _clock.GetUtcNow();
                try
                {
                    review = await _approval.RegisterAsync(Registration(task, storeKey, bytes, sha), CancellationToken.None);
                }
                catch (Exception ex)
                {
                    if (!HasWaitedTooLong(firstSentAt, _settings.EgressUnreachableGiveUpMinutes))
                    {
                        Log.Warning(ex, "Federated tasks: the result of task {TaskId} could not be registered with the Egress app; it keeps its phase and is tried again at the next poll",
                            taskId);
                        return Hold.None;
                    }

                    // The Egress app may have saved the request even though the call failed, so it is withdrawn:
                    // no reviewer can decide a task that has already failed.
                    await WithdrawPendingReviewAsync(storeKey,
                        "The result could not be registered for review in time, so the task has failed. It cannot be decided.");
                    await ReportErrorAsync(InternalError(taskId, ex), await ScanRecordAsync());
                    return Hold.None;
                }
            }

            if (review.IsPending)
            {
                if (!waiting) await ReportWaitingAsync(taskId);
                return Hold.None;
            }

            await ActOnDecidedAsync(taskId, storeKey, review, bytes, await ScanRecordAsync());
            return Hold.None;
        }

        public async Task ActOnDecision(string taskId)
        {
            if (!_client.IsConfigured || !Guid.TryParse(taskId, out var guid))
            {
                Log.Warning("Federated tasks: cannot act on the decision for task {TaskId} now; the next poll does", taskId);
                return;
            }

            var storeKey = guid.ToString("D");
            var review = await _approval.GetAsync(storeKey, CancellationToken.None);
            if (review == null || review.IsPending)
            {
                Log.Warning("Federated tasks: task {TaskId} has no recorded decision; nothing to act on", taskId);
                return;
            }

            var bytes = await _outputs.TryGetAsync(storeKey, CancellationToken.None);
            var scan = await _outputs.GetScanRecordAsync(storeKey, CancellationToken.None);
            await ActOnDecidedAsync(storeKey, storeKey, review, bytes, scan);
        }

        /// <summary>
        /// Rejects or releases a decided task. Only the exact bytes the reviewer approved may leave; a rejection
        /// stands even when the file is gone. Shared by the poll and <see cref="ActOnDecision"/>.
        /// </summary>
        private async Task ActOnDecidedAsync(string taskId, string storeKey, OutputReview review, byte[]? bytes, ScanRecord? scan)
        {
            if (review.IsRejected)
            {
                await ReportErrorAsync(Rejection(taskId, review), scan);
                return;
            }

            if (bytes == null)
            {
                Log.Error("Federated tasks: the saved result of task {TaskId} (reviewed sha256 {Reviewed}) is missing; not releasing it",
                    taskId, review.ResultSha256);
                await ReportErrorAsync(ResultChanged(taskId), scan);
                return;
            }

            var sha = FederatedResultDocumentJson.Sha256Hex(bytes);
            if (!string.Equals(sha, review.ResultSha256, StringComparison.Ordinal))
            {
                Log.Error("Federated tasks: the saved result of task {TaskId} (sha256 {Saved}) does not match the reviewed result (sha256 {Reviewed}); not releasing it",
                    taskId, sha, review.ResultSha256);
                await ReportErrorAsync(ResultChanged(taskId), scan);
                return;
            }

            // Only the aggregator can read what leaves: the approved bytes encrypted to its key, with the approved hash. Without
            // the key this throws and nothing is sent; the decision stays recorded and the release is tried again.
            var encrypted = await _cipher.EncryptAsync(bytes, CancellationToken.None);

            // The hospital signs what leaves, with the key it logs in with: Submission refuses an unsigned release, and anyone
            // can later check the stored ciphertext against this signature. Without a key nothing is sent; tried again later.
            var datasetSha = DatasetShaFrom(bytes);
            var signature = _signer.Sign(ReleaseStatement.Claims(taskId, _config["TreName"] ?? string.Empty,
                FederatedResultDocumentJson.Sha256Hex(encrypted), sha, datasetSha, _clock.GetUtcNow().ToUnixTimeSeconds()));
            if (signature == null)
            {
                Log.Error("Federated tasks: the result of task {TaskId} is approved but not released: the Agent has no key to sign it (SubmissionKeyCloakSettings PrivateKeyPath and KeyId)", taskId);
                return;
            }

            var outcome = await _client.ReportAsync(
                WithScan(new FederatedTaskResultReport
                {
                    TaskId = taskId, State = TesState.COMPLETEEnum, ResultSha256 = sha, DatasetSha256 = datasetSha, Signature = signature
                }, scan), encrypted);
            await HandleOutcomeAsync(taskId, storeKey, sha, bytes, outcome, scan);
        }

        private const string CanceledReason = "The task was cancelled, so it cannot be decided.";

        /// <summary>
        /// The orchestrator cancelled the task: its run is stopped first, since a cancelled study version stops blocking
        /// a new one at once. Then no decision is accepted any more, the result is removed from the TRE, and the cancel
        /// is confirmed. Each part is safe to repeat, so a failure is retried at the next poll.
        /// </summary>
        private async Task CancelAsync(string taskId, string storeKey)
        {
            // The run of the task's code is stopped and removed first, so it stops even when Egress is unreachable
            // below; a Docker error is thrown like a store error below.
            await _execution.RemoveRunAsync(storeKey, CancellationToken.None);

            var review = await _approval.GetAsync(storeKey, CancellationToken.None);
            // No decision is accepted from here on, and the Egress request must close before the cancel is confirmed.
            if (review is { IsPending: true })
                await _approval.WithdrawAndCloseAsync(storeKey, CanceledReason, CancellationToken.None);

            // A store error is thrown: the task keeps its phase and the cancel is tried again at the next poll.
            var saved = await _outputs.TryGetAsync(storeKey, CancellationToken.None);
            await _outputs.DeleteAsync(storeKey, CancellationToken.None);
            if (saved != null)
                await _cleanup.RecordAsync(storeKey, CleanupRecords.Item(FederatedCleanupItem.Result, FederatedCleanupItem.Deleted,
                    FederatedResultDocumentJson.Sha256Hex(saved), _clock.GetUtcNow().UtcDateTime), ended: false, CancellationToken.None);

            var outcome = await _client.ReportProgressAsync(taskId, FederatedTaskPhase.Canceled);
            if (outcome.Accepted)
                await _cleanup.RecordAsync(storeKey, null, ended: true, CancellationToken.None);
            if (outcome.Accepted)
                Log.Information("Federated tasks: task {TaskId} cancelled; its review is closed and its result removed from the TRE", taskId);
            else
                Log.Warning("Federated tasks: Submission did not accept the cancel confirmation for task {TaskId} (status {Status}, {ErrorCode}); it is tried again at the next poll",
                    taskId, outcome.StatusCode, outcome.ErrorCode);
        }

        /// <summary>What the reviewer sees in the Egress app: the study, the image and command, the researcher's code and the result itself.</summary>
        private EgressRegistration Registration(TesTask task, string storeKey, byte[] bytes, string sha)
        {
            var executor = task.Executors?.FirstOrDefault();
            var command = string.Join(' ', executor?.Command ?? []);
            var parsed = FederatedTesProfile.Parse(task);
            // A saved result passed the profile when it was computed; fall back to the raw tag only in defence.
            var studyId = parsed.IsSuccess
                ? parsed.Spec!.StudyId
                : task.Tags?.GetValueOrDefault(FederatedTesProfile.StudyIdTag) ?? string.Empty;
            // The reviewer also sees which code produced the result. The parsed hash, checked against the code, is
            // used, never the raw tag.
            var codeSha = parsed.IsSuccess ? $" code sha256 {parsed.Spec!.CodeSha256}" : string.Empty;
            // The researcher's code itself, under the command, so the reviewer reads what ran, aggregate() included (the Egress
            // page shows aggregate() on its own too).
            var source = task.Inputs?.FirstOrDefault(i => i.Path == FederatedTesProfile.CodePath)?.Content;
            var code = $"{executor?.Image} {command}".Trim() + (string.IsNullOrEmpty(source) ? "" : $"\n\n{source}");
            // Informational, from the orchestrator: a missing or unreadable count is left out, and the review still registers.
            int? hospitals = task.Tags?.GetValueOrDefault(FederatedTesProfile.HospitalsTag) is { } tag
                && int.TryParse(tag, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var count)
                && count > 0 ? count : null;
            return new EgressRegistration(
                storeKey,
                $"Federated task {storeKey}: {command}{codeSha}",
                studyId,
                code,
                System.Text.Encoding.UTF8.GetString(bytes),
                sha,
                _settings.OutputBucket,
                hospitals,
                // Informational, from the orchestrator: read through the profile (any case of the tag), never refused.
                parsed.IsSuccess ? parsed.Spec!.RequestedBy : null,
                parsed.IsSuccess ? parsed.Spec!.PermitId : null);
        }

        /// <summary>Tells Submission the result is waiting for output approval; logs when it is not accepted.</summary>
        private async Task ReportWaitingAsync(string taskId)
        {
            var outcome = await _client.ReportProgressAsync(taskId, FederatedTaskPhase.WaitingForOutputApproval);
            if (IsCanceling(outcome))
                Log.Information("Federated tasks: task {TaskId} was cancelled while it ran; the next poll closes its review and removes its result", taskId);
            else if (!outcome.Accepted)
                Log.Warning("Federated tasks: Submission did not accept the waiting-for-output-approval report for task {TaskId} (status {Status}, {ErrorCode}); it is sent again at the next poll",
                    taskId, outcome.StatusCode, outcome.ErrorCode);
        }

        /// <summary>The reviewer rejected the result: CANCELED at output approval, with the reviewer's reason.</summary>
        private static FederatedTaskResultReport Rejection(string taskId, OutputReview review)
        {
            Log.Information("Federated tasks: the result of task {TaskId} was rejected by output reviewer {Reviewer}", taskId, review.Agent);
            var reason = string.IsNullOrWhiteSpace(review.Description) ? "the output reviewer rejected the result" : review.Description;
            return new FederatedTaskResultReport
            {
                TaskId = taskId,
                State = TesState.CANCELEDEnum,
                RejectedAt = FederatedRejectedAt.OutputApproval,
                ErrorCode = FederatedTaskErrorCodes.RejectedByReviewer,
                ErrorMessage = FederatedResultLimits.TruncateErrorMessage(CleanControlChars(reason))
            };
        }

        /// <summary>
        /// The task fails before its reviewer decided: no decision is accepted from now on, and the Egress app is asked
        /// to take the request out of the reviewers' queue.
        /// </summary>
        private Task WithdrawPendingReviewAsync(string storeKey, string reason) =>
            _approval.WithdrawAsync(storeKey, reason, CancellationToken.None);

        private const string SignatureFailedReason =
            "The task from the orchestrator can't be read, or its signature is missing or does not match, so its result is not released. It cannot be decided.";

        /// <summary>Null when the task, read for this TRE, carries the orchestrator's valid signature; otherwise why not, for the log.</summary>
        private string? SignatureProblem(TesTask task, FederatedTaskSpec spec, string treName) =>
            _trustedKeys.Keys.Count == 0
                ? "this Agent trusts no signing key (TaskSigning:TrustedKeys)"
                : TaskSignature.Verify(task, spec, treName, _trustedKeys.Keys, _clock.GetUtcNow());

        private const string ResultChangedReason =
            "The result changed before it was reviewed, so the task has failed. It cannot be decided.";

        /// <summary>The saved result is missing or differs from the one the reviewer saw; it is never released.</summary>
        private static FederatedTaskResultReport ResultChanged(string taskId)
        {
            // The caller logs what changed, with the SHA-256 values.
            return new FederatedTaskResultReport
            {
                TaskId = taskId,
                State = TesState.SYSTEMERROREnum,
                ErrorCode = FederatedTaskErrorCodes.ResultChangedAfterReview,
                ErrorMessage = "the saved result no longer matches the reviewed result"
            };
        }

        /// <summary>
        /// Reports an error state (no file) and logs when Submission does not accept it. Returns true when the task is
        /// settled: the report was accepted, the task was already final, or it is being cancelled. Otherwise the task
        /// keeps its phase and the report is sent again at the next poll. <paramref name="scan"/>: the rules the task's code
        /// was scanned with, or null when it was not scanned.
        /// </summary>
        private async Task<bool> ReportErrorAsync(FederatedTaskResultReport report, ScanRecord? scan)
        {
            var outcome = await _client.ReportAsync(WithScan(report, scan), null);
            if (IsCanceling(outcome))
            {
                Log.Information("Federated tasks: task {TaskId} is being cancelled; the error report was not recorded", report.TaskId);
                return true;
            }

            if (IsAlreadyFinal(outcome))
            {
                Log.Warning("Federated tasks: task {TaskId} was already reported to Submission; the error report was not recorded", report.TaskId);
                // It may have been released: the result is never deleted on this answer, the part is only marked ended.
                if (Guid.TryParse(report.TaskId, out var final))
                    await _cleanup.RecordAsync(final.ToString("D"), null, ended: true, CancellationToken.None);
                return true;
            }

            if (!outcome.Accepted)
            {
                Log.Warning("Federated tasks: Submission did not accept the error report for task {TaskId} (status {Status}, {ErrorCode}); it keeps its phase",
                    report.TaskId, outcome.StatusCode, outcome.ErrorCode);
                return false;
            }

            await EndWithoutReleaseAsync(report.TaskId);
            return true;
        }

        private readonly ICleanupRecordStore _cleanup;
        private readonly IResultCipher _cipher;
        private readonly ReleaseSigner _signer;

        /// <summary>
        /// The part ended without a release (its final report is settled): its result, if one was saved, never left the
        /// hospital, so it is deleted (or recorded as failed, for the clean-up retry); the record is marked ended. The run,
        /// and with it the dataset copy, is removed by the caller and recorded by the execution.
        /// </summary>
        private async Task EndWithoutReleaseAsync(string taskId)
        {
            if (!Guid.TryParse(taskId, out var guid)) return;
            var storeKey = guid.ToString("D");
            FederatedCleanupItem? item = null;
            try
            {
                if (await _outputs.TryGetAsync(storeKey, CancellationToken.None) is { } bytes)
                {
                    var sha = FederatedResultDocumentJson.Sha256Hex(bytes);
                    try
                    {
                        await _outputs.DeleteAsync(storeKey, CancellationToken.None);
                        item = CleanupRecords.Item(FederatedCleanupItem.Result, FederatedCleanupItem.Deleted, sha, _clock.GetUtcNow().UtcDateTime);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Warning(ex, "Federated tasks: could not delete the result of task {TaskId}; it is tried again", storeKey);
                        item = CleanupRecords.Item(FederatedCleanupItem.Result, FederatedCleanupItem.Failed, sha, _clock.GetUtcNow().UtcDateTime,
                            CleanupRecords.StorageReason);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error(ex, "Federated tasks: could not read the saved result of task {TaskId} to delete it", storeKey);
            }

            await _cleanup.RecordAsync(storeKey, item, ended: true, CancellationToken.None);
        }

        /// <summary>Sets the rules the task's code was scanned with on a final report.</summary>
        private static FederatedTaskResultReport WithScan(FederatedTaskResultReport report, ScanRecord? scan)
        {
            report.ScanRulesVersion = scan?.RulesVersion;
            report.ScanRulesSha256 = scan?.RulesSha256;
            return report;
        }

        private async Task HandleOutcomeAsync(string taskId, string storeKey, string sha, byte[] bytes, FederatedReportOutcome outcome,
            ScanRecord? scan)
        {
            if (outcome.StatusCode == 200 || (outcome.StatusCode == 409 && outcome.ResultSha256 != null))
            {
                await VerifyAndMarkReleasedAsync(taskId, storeKey, sha, outcome);
                return;
            }

            if (outcome.StatusCode == 400 &&
                outcome.ErrorCode is FederatedTaskErrorCodes.InvalidResult or FederatedTaskErrorCodes.ResultTooLarge)
            {
                Log.Warning("Federated tasks: Submission rejected the result for task {TaskId} with {ErrorCode}", taskId, outcome.ErrorCode);
                await ReportErrorAsync(Error(taskId, outcome.ErrorCode!, outcome.ErrorMessage, DatasetShaFrom(bytes)), scan);
                return;
            }

            if (IsCanceling(outcome))
            {
                Log.Information("Federated tasks: task {TaskId} is being cancelled; its result is not released and is removed at the next poll", taskId);
                return;
            }

            if (IsAlreadyFinal(outcome))
            {
                // The task is already terminal on the server (an error state, or a COMPLETE without a stored sha).
                Log.Warning("Federated tasks: task {TaskId} was already reported to Submission and carries no result sha256; nothing more to do", taskId);
                return;
            }

            if (outcome.ErrorCode == FederatedTaskErrorCodes.InvalidSignature)
            {
                // Submission's fixed reason says which check failed (a wrong KeyId, a removed key, another TreName…).
                Log.Error("Federated tasks: Submission refused the signature on the release of task {TaskId}: {Reason}. Check SubmissionKeyCloakSettings KeyId and PrivateKeyPath, TreName, and that the key is registered; it is tried again at the next poll",
                    taskId, outcome.ErrorMessage);
                return;
            }

            Log.Warning("Federated tasks: Submission did not accept the result for task {TaskId} (status {Status}, {ErrorCode}: {ErrorMessage}); it keeps its phase",
                taskId, outcome.StatusCode, outcome.ErrorCode, outcome.ErrorMessage);
        }

        private async Task VerifyAndMarkReleasedAsync(string taskId, string storeKey, string sha, FederatedReportOutcome outcome)
        {
            // Released: the result is kept, as the hospital's record of what left.
            await _cleanup.RecordAsync(storeKey, CleanupRecords.Item(FederatedCleanupItem.Result, FederatedCleanupItem.Kept, sha,
                _clock.GetUtcNow().UtcDateTime), ended: true, CancellationToken.None);

            if (outcome.ResultKey == null || outcome.ResultSha256 == null)
            {
                Log.Warning("Federated tasks: Submission's answer for task {TaskId} had no result key or sha256; the TRE copy is not tagged", taskId);
                return;
            }

            if (outcome.ResultSha256 != sha)
            {
                Log.Error("Federated tasks: released sha256 mismatch for task {TaskId}: saved {Saved}, Submission stored {Released}",
                    taskId, sha, outcome.ResultSha256);
                return;
            }

            try
            {
                await _outputs.MarkReleasedAsync(storeKey, outcome.ResultKey, sha, CancellationToken.None);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Federated tasks: result for task {TaskId} was released but could not be marked in the TRE bucket", taskId);
            }
        }

        private static readonly System.Text.RegularExpressions.Regex Sha256Hex =
            new(@"^[0-9a-f]{64}\z",System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>Best effort: the dataset hash recorded in the saved result document, or null.</summary>
        private static string? DatasetShaFrom(byte[] bytes)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(bytes);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("datasetSha256", out var p) &&
                    p.ValueKind == System.Text.Json.JsonValueKind.String &&
                    p.GetString() is { } s && Sha256Hex.IsMatch(s))
                    return s;
            }
            catch (System.Text.Json.JsonException)
            {
            }

            return null;
        }

        private sealed record Prepared(FederatedTaskSpec? Spec, FederatedTaskResultReport? ErrorReport, bool Skip);

        /// <summary>
        /// Parses the task and checks it is addressed to this TRE. Returns the spec, an error report, or Skip when
        /// the task must be left alone without a report.
        /// </summary>
        private static Prepared Prepare(TesTask task, string taskId, string treName)
        {
            // Enqueue refuses tasks outside the profile, so a failure here is defence in depth.
            var parsed = FederatedTesProfile.Parse(task);
            if (!parsed.IsSuccess)
                return new Prepared(null, Error(taskId, parsed.ErrorCode!, parsed.ErrorMessage), false);

            // Tasks are polled per TRE, so a mismatch means this agent's TreName disagrees with the TRE's name
            // in Submission. Don't read data, and don't report: the task stays as it is and runs once config is fixed.
            // A task for several hospitals is not a part of one hospital: it is not run here either.
            var sites = parsed.Spec!.Sites;
            if (sites.Count != 1 || !string.Equals(sites[0], treName, StringComparison.OrdinalIgnoreCase))
            {
                Log.Error("Federated tasks: task {TaskId} is for TRE(s) '{TaskTre}' but this agent's TreName is '{TreName}'; not running it",
                    taskId, string.Join("|", sites), treName);
                return new Prepared(null, null, true);
            }

            return new Prepared(parsed.Spec, null, false);
        }

        /// <summary>
        /// Tells Submission the task is running. Returns false when the task must not run now: Submission says it
        /// is already past that phase or did not accept the report. Throws on transport failure.
        /// </summary>
        private async Task<bool> ReportRunningAsync(string taskId)
        {
            var outcome = await _client.ReportProgressAsync(taskId, FederatedTaskPhase.Running);
            if (outcome.Accepted) return true;

            if (IsCanceling(outcome))
                Log.Information("Federated tasks: task {TaskId} is being cancelled; not running it", taskId);
            else if (IsAlreadyFinal(outcome))
                Log.Warning("Federated tasks: task {TaskId} is already past the running phase on Submission ({ErrorCode}); not running it",
                    taskId, outcome.ErrorCode);
            else
                Log.Warning("Federated tasks: Submission did not accept the running report for task {TaskId} (status {Status}, {ErrorCode}); it will be retried on the next poll",
                    taskId, outcome.StatusCode, outcome.ErrorCode);
            return false;
        }

        /// <summary>
        /// A fault of the task's execution (checking for its run, for room to start one, or running it). One that may pass
        /// by itself (<see cref="DockerCodeRunner.IsTransient"/>) keeps the task's phase for DatasetUnreachableGiveUpMinutes
        /// from the first such fault; any other cannot be fixed by waiting, so it is reported at once. Once the report is
        /// settled, the task's run (if any) is removed.
        /// </summary>
        private async Task RetryOrReportDockerFaultAsync(string taskId, string storeKey, Exception ex,
            Func<Task<ScanRecord?>> scan)
        {
            if (DockerCodeRunner.IsTransient(ex))
            {
                var since = _dockerFaults.FirstSeen(taskId, _clock.GetUtcNow());
                if (!HasWaitedTooLong(since, _settings.DatasetUnreachableGiveUpMinutes))
                {
                    Log.Warning(ex, "Federated tasks: Docker could not be reached for task {TaskId} (since {Since}); it keeps its phase and is tried again at the next poll",
                        taskId, since);
                    return;
                }

                _dockerFaults.Clear(taskId);
            }

            if (await ReportErrorAsync(InternalError(taskId, ex), await scan()))
                await _execution.RemoveRunAsync(storeKey, CancellationToken.None);
        }

        /// <summary>
        /// A dataset store failure is retried at the next poll, but not for ever: a bucket that is wrongly configured
        /// or denied would otherwise leave the task unfinished with nothing the orchestrator can see.
        /// </summary>
        /// <returns>True when the task was given up and the error report is settled; false when it is retried.</returns>
        private async Task<bool> RetryOrGiveUpAsync(TesTask task, string taskId, Exception ex, string action,
            Func<Task<ScanRecord?>> scan)
        {
            if (!HasWaitedTooLong(task))
            {
                Log.Warning(ex, "Federated tasks: the dataset bucket could not be {Action} for task {TaskId}; it keeps its phase and is tried again at the next poll",
                    action, taskId);
                return false;
            }

            return await ReportErrorAsync(InternalError(taskId, ex), await scan());
        }

        /// <summary>
        /// The dataset reader lets store failures propagate; they are reported rather than failing the whole poll.
        /// The exception can name buckets, endpoints or hosts, so it stays in the TRE's own log.
        /// </summary>
        private static FederatedTaskResultReport InternalError(string taskId, Exception? ex)
        {
            if (ex != null) Log.Error(ex, "Federated tasks: task {TaskId} failed unexpectedly", taskId);
            return new FederatedTaskResultReport
            {
                TaskId = taskId,
                State = TesState.SYSTEMERROREnum,
                ErrorCode = FederatedTaskErrorCodes.InternalError,
                ErrorMessage = "an internal error occurred in the TRE; the TRE admin can find the details in the Agent log"
            };
        }

        /// <summary>
        /// True when DatasetUnreachableGiveUpMinutes have passed since the later of enqueue and Agent start. A task
        /// without a creation time cannot be aged, so it is not retried.
        /// </summary>
        private bool HasWaitedTooLong(TesTask task)
        {
            if (task.CreationTime is not { } created) return true;

            // Count from the later of enqueue and Agent start. A task held while ApprovedImages was missing (setting it
            // means a restart), or queued while the Agent was down, gets the full window once this Agent can try it.
            return HasWaitedTooLong(created, _settings.DatasetUnreachableGiveUpMinutes);
        }

        /// <summary>True when the given minutes have passed since the later of <paramref name="start"/> and Agent start.</summary>
        private bool HasWaitedTooLong(DateTimeOffset start, int giveUpMinutes)
        {
            var since = start > _startedAt.Value ? start : _startedAt.Value;
            return _clock.GetUtcNow() - since >= TimeSpan.FromMinutes(giveUpMinutes);
        }

        /// <summary>A 409 that says the task is already final on Submission; task_busy means "send it again".</summary>
        private static bool IsAlreadyFinal(FederatedReportOutcome outcome) =>
            outcome.StatusCode == 409 && outcome.ErrorCode is not (FederatedTaskErrorCodes.TaskBusy or FederatedTaskErrorCodes.TaskCanceling);

        /// <summary>The orchestrator cancelled the task; the next poll cleans it up and confirms.</summary>
        private static bool IsCanceling(FederatedReportOutcome outcome) =>
            outcome.StatusCode == 409 && outcome.ErrorCode == FederatedTaskErrorCodes.TaskCanceling;

        // Task-spec values are echoed into messages; Submission rejects control characters.
        private static string CleanControlChars(string message) =>
            string.Create(message.Length, message, (span, m) =>
            {
                for (var i = 0; i < m.Length; i++) span[i] = char.IsControl(m[i]) ? ' ' : m[i];
            });

        private static FederatedTaskResultReport Error(string taskId, string code, string? message, string? datasetSha256 = null,
            bool runFailure = false)
        {
            Log.Information("Federated tasks: task {TaskId} failed with {ErrorCode}", taskId, code);
            // An input-check failure is a rejection (CANCELED), not an execution failure. A failed run of researcher
            // code is always an execution failure, even when its code is also an input-check code. An internal error
            // is the TRE's own fault (SYSTEM_ERROR), such as a code scan that could not run.
            var rejected = !runFailure && FederatedTaskErrorCodes.InputCheckCodes.Contains(code);
            return new FederatedTaskResultReport
            {
                TaskId = taskId,
                State = rejected ? TesState.CANCELEDEnum
                    : code == FederatedTaskErrorCodes.InternalError ? TesState.SYSTEMERROREnum
                    : TesState.EXECUTORERROREnum,
                RejectedAt = rejected ? FederatedRejectedAt.InputChecks : null,
                ErrorCode = code,
                ErrorMessage = message == null ? null : FederatedResultLimits.TruncateErrorMessage(CleanControlChars(message)),
                DatasetSha256 = datasetSha256
            };
        }
    }
}
