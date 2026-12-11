using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Serilog;
using Submission.Api.Models;
using System.Text.RegularExpressions;
using Submission.Api.Attributes;
using Submission.Api.Repositories.DbContexts;
using Submission.Api.Services;
using Swashbuckle.AspNetCore.Annotations;

namespace Submission.Api.Controllers
{
    /// <summary>
    /// Orchestrator API for GA4GH TES tasks in the federated profile: queue a task for a TRE, let the
    /// TRE Agent poll for and report on its tasks, and read a task back.
    /// </summary>
    [ApiExplorerSettings(GroupName = "v1")]
    [Route("api/[controller]")]
    [ApiController]
    public class FederatedTaskController : Controller
    {
        /// <summary>Attempts at one report when other reports for the same task keep winning the race.</summary>
        private const int MaxReportAttempts = 3;
        private const int MaxScanRulesVersionLength = 64;



        private static readonly Regex Sha256Hex = new(@"^[0-9a-f]{64}\z", RegexOptions.Compiled);

        private readonly ApplicationDbContext _DbContext;

        private readonly IFederatedResultStore _resultStore;

        private readonly FederatedTaskSettings _settings;

        private readonly IFederatedTaskDispatch _dispatch;

        private readonly IDaamsPermits _permits;

        private readonly Services.TaskSigning.ITaskSigner _signer;

        public FederatedTaskController(ApplicationDbContext db, IFederatedResultStore resultStore, FederatedTaskSettings settings,
            IFederatedTaskDispatch dispatch, IDaamsPermits permits, Services.TaskSigning.ITaskSigner signer)
        {
            _signer = signer;
            _permits = permits;
            _DbContext = db;
            _resultStore = resultStore;
            _settings = settings;
            _dispatch = dispatch;
        }

        [Authorize(Roles = "orchestrator-admin")]
        [HttpPost]
        [Route("Enqueue")]
        [ValidateModelState]
        [SwaggerOperation("Enqueue")]
        [SwaggerResponse(statusCode: 200, type: typeof(TesCreateTaskResponse), description: "")]
        [SwaggerResponse(statusCode: 400, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 409, type: typeof(FederatedApiError), description: "")]
        public virtual async Task<IActionResult> Enqueue([FromBody] TesTask task, CancellationToken cancellationToken = default)
        {
            return await new FederatedStudyIntake(_DbContext, _settings, _dispatch, _permits, _signer).SubmitAsync(task, User, HttpContext, cancellationToken);
        }

        [Authorize(Roles = "tre-admin")]
        [HttpGet]
        [Route("GetPendingTasksForTre")]
        [ValidateModelState]
        [SwaggerOperation("GetPendingTasksForTre")]
        [SwaggerResponse(statusCode: 200, type: typeof(List<TesTask>), description: "")]
        [SwaggerResponse(statusCode: 403, description: "The caller is not a TRE Agent service account")]
        public virtual async Task<IActionResult> GetPendingTasksForTre(CancellationToken cancellationToken = default)
        {
            var tre = ControllerHelpers.GetAgentTre(User, _DbContext);
            if (tre == null)
            {
                return Forbid();
            }

            var tasks = await FederatedHospitalTasks.PendingAsync(_DbContext, tre, FederatedHospitalTasks.MaxPendingTasks, cancellationToken);
            return Ok(tasks.Select(x => x.ToTesTask()).ToList());
        }

        [Authorize(Roles = "tre-admin")]
        [HttpPost]
        [Route("ReportResult")]
        [Consumes("multipart/form-data")]
        [RequestSizeLimit(FederatedResultLimits.MaxReportRequestBytes)]
        [RequestFormLimits(MultipartBodyLengthLimit = FederatedResultLimits.MaxReportRequestBytes)]
        [ValidateModelState]
        [SwaggerOperation("ReportResult")]
        [SwaggerResponse(statusCode: 200, type: typeof(FederatedReportResponse), description: "")]
        [SwaggerResponse(statusCode: 400, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 403, description: "The caller is not a TRE Agent service account")]
        [SwaggerResponse(statusCode: 404, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 409, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 503, type: typeof(FederatedApiError), description: "")]
        public virtual async Task<IActionResult> ReportResult([FromForm] FederatedTaskReportForm form, CancellationToken cancellationToken = default)
        {
            // Identity first: a caller that is not a TRE Agent learns nothing about the validation rules.
            var tre = ControllerHelpers.GetAgentTre(User, _DbContext);
            if (tre == null)
            {
                return Forbid();
            }

            var state = ParseWireState(form.State);
            if (state == null)
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask, "State must be COMPLETE, EXECUTOR_ERROR, SYSTEM_ERROR or CANCELED");
            }

