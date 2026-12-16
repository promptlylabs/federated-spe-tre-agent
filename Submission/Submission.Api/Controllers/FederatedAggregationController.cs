using System.Text;
using System.Text.Json;
using FiveSafesTes.Core.Models.FederatedTasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Submission.Api.Models;
using Submission.Api.Repositories.DbContexts;
using Submission.Api.Services;
using Swashbuckle.AspNetCore.Annotations;

namespace Submission.Api.Controllers
{
    /// <summary>
    /// Pooling a study version's released results. The aggregator, an Agent in the aggregator role, takes
    /// ready versions and runs the researcher's aggregate() in a locked-down container; Submission never starts one.
    /// Nothing aggregate() produced is ever logged here: only version IDs, error codes and hashes.
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    public class FederatedAggregationController : ControllerBase
    {
        private const string AggregatorRole = "federated-aggregator";
        private const int MaxSaveAttempts = 3;

        /// <summary>Fixed text per failure code; the aggregator's own text is never taken.</summary>
        private static readonly IReadOnlyDictionary<string, string> FailureMessages = new Dictionary<string, string>
        {
            [FederatedTaskErrorCodes.InvalidTask] = "the stored code does not match its hash, so it was not run",
            [FederatedTaskErrorCodes.ImageNotApproved] = "the task's image is not approved for pooling at the orchestrator",
            [FederatedTaskErrorCodes.UnsafeCode] = "the orchestrator's code scan refused the code, so aggregate() was not run",
            [FederatedTaskErrorCodes.CodeError] = "aggregate() could not be imported, is missing, or raised an exception",
            [FederatedTaskErrorCodes.InvalidResult] = "aggregate() returned a value the orchestrator cannot accept",
            [FederatedTaskErrorCodes.ResultTooLarge] = "aggregate() returned a result larger than the limit",
            [FederatedTaskErrorCodes.SmallNumbers] = "the pooled result would be based on fewer people than the minimum",
            [FederatedTaskErrorCodes.Timeout] = "aggregate() ran longer than the orchestrator's limit",
            [FederatedTaskErrorCodes.OutOfMemory] = "aggregate() ran out of memory",
            [FederatedTaskErrorCodes.RunFailed] = "the pooling run ended without a result; an admin can retry",
            [FederatedTaskErrorCodes.InternalError] = "the orchestrator could not pool the results; an admin can retry",
            [FederatedTaskErrorCodes.ResultUnreadable] = "a hospital's result could not be decrypted or does not match the hash its reviewer approved; an admin can retry once the aggregator's key is fixed, otherwise submit a new version",
            [FederatedTaskErrorCodes.InvalidSignature] = "a hospital's signature on its result does not hold, or its key was removed as compromised; submit a new version"
        };

        private readonly ApplicationDbContext _db;
        private readonly IFederatedResultStore _store;

        public FederatedAggregationController(ApplicationDbContext db, IFederatedResultStore store)
        {
            _db = db;
            _store = store;
        }

        /// <summary>
        /// Versions ready for aggregation, oldest first, each with the released hospitals' values only. A version whose
        /// stored hospital result can't be read back fails with internal_error; one whose storage is unreachable waits.
        /// </summary>
        [Authorize(Roles = AggregatorRole)]
        [HttpGet]
        [Route("GetPendingAggregations")]
        [SwaggerResponse(statusCode: 200, type: typeof(List<FederatedAggregationJob>), description: "")]
        public virtual async Task<IActionResult> GetPendingAggregations(CancellationToken cancellationToken = default)
        {
            var ready = await _db.FederatedStudyVersions
                .Include(x => x.Parts)
                .Where(x => x.Outcome == FederatedStudyOutcome.ReadyForAggregation)
                .OrderBy(x => x.ReadyAt).ThenBy(x => x.Id)
                .ToListAsync(cancellationToken);

            var jobs = new List<FederatedAggregationJob>();
            foreach (var version in ready)
            {
                // Its data permit ended before the sweep stopped it: stopped here, never handed out.
                if (FederatedStudyOutcomes.EndAtPermitEnd(version, DateTime.UtcNow))
                {
                    // Submission decides it; the aggregator's poll only brings it about.
                    var ended = FederatedAudit.OutcomeDecided(_db, version, FederatedActor.Orchestrator);
                    try
                    {
                        await _db.SaveChangesAsync(cancellationToken);
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        _db.Entry(version).State = EntityState.Detached;
                        _db.Entry(ended).State = EntityState.Detached;
                    }

                    continue;
                }

                List<FederatedEncryptedResult>? read;
                try
                {
                    read = await ReadResultsAsync(version, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Warning(ex, "Federated aggregation: the results of study version {VersionId} could not be read; it is tried again at the next poll",
                        version.VersionId);
                    continue;
                }

                if (read is not { } results)
                {
                    FederatedStudyOutcomes.Fail(version, DateTime.UtcNow, FederatedTaskErrorCodes.InternalError,
                        "a released hospital result could not be read back; an admin can retry");
                    var failedEntry = FederatedAudit.OutcomeDecided(_db, version, FederatedActor.Orchestrator);
                    try
                    {
                        await _db.SaveChangesAsync(cancellationToken);
                        Log.Error("Federated aggregation: a stored hospital result of study version {VersionId} is missing or fails its hash; failed with internal_error",
                            version.VersionId);
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        _db.Entry(version).State = EntityState.Detached;
                        _db.Entry(failedEntry).State = EntityState.Detached;
                    }

                    continue;
                }

                jobs.Add(new FederatedAggregationJob
                {
                    VersionId = version.VersionId,
                    StudyId = version.StudyId,
                    Version = version.Version,
                    TesTaskJson = version.TesTaskJson,
                    CodeSha256 = version.CodeSha256,
                    Results = results
                });
            }

            return Ok(jobs);
        }

        /// <summary>
        /// The released hospitals' stored files as they are (each encrypted to the aggregator's key), in fed.sites order, with
        /// the hash each reviewer approved and what identifies them; null when a stored file is missing or isn't the one
        /// stored. Submission reads none of them. Throws when storage is unreachable.
        /// </summary>
        private async Task<List<FederatedEncryptedResult>?> ReadResultsAsync(FederatedStudyVersion version, CancellationToken ct)
        {
            var sites = version.Sites.Split('|').ToList();
            var results = new List<FederatedEncryptedResult>();
            // The key each release was signed with, as the registry holds it now: removed keys stay in its history.
            var kids = version.Parts.Select(p => p.ResultSignatureKid).OfType<string>().ToList();
            var keys = await _db.FederatedKeys.AsNoTracking().Where(k => kids.Contains(k.Kid)).ToDictionaryAsync(k => k.Kid, ct);
            foreach (var part in version.Parts.Where(p => p.Phase == FederatedTaskPhase.Released).OrderBy(p => sites.IndexOf(p.TreName)))
            {
                if (part.ResultBucket is null || part.ResultKey is null || part.ResultSha256 is null || part.ResultCiphertextSha256 is null)
                {
                    return null;
                }

                var bytes = await _store.GetAsync(part.ResultBucket, part.ResultKey, ct);
                if (bytes == null || FederatedResultDocumentJson.Sha256Hex(bytes) != part.ResultCiphertextSha256)
                {
                    return null;
                }

                results.Add(new FederatedEncryptedResult
                {
                    TaskId = part.TaskId, Tre = part.TreName, Operation = part.Operation, Dataset = part.Dataset,
                    CiphertextBase64 = Convert.ToBase64String(bytes), ResultSha256 = part.ResultSha256,
                    Signature = part.ResultSignature, SignatureKid = part.ResultSignatureKid,
                    KeyJwk = part.ResultSignatureKid is { } kid && keys.TryGetValue(kid, out var key) ? key.PublicJwk : null,
                    // A key rotated after the release still holds; one removed as compromised makes every result it signed untrusted.
                    KeyCompromised = part.ResultSignatureKid is { } k && keys.TryGetValue(k, out var removed) && removed.RemovalReason == FederatedKeys.Compromised
                });
            }

            return results;
        }

        /// <summary>
        /// The aggregator's report: running (records the start), aggregated (with the pooled document as file part
        /// <c>result</c>; stored, then the outcome) or failed (with one of the failure codes; fixed message). Only a version
        /// still ready for aggregation takes one; repeating the report that already stuck is 200.
        /// </summary>
        [Authorize(Roles = AggregatorRole)]
        [HttpPost]
        [Route("ReportAggregation")]
        [Consumes("multipart/form-data")]
        [RequestSizeLimit(FederatedResultLimits.MaxReportRequestBytes)]
        [RequestFormLimits(MultipartBodyLengthLimit = FederatedResultLimits.MaxReportRequestBytes)]
        [SwaggerResponse(statusCode: 200, type: typeof(FederatedStudyVersionView), description: "")]
        [SwaggerResponse(statusCode: 400, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 404, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 409, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 503, type: typeof(FederatedApiError), description: "")]
        public virtual async Task<IActionResult> ReportAggregation([FromForm] FederatedAggregationReportForm form,
            [FromForm(Name = FederatedReportFields.ResultFile)] IFormFile? result, CancellationToken cancellationToken = default)
        {
            var phase = form.Phase;
            if (phase is not (FederatedAggregationPhases.Running or FederatedAggregationPhases.Aggregated or FederatedAggregationPhases.Failed))
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask, "Phase must be running, aggregated or failed");
            }

            if (phase == FederatedAggregationPhases.Failed
                && (form.ErrorCode is null || !FederatedAggregationPhases.FailureCodes.Contains(form.ErrorCode)))
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask,
                    "ErrorCode must be one of " + string.Join(", ", FederatedAggregationPhases.FailureCodes.Order()));
            }

            if (form.ErrorLine is { } line && (form.ErrorCode != FederatedTaskErrorCodes.CodeError || line < 1))
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask, "ErrorLine is only taken with code_error, and is 1 or more");
            }

            // Each hospital's n and hashes, read by the aggregator: Submission can't read the encrypted results itself.
            List<FederatedHospitalFigures>? figures = null;
            if (form.HospitalsJson != null)
            {
                try
                {
                    figures = Newtonsoft.Json.JsonConvert.DeserializeObject<List<FederatedHospitalFigures>>(form.HospitalsJson);
                }
                catch (Newtonsoft.Json.JsonException)
                {
                    figures = null;
                }

                if (figures == null || figures.Any(f => f == null || f.N < 0
                        || (f.DatasetSha256 != null && !FederatedResultDocumentJson.IsSha256Hex(f.DatasetSha256))))
                {
                    return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask,
                        "HospitalsJson must be a list of { task_id, n (0 or more), dataset_sha256 (64 lowercase hex) }");
                }
            }

            if ((phase == FederatedAggregationPhases.Aggregated) != (result != null))
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask,
                    $"an aggregated report needs exactly the file part '{FederatedReportFields.ResultFile}', and no other report takes one");
            }

            if (!Guid.TryParse(form.VersionId, out var versionId))
            {
                return StudyNotFound();
            }

            byte[]? bytes = null;
            if (result != null)
            {
                if (result.Length > FederatedResultLimits.MaxResultBytes)
                {
                    return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.ResultTooLarge,
                        $"the pooled result must be at most {FederatedResultLimits.MaxResultBytes} bytes");
                }

                await using var stream = result.OpenReadStream();
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, cancellationToken);
                bytes = buffer.ToArray();
            }

            for (var attempt = 0; attempt < MaxSaveAttempts; attempt++)
            {
                var version = await _db.FederatedStudyVersions.Include(x => x.Parts)
                    .FirstOrDefaultAsync(x => x.VersionId == versionId, cancellationToken);
                if (version == null)
                {
                    return StudyNotFound();
                }

                if (version.Outcome != FederatedStudyOutcome.ReadyForAggregation)
                {
                    return IsRepeat(version, phase, form.ErrorCode, bytes)
                        ? Ok(FederatedStudyVersions.ToView(version))
                        : Error(StatusCodes.Status409Conflict, FederatedTaskErrorCodes.TaskAlreadyFinished,
                            $"version {version.Version} of study '{version.StudyId}' is {version.Outcome?.ToWire() ?? "open"}, not ready for aggregation");
                }

                var now = DateTime.UtcNow;
                // The data permit ended after the version was handed out: stopped, and nothing reported is kept.
                if (FederatedStudyOutcomes.EndAtPermitEnd(version, now))
                {
                    FederatedAudit.OutcomeDecided(_db, version, FederatedActor.Orchestrator);
                    try
                    {
                        await _db.SaveChangesAsync(cancellationToken);
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        _db.ChangeTracker.Clear();
                        continue;
                    }

                    return Error(StatusCodes.Status409Conflict, FederatedTaskErrorCodes.TaskAlreadyFinished,
                        $"the data permit of version {version.Version} of study '{version.StudyId}' ended; nothing is pooled");
                }

                // Also for a final report with no running before it (lost, or an earlier run collected after a retry), so
                // the audit trail always has a start.
                if (version.AggregationStartedAt == null)
                {
                    version.AggregationStartedAt = now;
                    FederatedAudit.Add(_db, FiveSafesTes.Core.Models.LogType.FederatedAggregationStarted, Aggregator(), User, HttpContext,
                        new { versionId = version.VersionId, studyId = version.StudyId, version = version.Version });
                }
                switch (phase)
                {
                    case FederatedAggregationPhases.Running:
                        break;
                    case FederatedAggregationPhases.Failed:
                        // The line helps the researcher find the fault; it's the only detail taken, and it's a number.
                        FederatedStudyOutcomes.Fail(version, now, form.ErrorCode!,
                            FailureMessages[form.ErrorCode!] + (form.ErrorLine is { } failedLine ? $" (analysis.py line {failedLine})" : ""),
                            form.ErrorLine);
                        FederatedAudit.OutcomeDecided(_db, version, Aggregator(), User, HttpContext);
                        break;
                    default:
                        var released = version.Parts.Count(p => p.Phase == FederatedTaskPhase.Released);
                        if (FederatedPooledResultDocument.Validate(bytes!, version, released) is { } problem)
                        {
                            return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidResult, problem);
                        }

                        var sha = FederatedResultDocumentJson.Sha256Hex(bytes!);
                        var key = FederatedResultKeys.ForPooled(version.VersionId, sha);
                        try
                        {
                            await _store.PutAsync(key, bytes!, cancellationToken);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Log.Error(ex, "Federated aggregation: storing the pooled result of study version {VersionId} failed", versionId);
                            return Error(StatusCodes.Status503ServiceUnavailable, FederatedTaskErrorCodes.StorageUnavailable,
                                "the pooled result could not be stored, try again later");
                        }

                        FederatedStudyOutcomes.Aggregate(version, now, _store.Bucket, key, sha);
                        FederatedAudit.Add(_db, FiveSafesTes.Core.Models.LogType.FederatedPooledResultStored, Aggregator(), User, HttpContext,
                            new { versionId = version.VersionId, studyId = version.StudyId, version = version.Version, pooledResultSha256 = sha });
                        break;
                }

                foreach (var figure in figures ?? [])
                {
                    if (version.Parts.FirstOrDefault(p => p.TaskId == figure.TaskId && p.Phase == FederatedTaskPhase.Released) is { } part)
                    {
                        part.ResultN = figure.N;
                        part.DatasetSha256 = figure.DatasetSha256;
                        part.AcroEvidenceSha256 = figure.AcroEvidenceSha256;
                    }
                }

                try
                {
                    await _db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    // The sweep or an admin changed the version meanwhile: decide again against what they left.
                    _db.ChangeTracker.Clear();
                    continue;
                }

                Log.Information("Federated aggregation: study version {VersionId} reported {Phase}{Code}{Sha}", versionId, phase,
                    form.ErrorCode is null ? "" : " " + form.ErrorCode, version.PooledResultSha256 is null ? "" : ", pooled sha256 " + version.PooledResultSha256);
                return Ok(FederatedStudyVersions.ToView(version));
            }

            return Error(StatusCodes.Status409Conflict, FederatedTaskErrorCodes.TaskBusy, "the study version is being updated, try again");
        }

        private FederatedActor Aggregator() => FederatedActor.Aggregator(User.FindFirst("preferred_username")?.Value ?? "aggregator");

        /// <summary>The report that already decided the version, sent again (its response was lost).</summary>
        private static bool IsRepeat(FederatedStudyVersion version, string phase, string? errorCode, byte[]? bytes) => phase switch
        {
            FederatedAggregationPhases.Aggregated => version.Outcome == FederatedStudyOutcome.Aggregated
                && bytes != null && FederatedResultDocumentJson.Sha256Hex(bytes) == version.PooledResultSha256,
            FederatedAggregationPhases.Failed => version.Outcome == FederatedStudyOutcome.Failed && version.AggregationErrorCode == errorCode,
            _ => false
        };

        /// <summary>
        /// Puts a version whose aggregation failed for an infrastructure reason (aggregation_timeout, run_failed,
        /// internal_error, result_unreadable) back to ready for aggregation. A failure of the researcher's code can't be retried: the same
        /// code on the same results and limits would fail again.
        /// </summary>
        [Authorize(Roles = "orchestrator-admin")]
        [HttpPost]
        [Route("RetryAggregation")]
        [SwaggerResponse(statusCode: 200, type: typeof(FederatedStudyVersionView), description: "")]
        [SwaggerResponse(statusCode: 404, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 409, type: typeof(FederatedApiError), description: "")]
        public virtual async Task<IActionResult> RetryAggregation([FromQuery] string id, CancellationToken cancellationToken = default)
        {
            if (!Guid.TryParse(id, out var versionId))
            {
                return StudyNotFound();
            }

            for (var attempt = 0; attempt < MaxSaveAttempts; attempt++)
            {
                var version = await _db.FederatedStudyVersions.Include(x => x.Parts)
                    .FirstOrDefaultAsync(x => x.VersionId == versionId, cancellationToken);
                if (version == null)
                {
                    return StudyNotFound();
                }

                if (version.Outcome != FederatedStudyOutcome.Failed || version.AggregationErrorCode is not { } code
                    || !FederatedStudyOutcomeReasons.RetryableAggregationCodes.Contains(code))
                {
                    return Error(StatusCodes.Status409Conflict, FederatedTaskErrorCodes.TaskAlreadyFinished,
                        "only a version whose aggregation failed with aggregation_timeout, run_failed, internal_error or result_unreadable can be retried");
                }

                var now = DateTime.UtcNow;
                if (FederatedStudyOutcomes.PermitEnded(version, now))
                {
                    return Error(StatusCodes.Status409Conflict, FederatedTaskErrorCodes.TaskAlreadyFinished,
                        "the version's data permit has ended, so it can't be pooled any more");
                }

                version.Outcome = FederatedStudyOutcome.ReadyForAggregation;
                version.ReadyAt = now;
                version.AggregationStartedAt = null;
                version.AggregationErrorCode = null;
                version.AggregationErrorLine = null;
                version.OutcomeMessage = $"retried by an orchestrator admin after {code}";
                version.OutcomeAt = now;
                FederatedAudit.Add(_db, FiveSafesTes.Core.Models.LogType.FederatedAggregationRetried, User, HttpContext,
                    new { versionId = version.VersionId, studyId = version.StudyId, version = version.Version, after = code });
                try
                {
                    await _db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    _db.ChangeTracker.Clear();
                    continue;
                }

                Log.Information("Federated aggregation: study version {VersionId} retried by {User} after {Code}", versionId,
                    User.FindFirst("preferred_username")?.Value, code);
                return Ok(FederatedStudyVersions.ToView(version));
            }

            return Error(StatusCodes.Status409Conflict, FederatedTaskErrorCodes.TaskBusy, "the study version is being updated, try again");
        }

        private static ObjectResult Error(int status, string code, string message) =>
            new(new FederatedApiError { ErrorCode = code, ErrorMessage = message }) { StatusCode = status };

        private static ObjectResult StudyNotFound() =>
            Error(StatusCodes.Status404NotFound, FederatedTaskErrorCodes.StudyNotFound, "study or version not found");
    }
}