            if (state != TesState.CANCELEDEnum && form.RejectedAt is not null)
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask, "RejectedAt is only accepted with state CANCELED");
            }

            if (form.ScanRulesVersion is not null && (form.ScanRulesVersion.Length > MaxScanRulesVersionLength || form.ScanRulesVersion.Any(char.IsControl)))
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask,
                    $"ScanRulesVersion must be at most {MaxScanRulesVersionLength} characters with no control characters");
            }

            if (form.ScanRulesSha256 is not null && !Sha256Hex.IsMatch(form.ScanRulesSha256))
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask, "ScanRulesSha256 must be 64 lowercase hex characters");
            }

            var files = Request.Form.Files;
            FederatedTaskPhase? rejectedPhase = null;

            if (state != TesState.COMPLETEEnum)
            {
                // Without a code the orchestrator cannot tell what failed. Any well-formed code is accepted, not only
                // known ones, so a newer Agent's code is never refused (a refused report leaves the task QUEUED).
                if (form.ErrorCode is null || !FederatedResultLimits.ErrorCodePattern.IsMatch(form.ErrorCode))
                {
                    return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask, "ErrorCode is required and must be 1 to 64 lowercase letters or underscores");
                }

                if (!FederatedResultLimits.IsValidErrorMessage(form.ErrorMessage))
                {
                    return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask, $"ErrorMessage must be at most {FederatedResultLimits.MaxErrorMessageLength} characters with no control characters");
                }

                if (state == TesState.CANCELEDEnum)
                {
                    rejectedPhase = form.RejectedAt switch
                    {
                        FederatedRejectedAt.InputChecks => FederatedTaskPhase.RejectedByInputChecks,
                        FederatedRejectedAt.OutputApproval => FederatedTaskPhase.RejectedAtOutputApproval,
                        _ => null
                    };
                    if (rejectedPhase == null)
                    {
                        return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask,
                            $"RejectedAt must be {FederatedRejectedAt.InputChecks} or {FederatedRejectedAt.OutputApproval} for a CANCELED report");
                    }

                    if (string.IsNullOrWhiteSpace(form.ErrorMessage))
                    {
                        return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask, "ErrorMessage is required for a rejection");
                    }
                }

                if (files.Count > 0)
                {
                    return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask, "a file must not be sent with an error report");
                }

            }
            else if (files.Count != 1 || files[0].Name != FederatedReportFields.ResultFile)
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask,
                    $"a COMPLETE report needs exactly one file part named '{FederatedReportFields.ResultFile}'");
            }

            // On any report: the hash of the dataset the code ran on (not a data value), for the audit. On COMPLETE it can't
            // come from the result, which is encrypted.
            if (form.DatasetSha256 is not null && !Sha256Hex.IsMatch(form.DatasetSha256))
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask, "DatasetSha256 must be 64 lowercase hex characters");
            }

            if (!Guid.TryParse(form.TaskId, out var taskId))
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask, "TaskId must be a GUID");
            }

            // A task that belongs to another TRE is indistinguishable from one that doesn't exist.
            var task = await _DbContext.FederatedTasks
                .Include(x => x.PhaseChanges)
                .Include(x => x.StudyVersion)
                .FirstOrDefaultAsync(x => x.TaskId == taskId && x.TreId == tre.Id, cancellationToken);
            if (task == null)
            {
                return TaskNotFound();
            }

            if (FederatedTaskPhases.IsFinal(task.Phase))
            {
                return AlreadyReported(task);
            }

            // Checked before any file is written: a cancelled task never releases a result, whatever was decided. Past the
            // version's deadline (never later than its permit's end) the sweep cancels every unfinished part, so a release
            // that arrives before the sweep runs is refused the same way and never counts.
            if (task.Phase == FederatedTaskPhase.Canceling
                || (state == TesState.COMPLETEEnum && task.StudyVersion is { } version && DateTime.UtcNow.Ticks >= version.DeadlineAt.Ticks))
            {
                return TaskCanceling();
            }

            Action<FederatedTask> apply;
            var response = new FederatedReportResponse { Result = true };
            if (state == TesState.COMPLETEEnum)
            {
                var file = files[0];
                if (file.Length > FederatedResultLimits.MaxEncryptedResultBytes)
                {
                    return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.ResultTooLarge,
                        $"the result file must be at most {FederatedResultLimits.MaxEncryptedResultBytes} bytes");
                }

                byte[] bytes;
                await using (var stream = file.OpenReadStream())
                {
                    using var buffer = new MemoryStream();
                    await stream.CopyToAsync(buffer, cancellationToken);
                    bytes = buffer.ToArray();
                }

                // Length is checked again on the bytes actually read, not only on the length the client declared.
                if (bytes.Length > FederatedResultLimits.MaxEncryptedResultBytes)
                {
                    return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.ResultTooLarge,
                        $"the result file must be at most {FederatedResultLimits.MaxEncryptedResultBytes} bytes");
                }

                // The file is the result encrypted to the aggregator's key (crypt4gh): Submission can't read it. The hospital
                // declares the plaintext's hash, the one its reviewer approved; the aggregator checks it after decrypting.
                var sha = form.ResultSha256;
                if (sha is null || !FederatedResultDocumentJson.IsSha256Hex(sha))
                {
                    return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidResult,
                        "ResultSha256 must be the SHA-256 (64 lowercase hex) of the result the hospital's reviewer approved");
                }

                // The client's file name is never used: the key is built only from server-known values.
                var ciphertextSha = FederatedResultDocumentJson.Sha256Hex(bytes);

                // The hospital signs what it releases with one of its current keys: a release signed by anyone else (another
                // hospital's key included), or over other hashes than these, is refused and nothing is stored.
                if (form.Signature?.Length > FederatedResultLimits.MaxSignatureLength)
                {
                    return await ReleaseRefusedAsync(task, tre.Name,
                        $"the signature must be at most {FederatedResultLimits.MaxSignatureLength} characters", cancellationToken);
                }

                var expected = ReleaseStatement.Claims(task.TaskId.ToString(), tre.Name, ciphertextSha, form.DatasetSha256, 0);
                expected.Remove("iat");
                var problem = ReleaseStatement.Verify(form.Signature, await CurrentKeysAsync(tre.Name, cancellationToken), expected, out var signatureKid);
                if (problem != null)
                {
                    return await ReleaseRefusedAsync(task, tre.Name, problem, cancellationToken);
                }
                // Named by the stored bytes' own hash: each encryption differs, so a resend racing the first release writes
                // another key and can never overwrite the file the database points to.
                var key = FederatedResultKeys.For(task.TreId, task.TaskId, ciphertextSha);
                try
                {
                    await _resultStore.PutAsync(key, bytes, cancellationToken);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Storing the result of federated task {TaskId} for TRE {TreId} failed", task.TaskId, task.TreId);
                    return Error(StatusCodes.Status503ServiceUnavailable, FederatedTaskErrorCodes.StorageUnavailable,
                        "the result could not be stored, try again later");
                }

                var bucket = _resultStore.Bucket;
                apply = t =>
                {
                    // The hospital's n and dataset hash come from the aggregator, which alone reads the result.
                    t.MoveTo(FederatedTaskPhase.Released, DateTime.UtcNow, FederatedActor.Hospital(t.TreName));
                    t.ResultBucket = bucket;
                    t.ResultKey = key;
                    t.ResultSha256 = sha;
                    t.ResultCiphertextSha256 = ciphertextSha;
                    t.ResultSignature = form.Signature;
                    t.ResultSignatureKid = signatureKid;
                    t.DatasetSha256 = form.DatasetSha256;
                    t.ScanRulesVersion = form.ScanRulesVersion;
                    t.ScanRulesSha256 = form.ScanRulesSha256;
                };
                response.ResultBucket = bucket;
                response.ResultKey = key;
                response.ResultSha256 = sha;
                response.SignatureKid = signatureKid;

                Log.Information("Stored result of federated task {TaskId} for TRE {TreId}: {Bytes} bytes, sha256 {Sha256}",
                    task.TaskId, task.TreId, bytes.Length, sha);
            }
            else
            {
                // ErrorCode was checked above; ErrorMessage was checked for a rejection.
                var errorCode = form.ErrorCode!;
                apply = rejectedPhase is { } rejected
                    ? t =>
                    {
                        t.Reject(rejected, DateTime.UtcNow, errorCode, form.ErrorMessage!, FederatedActor.Hospital(t.TreName));
                        t.DatasetSha256 = form.DatasetSha256;
                        t.ScanRulesVersion = form.ScanRulesVersion;
                        t.ScanRulesSha256 = form.ScanRulesSha256;
                    }
                    : t =>
                    {
                        t.Fail(DateTime.UtcNow, state.Value, errorCode, form.ErrorMessage, FederatedActor.Hospital(t.TreName));
                        t.DatasetSha256 = form.DatasetSha256;
                        t.ScanRulesVersion = form.ScanRulesVersion;
                        t.ScanRulesSha256 = form.ScanRulesSha256;
                    };
            }

            for (var attempt = 0; attempt < MaxReportAttempts; attempt++)
            {
                apply(task);
                try
                {
                    await _DbContext.SaveChangesAsync(cancellationToken);
                    return Ok(response);
                }
                catch (DbUpdateConcurrencyException)
                {
                    // Another report moved the task after it was read here. A file stored above stays as an orphan if
                    // the other report wins: its key is unique to its content, and nothing references it.
                    _DbContext.ChangeTracker.Clear();
                    try
                    {
                        var current = await _DbContext.FederatedTasks
                            .Include(x => x.PhaseChanges)
                            .FirstOrDefaultAsync(x => x.TaskId == taskId && x.TreId == tre.Id, cancellationToken);
                        if (current == null)
                        {
                            return TaskNotFound();
                        }

                        if (FederatedTaskPhases.IsFinal(current.Phase))
                        {
                            return AlreadyReported(current);
                        }

                        if (current.Phase == FederatedTaskPhase.Canceling)
                        {
                            // A file stored above is deleted when the hospital confirms the cancel.
                            return TaskCanceling();
                        }

                        // A progress report moved it (e.g. to running): apply this final report on top of that.
                        task = current;
                    }
                    catch (Exception ex)
                    {
                        // Nothing was recorded, and it is not known whether the task is final: tell the Agent to retry.
                        Log.Warning(ex, "Re-reading federated task {TaskId} after a concurrent report failed", taskId);
                        return Error(StatusCodes.Status503ServiceUnavailable, FederatedTaskErrorCodes.StorageUnavailable,
                            "the report could not be recorded, try again later");
                    }
                }
            }

            return Error(StatusCodes.Status409Conflict, FederatedTaskErrorCodes.TaskBusy,
                "the task is being updated by other reports, try again");
        }

        /// <summary>
        /// A TRE Agent reports what it deleted or kept for one of its ended tasks (its copy of the dataset, the result). The
        /// latest report is kept on the task and shown in GetStudyAudit; each report is also an audit-log entry. A report may
        /// come again with changed items (a failed deletion that later succeeded).
        /// </summary>
        [Authorize(Roles = "tre-admin")]
        [HttpPost]
        [Route("ReportCleanup")]
        [ValidateModelState]
        [SwaggerOperation("ReportCleanup")]
        [SwaggerResponse(statusCode: 200, description: "Recorded")]
        [SwaggerResponse(statusCode: 400, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 403, description: "The caller is not a TRE Agent service account")]
        [SwaggerResponse(statusCode: 404, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 409, type: typeof(FederatedApiError), description: "")]
        public virtual async Task<IActionResult> ReportCleanup([FromBody] FederatedCleanupReport report, CancellationToken cancellationToken = default)
        {
            var tre = ControllerHelpers.GetAgentTre(User, _DbContext);
            if (tre == null)
            {
                return Forbid();
            }

            if (!Guid.TryParse(report.TaskId, out var taskId))
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask, "TaskId must be a GUID");
            }

            if (FederatedCleanupItem.Problem(report.Items) is { } problem)
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask, "cleanup: " + problem);
            }

            // A task that belongs to another TRE is indistinguishable from one that doesn't exist.
            var task = await _DbContext.FederatedTasks.Include(x => x.StudyVersion)
                .FirstOrDefaultAsync(x => x.TaskId == taskId && x.TreId == tre.Id, cancellationToken);
            if (task == null)
            {
                return TaskNotFound();
            }

            if (!FederatedTaskPhases.IsFinal(task.Phase))
            {
                return Error(StatusCodes.Status409Conflict, FederatedTaskErrorCodes.InvalidTransition,
                    "a clean-up can be reported only for a task that has ended");
            }

            var items = report.Items!.Select(i => i!).ToList();
            task.CleanupJson = JsonConvert.SerializeObject(items);
            task.CleanupReportedAt = DateTime.UtcNow;
            FederatedAudit.Add(_DbContext, FiveSafesTes.Core.Models.LogType.FederatedCleanupReported, FederatedActor.Hospital(task.TreName), User, HttpContext,
                // The trail shows this entry: the result's hash is its plaintext's, so it is left out, as in the audit view.
                new
                {
                    versionId = task.StudyVersion?.VersionId, tre = task.TreName, taskId = task.TaskId,
                    items = items.Select(i => i.Item == FederatedCleanupItem.Result
                        ? new FederatedCleanupItem { Item = i.Item, Action = i.Action, At = i.At, Reason = i.Reason }
                        : i)
                });
            await _DbContext.SaveChangesAsync(cancellationToken);
            Log.Information("Federated task {TaskId}: clean-up reported by TRE {Tre}: {Items}", task.TaskId, task.TreName,
                string.Join(", ", items.Select(i => $"{i.Item} {i.Action}")));
            return Ok();
        }

        [Authorize(Roles = "tre-admin")]
        [HttpPost]
        [Route("ReportProgress")]
        [ValidateModelState]
        [SwaggerOperation("ReportProgress")]
        [SwaggerResponse(statusCode: 200, type: typeof(FederatedProgressResponse), description: "")]
        [SwaggerResponse(statusCode: 400, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 403, description: "The caller is not a TRE Agent service account")]
        [SwaggerResponse(statusCode: 404, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 409, type: typeof(FederatedApiError), description: "")]
        public virtual async Task<IActionResult> ReportProgress([FromBody] FederatedTaskProgressReport report, CancellationToken cancellationToken = default)
        {
            var tre = ControllerHelpers.GetAgentTre(User, _DbContext);
            if (tre == null)
            {
                return Forbid();
            }

            if (!FederatedTaskPhases.TryParse(report.Phase, out var phase)
                || phase is not (FederatedTaskPhase.Running or FederatedTaskPhase.WaitingForOutputApproval or FederatedTaskPhase.Canceled))
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask,
                    "Phase must be running, waiting_for_output_approval or canceled");
            }

            if (!Guid.TryParse(report.TaskId, out var taskId))
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask, "TaskId must be a GUID");
            }

            for (var attempt = 0; attempt < MaxReportAttempts; attempt++)
            {
                // A task that belongs to another TRE is indistinguishable from one that doesn't exist.
                var task = await _DbContext.FederatedTasks
                    .Include(x => x.PhaseChanges)
                    .FirstOrDefaultAsync(x => x.TaskId == taskId && x.TreId == tre.Id, cancellationToken);
                if (task == null)
                {
                    return TaskNotFound();
                }

                // The phase graph lets a cancel take a queued task to canceled; the Agent may only confirm a cancel.
                if (phase == FederatedTaskPhase.Canceled && task.Phase == FederatedTaskPhase.Queued)
                {
                    return NotCancelled(task);
                }

                switch (FederatedTaskPhases.Check(task.Phase, phase))
                {
                    case FederatedTaskTransition.Canceling:
                        return TaskCanceling();
                    case FederatedTaskTransition.Invalid:
                        return NotCancelled(task);
                    case FederatedTaskTransition.NoChange:
                        return Ok(new FederatedProgressResponse { Phase = FederatedTaskPhases.ToWire(task.Phase) });
                    case FederatedTaskTransition.Backwards:
                        return Error(StatusCodes.Status409Conflict, FederatedTaskErrorCodes.InvalidTransition,
                            $"task is at phase '{FederatedTaskPhases.ToWire(task.Phase)}' and cannot go back to '{FederatedTaskPhases.ToWire(phase)}'");
                    case FederatedTaskTransition.AlreadyFinal:
                        return AlreadyReported(task);
                }

                if (phase == FederatedTaskPhase.Canceled)
                {
                    // A result stored while the cancel raced a report (or by any earlier attempt) goes before the task
                    // is final; a storage error refuses the confirmation, and the hospital confirms again next poll.
                    try
                    {
                        await _resultStore.DeleteTaskResultsAsync(task.TreId, task.TaskId, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "Deleting stored results of cancelled federated task {TaskId} failed", task.TaskId);
                        return Error(StatusCodes.Status503ServiceUnavailable, FederatedTaskErrorCodes.StorageUnavailable,
                            "the task's stored results could not be deleted, try again later");
                    }
                }

                task.MoveTo(phase, DateTime.UtcNow, FederatedActor.Hospital(task.TreName));
                try
                {
                    await _DbContext.SaveChangesAsync(cancellationToken);
                    return Ok(new FederatedProgressResponse { Phase = FederatedTaskPhases.ToWire(phase) });
                }
                catch (DbUpdateConcurrencyException)
                {
                    // Another report moved the task after it was read here. Drop the stale copy and decide again
                    // against the phase the winner left.
                    _DbContext.ChangeTracker.Clear();
                }
            }

            return Error(StatusCodes.Status409Conflict, FederatedTaskErrorCodes.TaskBusy,
                "the task is being updated by other reports, try again");
        }

        /// <summary>
        /// DAAMS halts a study version through Lake Admin: as its administrator (a name and a reason, both required), or because
        /// the study's permit was revoked. The version stops as a cancel does, recorded as halted_by_administrator or
        /// permit_revoked. Not a TES route: TES cancel takes no body. A submitter halts only its own studies.
        /// </summary>
        [Authorize(Roles = FederatedCallers.AdminRole + "," + FederatedCallers.SubmitterRole)]
        [HttpPost]
        [Route("Halt")]
        [SwaggerOperation("Halt")]
        [SwaggerResponse(statusCode: 200, type: typeof(FederatedStudyVersionView), description: "")]
        [SwaggerResponse(statusCode: 400, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 404, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 409, type: typeof(FederatedApiError), description: "")]
        public virtual async Task<IActionResult> Halt([FromQuery] string id, [FromBody] FederatedHaltRequest? body, CancellationToken cancellationToken = default)
        {
            FederatedStop stop;
            switch (body?.Type)
            {
                case FederatedHaltRequest.TypePermitRevoked:
                    stop = FederatedStop.PermitRevoked();
                    break;
                case FederatedHaltRequest.TypeAdministrator
                    when IsHaltText(body.Administrator, FederatedHaltRequest.MaxAdministratorLength, allowLineBreaks: false)
                         && IsHaltText(body.Reason, FederatedHaltRequest.MaxReasonLength, allowLineBreaks: true):
                    stop = FederatedStop.ByAdministrator(body.Administrator!, body.Reason!);
                    break;
                default:
                    return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask,
                        $"the halt needs type \"{FederatedHaltRequest.TypePermitRevoked}\", or type \"{FederatedHaltRequest.TypeAdministrator}\" with the administrator's name "
                        + $"(1 to {FederatedHaltRequest.MaxAdministratorLength} characters) and the reason (1 to {FederatedHaltRequest.MaxReasonLength}), without control characters");
            }

            // Another submitter's study is not found, as everywhere: the caller can't tell it exists.
            var version = Guid.TryParse(id, out var versionId)
                ? await _DbContext.FederatedStudyVersions.AsNoTracking().FirstOrDefaultAsync(x => x.VersionId == versionId, cancellationToken)
                : null;
            if (version == null || !FederatedCallers.CanSee(version, User))
            {
                return StudyNotFound();
            }

            return await new FederatedStudyCancel(_DbContext).CancelAsync(id, stop, User, HttpContext, cancellationToken, FiveSafesTes.Core.Models.LogType.FederatedStudyHalted);
        }

        /// <summary>
        /// Text for a halt, held to the same characters as permit numbers: not only whitespace, at most <paramref name="max"/>
        /// characters, nothing invisible or broken (line breaks allowed in a reason). A name has no space at either end.
        /// </summary>
        private static bool IsHaltText(string? value, int max, bool allowLineBreaks) =>
            !string.IsNullOrWhiteSpace(value) && value.Length <= max && FederatedText.IsVisible(value, allowLineBreaks)
            && (allowLineBreaks || (!char.IsWhiteSpace(value[0]) && !char.IsWhiteSpace(value[^1])));

        /// <summary>
        /// Cancels a study version. A queued part, which no hospital has picked up, is cancelled at once. A part a hospital
        /// has picked up waits in canceling until that hospital confirms it withdrew the review and removed the result.
        /// </summary>
        [Authorize(Roles = "orchestrator-admin")]
        [HttpPost]
        [Route("Cancel")]
        [ValidateModelState]
        [SwaggerOperation("Cancel")]
        [SwaggerResponse(statusCode: 200, type: typeof(FederatedStudyVersionView), description: "")]
        [SwaggerResponse(statusCode: 404, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 409, type: typeof(FederatedApiError), description: "")]
        public virtual async Task<IActionResult> Cancel([FromQuery] string id, CancellationToken cancellationToken = default)
        {
            return await new FederatedStudyCancel(_DbContext).CancelAsync(id, FederatedStop.ByOrchestrator(),
                User, HttpContext, cancellationToken);
        }

        /// <summary>A version of a study (the latest unless <paramref name="version"/> is given) with each hospital's progress.</summary>
        [Authorize(Roles = FederatedCallers.AdminRole + "," + FederatedCallers.AuditorRole)]
        [HttpGet]
        [Route("GetStudy")]
        [ValidateModelState]
        [SwaggerOperation("GetStudy")]
        [SwaggerResponse(statusCode: 200, type: typeof(FederatedStudyVersionView), description: "")]
        [SwaggerResponse(statusCode: 404, type: typeof(FederatedApiError), description: "")]
        public virtual async Task<IActionResult> GetStudy([FromQuery] string studyId, [FromQuery] int? version = null, CancellationToken cancellationToken = default)
        {
            var versions = await _DbContext.FederatedStudyVersions
                .AsNoTracking()
                .Where(x => x.StudyId == studyId)
                .Select(x => x.Version)
                .OrderBy(x => x)
                .ToArrayAsync(cancellationToken);
            var wanted = version ?? versions.LastOrDefault();
            if (versions.Length == 0 || !versions.Contains(wanted))
            {
                return StudyNotFound();
            }

            var found = await _DbContext.FederatedStudyVersions
                .AsNoTracking()
                .Include(x => x.Parts).ThenInclude(x => x.PhaseChanges)
                .FirstAsync(x => x.StudyId == studyId && x.Version == wanted, cancellationToken);
            var view = FederatedStudyVersions.ToView(found);
            view.Versions = versions;
            return Ok(view);
        }

        /// <summary>One study version by its id, with each hospital's progress.</summary>
        [Authorize(Roles = FederatedCallers.AdminRole + "," + FederatedCallers.AuditorRole)]
        [HttpGet]
        [Route("GetStudyVersion")]
        [ValidateModelState]
        [SwaggerOperation("GetStudyVersion")]
        [SwaggerResponse(statusCode: 200, type: typeof(FederatedStudyVersionView), description: "")]
        [SwaggerResponse(statusCode: 404, type: typeof(FederatedApiError), description: "")]
        public virtual async Task<IActionResult> GetStudyVersion([FromQuery] string id, CancellationToken cancellationToken = default)
        {
            if (!Guid.TryParse(id, out var versionId))
            {
                return StudyNotFound();
            }

            var found = await _DbContext.FederatedStudyVersions
                .AsNoTracking()
                .Include(x => x.Parts).ThenInclude(x => x.PhaseChanges)
                .FirstOrDefaultAsync(x => x.VersionId == versionId, cancellationToken);
            return found == null ? StudyNotFound() : Ok(FederatedStudyVersions.ToView(found));
        }

        /// <summary>
        /// The pooled result of a study version, after its SHA-256 is checked against the one recorded when it was stored.
        /// Only ever the pooled file (studies/…): a hospital's own result is never served from here.
        /// </summary>
        [Authorize(Roles = FederatedCallers.AdminRole + "," + FederatedCallers.SubmitterRole)]
        [HttpGet]
        [Route("GetStudyResult")]
        [SwaggerResponse(statusCode: 200, description: "The pooled result (application/json attachment)")]
        [SwaggerResponse(statusCode: 404, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 500, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 503, type: typeof(FederatedApiError), description: "")]
        public virtual async Task<IActionResult> GetStudyResult([FromQuery] string id, CancellationToken cancellationToken = default)
        {
            if (!Guid.TryParse(id, out var versionId))
            {
                return StudyNotFound();
            }

            // A submitter gets only its own studies' results; another submitter's study is not found.
            var version = await _DbContext.FederatedStudyVersions.AsNoTracking().FirstOrDefaultAsync(x => x.VersionId == versionId, cancellationToken);
            if (version == null || !FederatedCallers.CanSee(version, User))
            {
                return StudyNotFound();
            }

            // Only a key under studies/<versionId>/ is ever served: a hospital's own result can't come out of this route,
            // whatever the row says.
            if (version.Outcome != FederatedStudyOutcome.Aggregated || version.PooledResultBucket == null || version.PooledResultKey == null
                || !version.PooledResultKey.StartsWith($"studies/{version.VersionId:D}/", StringComparison.Ordinal))
            {
                return Error(StatusCodes.Status404NotFound, FederatedTaskErrorCodes.ResultNotFound,
                    $"version {version.Version} of study '{version.StudyId}' has no pooled result ({version.Outcome?.ToWire() ?? "open"})");
            }

            byte[]? bytes;
            try
            {
                bytes = await _resultStore.GetAsync(version.PooledResultBucket, version.PooledResultKey, cancellationToken);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Reading the pooled result of study version {VersionId} failed", versionId);
                return Error(StatusCodes.Status503ServiceUnavailable, FederatedTaskErrorCodes.StorageUnavailable, "the pooled result could not be read, try again later");
            }

            if (bytes == null)
            {
                Log.Error("The pooled result of study version {VersionId} is missing from storage", versionId);
                return Error(StatusCodes.Status404NotFound, FederatedTaskErrorCodes.ResultNotFound, "the pooled result is missing from storage");
            }

            if (FederatedResultDocumentJson.Sha256Hex(bytes) != version.PooledResultSha256)
            {
                Log.Error("The pooled result of study version {VersionId} does not match its recorded SHA-256", versionId);
                return Error(StatusCodes.Status500InternalServerError, FederatedTaskErrorCodes.InternalError, "the stored pooled result does not match its hash");
            }

            if (await RecordReadAsync(FiveSafesTes.Core.Models.LogType.FederatedResultRead,
                    new { versionId = version.VersionId, studyId = version.StudyId, version = version.Version, sha256 = version.PooledResultSha256 },
                    cancellationToken) is { } notRecorded)
            {
                return notRecorded;
            }

            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return File(bytes, "application/json", $"{versionId}.json");
        }

        /// <summary>How a study version's result was produced: submitter, code hash, each hospital's phases, hashes and the pooling.</summary>
        [Authorize(Roles = FederatedCallers.AdminRole + "," + FederatedCallers.AuditorRole)]
        [HttpGet]
        [Route("GetStudyAudit")]
        [SwaggerResponse(statusCode: 200, type: typeof(FederatedStudyAuditView), description: "")]
        [SwaggerResponse(statusCode: 404, type: typeof(FederatedApiError), description: "")]
        public virtual async Task<IActionResult> GetStudyAudit([FromQuery] string id, CancellationToken cancellationToken = default)
        {
            if (!Guid.TryParse(id, out var versionId))
            {
                return StudyNotFound();
            }

            var version = await _DbContext.FederatedStudyVersions
                .AsNoTracking()
                .Include(x => x.Parts).ThenInclude(x => x.PhaseChanges)
                .FirstOrDefaultAsync(x => x.VersionId == versionId, cancellationToken);
            if (version == null)
            {
                return StudyNotFound();
            }

            var kids = version.Parts.Select(p => p.ResultSignatureKid).OfType<string>().ToList();
            var keys = await _DbContext.FederatedKeys.AsNoTracking().Where(k => kids.Contains(k.Kid)).ToDictionaryAsync(k => k.Kid, cancellationToken);
            var audit = FederatedStudyVersions.ToAudit(version, keys);
            var types = FederatedAudit.Types.Keys.ToList();
            var idText = version.VersionId.ToString("D");
            var entries = await _DbContext.AuditLogs
                .AsNoTracking()
                .Where(x => types.Contains(x.LogType) && x.HistoricFormData != null && x.HistoricFormData.Contains(idText))
                .OrderBy(x => x.Date).ThenBy(x => x.Id)
                .ToListAsync(cancellationToken);
            audit.Log = entries.Select(x => new FederatedAuditLogEntry
            {
                Type = FederatedAudit.Types[x.LogType],
                User = x.LoggedInUserName,
                At = DateTime.SpecifyKind(x.Date, DateTimeKind.Utc),
                Details = x.HistoricFormData,
                Actor = FederatedAudit.ActorOf(x)
            }).ToList();
            audit.Trail = FederatedStudyVersions.Trail(version, entries);
            return Ok(audit);
        }

        [Authorize(Roles = FederatedCallers.AdminRole + "," + FederatedCallers.AuditorRole)]
        [HttpGet]
        [Route("GetTask")]
        [ValidateModelState]
        [SwaggerOperation("GetTask")]
        [SwaggerResponse(statusCode: 200, type: typeof(TesTask), description: "")]
        [SwaggerResponse(statusCode: 404, type: typeof(FederatedApiError), description: "")]
        public virtual async Task<IActionResult> GetTask([FromQuery] string id, CancellationToken cancellationToken = default)
        {
            if (!Guid.TryParse(id, out var taskId))
            {
                return TaskNotFound();
            }

            var task = await _DbContext.FederatedTasks
                .AsNoTracking()
                .Include(x => x.PhaseChanges)
                .FirstOrDefaultAsync(x => x.TaskId == taskId, cancellationToken);
            if (task == null)
            {
                return TaskNotFound();
            }

            return Ok(task.ToTesTask());
        }

        // Planned: researcher access scoped by study, once a mapping from study_id to project exists.
        [Authorize(Roles = "orchestrator-admin")]
        [HttpGet]
        [Route("GetTaskResult")]
        [ValidateModelState]
        [SwaggerOperation("GetTaskResult")]
        [SwaggerResponse(statusCode: 200, description: "The result file (application/json attachment)")]
        [SwaggerResponse(statusCode: 404, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 500, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 503, type: typeof(FederatedApiError), description: "")]
        public virtual async Task<IActionResult> GetTaskResult([FromQuery] string id, CancellationToken cancellationToken = default)
        {
            if (!Guid.TryParse(id, out var taskId))
            {
                return TaskNotFound();
            }

            var task = await _DbContext.FederatedTasks
                .AsNoTracking()
                .Include(x => x.StudyVersion)
                .FirstOrDefaultAsync(x => x.TaskId == taskId, cancellationToken);
            if (task == null)
            {
                return TaskNotFound();
            }

            if (task.State != TesState.COMPLETEEnum || task.ResultKey == null || task.ResultBucket == null)
            {
                return Error(StatusCodes.Status404NotFound, FederatedTaskErrorCodes.ResultNotFound, "task has no result");
            }

            byte[]? bytes;
            try
            {
                bytes = await _resultStore.GetAsync(task.ResultBucket, task.ResultKey, cancellationToken);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Reading the result of federated task {TaskId} failed", task.TaskId);
                return Error(StatusCodes.Status503ServiceUnavailable, FederatedTaskErrorCodes.StorageUnavailable,
                    "the result could not be read, try again later");
            }

            if (bytes == null)
            {
                Log.Error("The result object of COMPLETE federated task {TaskId} is missing from storage", task.TaskId);
                return Error(StatusCodes.Status404NotFound, FederatedTaskErrorCodes.ResultNotFound, "the result file is missing from storage");
            }

            // Never serve bytes that do not match what was stored at upload: the ciphertext's own hash.
            if (FederatedResultDocumentJson.Sha256Hex(bytes) != task.ResultCiphertextSha256)
            {
                Log.Error("The stored result of federated task {TaskId} failed its integrity check", task.TaskId);
                return Error(StatusCodes.Status500InternalServerError, FederatedTaskErrorCodes.InternalError,
                    "stored result failed its integrity check");
            }

            if (await RecordReadAsync(FiveSafesTes.Core.Models.LogType.FederatedHospitalResultRead,
                    new { versionId = task.StudyVersion?.VersionId, tre = task.TreName, taskId = task.TaskId, sha256 = task.ResultCiphertextSha256 },
                    cancellationToken) is { } notRecorded)
            {
                return notRecorded;
            }

            // Only ever the ciphertext: only the aggregator can read a hospital's result.
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return File(bytes, "application/octet-stream", $"{task.TaskId}.c4gh");
        }

        /// <summary>
        /// Records a read of a result before it is served: null when saved, otherwise 503 storage_unavailable, and nothing
        /// is served (no read without its entry).
        /// </summary>
        private async Task<ObjectResult?> RecordReadAsync(FiveSafesTes.Core.Models.LogType type, object details, CancellationToken cancellationToken)
        {
            var entry = FederatedAudit.Add(_DbContext, type, User, HttpContext, details);
            try
            {
                await _DbContext.SaveChangesAsync(cancellationToken);
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _DbContext.Entry(entry).State = EntityState.Detached;
                Log.Error(ex, "The read of a federated result could not be recorded ({Type}); it is not served", type);
                return Error(StatusCodes.Status503ServiceUnavailable, FederatedTaskErrorCodes.StorageUnavailable,
                    "the read could not be recorded, try again later");
            }
        }

        /// <summary>
        /// Runs before [ApiController]'s automatic 400, so a body that fails binding (bad JSON, unknown enum value)
        /// gets the same error body as every other 4xx here instead of ValidationProblemDetails.
        /// </summary>
        public override void OnActionExecuting(ActionExecutingContext context)
        {
            if (!context.ModelState.IsValid)
            {
                var problems = context.ModelState
                    .Where(x => x.Value!.Errors.Count > 0)
                    .Select(x => string.IsNullOrEmpty(x.Key)
                        ? x.Value!.Errors[0].ErrorMessage
                        : $"{x.Key}: {x.Value!.Errors[0].ErrorMessage}");
                context.Result = Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask,
                    "request is not valid: " + string.Join("; ", problems));
                return;
            }

            base.OnActionExecuting(context);
        }

        private static ObjectResult Error(int status, string code, string message) =>
            new(new FederatedApiError { ErrorCode = code, ErrorMessage = message }) { StatusCode = status };

        /// <summary>
        /// Refuses a release whose signature doesn't hold (invalid_signature) and records the attempt, with the hospital, the
        /// task and the reason, in the audit log (spec TC-02). Nothing of the release is stored.
        /// </summary>
        private async Task<IActionResult> ReleaseRefusedAsync(FederatedTask task, string treName, string reason, CancellationToken ct)
        {
            Log.Warning("Federated task {TaskId}: release from TRE {TreId} refused: {Problem}", task.TaskId, task.TreId, reason);
            FederatedAudit.Add(_DbContext, FiveSafesTes.Core.Models.LogType.FederatedReleaseRefused, FederatedActor.Hospital(treName), User, HttpContext,
                new
                {
                    // The version's ID and study let the study's audit trail (GetStudyAudit) find this entry.
                    versionId = task.StudyVersion?.VersionId, studyId = task.StudyId, version = task.StudyVersion?.Version,
                    taskId = task.TaskId, tre = treName, error_code = FederatedTaskErrorCodes.InvalidSignature, reason
                });
            await _DbContext.SaveChangesAsync(ct);
            return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidSignature, reason);
        }

        /// <summary>The hospital's keys that are current now (registered, not removed and not past their expiry date), by kid.</summary>
        private async Task<Dictionary<string, System.Security.Cryptography.ECDsa>> CurrentKeysAsync(string treName, CancellationToken ct)
        {
            var owner = treName.Trim().ToLowerInvariant();
            var now = DateTime.UtcNow;
            var keys = await _DbContext.FederatedKeys.AsNoTracking().Where(k => k.Owner == owner && k.RemovedAt == null && k.ExpiresAt > now).ToListAsync(ct);
            return keys.ToDictionary(k => k.Kid, k => FederatedKeys.ToEcdsa(FederatedKeys.ReadPublicJwk(k.PublicJwk)!));
        }

        private static ObjectResult TaskNotFound() =>
            Error(StatusCodes.Status404NotFound, FederatedTaskErrorCodes.TaskNotFound, "task not found");

        private static ObjectResult StudyNotFound() =>
            Error(StatusCodes.Status404NotFound, FederatedTaskErrorCodes.StudyNotFound, "study or version not found");

        private static ObjectResult NotCancelled(FederatedTask task) =>
            Error(StatusCodes.Status409Conflict, FederatedTaskErrorCodes.InvalidTransition,
                $"task is at phase '{FederatedTaskPhases.ToWire(task.Phase)}' and was not cancelled");

        private static ObjectResult TaskCanceling() =>
            Error(StatusCodes.Status409Conflict, FederatedTaskErrorCodes.TaskCanceling,
                "the task is being cancelled; only the cancel confirmation is accepted");

        private static TesState? ParseWireState(string? state) => state switch
        {
            "COMPLETE" => TesState.COMPLETEEnum,
            "EXECUTOR_ERROR" => TesState.EXECUTORERROREnum,
            "SYSTEM_ERROR" => TesState.SYSTEMERROREnum,
            "CANCELED" => TesState.CANCELEDEnum,
            _ => null
        };

        /// <summary>
        /// 409. For a task already COMPLETE the body carries the stored result's sha256 and key, because the Agent cannot
        /// call GetTask.
        /// </summary>
        private static ObjectResult AlreadyReported(FederatedTask existing)
        {
            var result = Error(StatusCodes.Status409Conflict, FederatedTaskErrorCodes.TaskAlreadyReported, "a result has already been reported for this task");
            if (existing.State == TesState.COMPLETEEnum)
            {
                var body = (FederatedApiError)result.Value!;
                body.ResultSha256 = existing.ResultSha256;
                body.ResultKey = existing.ResultKey;
            }

            return result;
        }
    }
}
