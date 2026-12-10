using System.Text;
using System.Security.Claims;
using System.Text.RegularExpressions;
using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Serilog;
using Submission.Api.Models;
using Submission.Api.Repositories.DbContexts;

using Submission.Api.Services.TaskSigning;

namespace Submission.Api.Services
{
    /// <summary>
    /// Accepting a study version: the profile, an aggregate() when there are several hospitals, registered TREs, one open version per
    /// study, idempotency by fed.request_id, the fan-out to one part per hospital, and the audit entry. Shared by
    /// FederatedTask/Enqueue and the TES CreateTask route, so both apply the same rules.
    /// </summary>
    public sealed class FederatedStudyIntake
    {
        /// <summary>Attempts at one submission when concurrent submissions of the same study keep taking the version number.</summary>
        private const int MaxEnqueueAttempts = 3;

        private readonly ApplicationDbContext _db;
        private readonly FederatedTaskSettings _settings;
        private readonly IFederatedTaskDispatch _dispatch;
        private readonly IDaamsPermits _permits;
        private readonly ITaskSigner _signer;

        public FederatedStudyIntake(ApplicationDbContext db, FederatedTaskSettings settings, IFederatedTaskDispatch dispatch,
            IDaamsPermits permits, ITaskSigner signer)
        {
            _signer = signer;
            _db = db;
            _settings = settings;
            _dispatch = dispatch;
            _permits = permits;
        }

        /// <summary>200 with the version's id (<see cref="TesCreateTaskResponse"/>), or the refusal as a <see cref="FederatedApiError"/>.</summary>
        public async Task<ObjectResult> SubmitAsync(TesTask task, ClaimsPrincipal user, HttpContext http, CancellationToken cancellationToken)
        {
            // A version is owned by its submitter's Keycloak subject. The routes refuse a non-admin without one first; this keeps
            // any other caller from storing a version nobody owns.
            if (!FederatedCallers.IsAdmin(user) && FederatedCallers.SubjectOf(user) == null)
            {
                throw new InvalidOperationException("intake was called for a non-admin caller without a subject (sub)");
            }

            var parsed = FederatedTesProfile.Parse(task, _settings.ToIntakeLimits());
            if (!parsed.IsSuccess)
            {
                return Error(StatusCodes.Status400BadRequest, parsed.ErrorCode!, parsed.ErrorMessage!);
            }

            var spec = parsed.Spec!;
            // DAAMS names the researcher and the data permit on every study; a hospital's part may lack them, so the profile
            // reads them and intake requires them.
            if (spec.PermitId is null)
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask,
                    $"tag '{FederatedTesProfile.PermitIdTag}' is required: the data permit the study runs under");
            }
            if (spec.RequestedBy is null)
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask,
                    $"tag '{FederatedTesProfile.RequestedByTag}' is required: the researcher behind the study");
            }

            // A study with several hospitals pools their results with the same file's aggregate(); without it every hospital
            // would run and review the study for nothing. With one hospital, aggregate() is optional: the result is released
            // on its own. A function defined some other way still fails at the aggregator.
            var code = task.Inputs?.FirstOrDefault(i => i.Path == FederatedTesProfile.CodePath)?.Content;
            if (spec.Sites.Count > 1 && !FederatedCode.DefinesAggregate(code))
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.AggregateMissing,
                    "a study with more than one hospital needs an aggregate(results) function to pool their results; define it at " +
                    "the top level of the analysis file, as 'def aggregate(results):' (not inside a class or another function)");
            }

            var tres = await _db.Tres
                .AsNoTracking()
                .Where(x => spec.Sites.Contains(x.Name.ToLower()))
                .ToListAsync(cancellationToken);
            var tresBySite = tres.DistinctBy(x => x.Name.ToLower()).ToDictionary(x => x.Name.ToLower());
            var missing = spec.Sites.Where(x => !tresBySite.ContainsKey(x)).ToList();
            if (missing.Count > 0)
            {
                // Which one is in the server log only: the message repeats nothing submitted (DAAMS knows what it sent).
                Log.Information("Federated intake: TRE(s) {Missing} are not registered", string.Join(", ", missing));
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.UnknownHospital,
                    "a hospital in this study is not part of the federation");
            }

            FederatedStudyFanOut.ClearServerOwnedFields(task);
            var tesTaskJson = JsonConvert.SerializeObject(task);

            DaamsPermit? permit = null;
            for (var attempt = 0; attempt < MaxEnqueueAttempts; attempt++)
            {
                // A repeated fed.request_id: the version it created, or a conflict if the content differs. Before the
                // one-open-version rule, so a retry of an accepted submission is not refused as study_version_open.
                if (spec.RequestId is { } requestId)
                {
                    var earlier = await _db.FederatedStudyVersions.AsNoTracking()
                        .FirstOrDefaultAsync(x => x.RequestId == requestId, cancellationToken);
                    if (earlier != null && !FederatedCallers.CanSee(earlier, user))
                    {
                        // Another submitter's request id: a conflict, without its version.
                        return Error(StatusCodes.Status409Conflict, FederatedTaskErrorCodes.RequestIdConflict,
                            "fed.request_id was already used for a different submission");
                    }
                    if (earlier != null)
                    {
                        // The whole task as stored (after the server's own fields are cleared): a different dataset, image or
                        // resources is a different submission, not a retry.
                        return earlier.TesTaskJson == tesTaskJson
                            ? new OkObjectResult(new TesCreateTaskResponse { Id = earlier.VersionId.ToString() })
                            : Error(StatusCodes.Status409Conflict, FederatedTaskErrorCodes.RequestIdConflict,
                                "fed.request_id was already used for a different submission");
                    }
                }

                // A submitter adds versions only to its own studies. Before the permit and the open-version rule, so the answer
                // never depends on DAAMS and a 409 never reveals another submitter's study.
                if (!FederatedCallers.IsAdmin(user))
                {
                    var subject = FederatedCallers.SubjectOf(user);
                    if (await _db.FederatedStudyVersions.AnyAsync(x => x.StudyId == spec.StudyId && (x.SubmitterId == null || x.SubmitterId != subject), cancellationToken))
                    {
                        return Error(StatusCodes.Status404NotFound, FederatedTaskErrorCodes.StudyNotFound, $"study '{spec.StudyId}' was not found");
                    }
                }

                // The permit is checked once per call, after the replay check: a retry of an accepted submission gets its study
                // back even if the permit has ended since. DAAMS's status judges validity; its end date only caps the version's deadline.
                permit ??= await _permits.GetAsync(spec.PermitId, cancellationToken);
                if (PermitRefusal(permit.Status) is { } refusal)
                {
                    return refusal;
                }

                if (CoverageRefusal(spec, permit) is { } outside)
                {
                    return outside;
                }

                // The version can't outlive its permit: its deadline is the end of the permit's last day when that comes first.
                DateTime? permitEndsAt = null;
                if (permit.EndDate is { } lastDay)
                {
                    permitEndsAt = PermitEnd.EndUtc(lastDay);
                    if (permitEndsAt is null)
                    {
                        return Error(StatusCodes.Status503ServiceUnavailable, FederatedTaskErrorCodes.PermitUnavailable,
                            "the data permit could not be checked; try again later");
                    }

                    // DAAMS may still call a permit valid after its last day is over in Lisbon: a study that could never run.
                    if (permitEndsAt <= DateTime.UtcNow)
                    {
                        return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.PermitExpired, "the data permit has expired");
                    }
                }

                // Only the latest version can block: an older one is either ended or was followed by a newer submission.
                var latest = await _db.FederatedStudyVersions
                    .AsNoTracking()
                    .Include(x => x.Parts)
                    .Where(x => x.StudyId == spec.StudyId)
                    .OrderByDescending(x => x.Version)
                    .FirstOrDefaultAsync(cancellationToken);
                if (latest?.State == FederatedStudyVersionState.Open)
                {
                    var conflict = Error(StatusCodes.Status409Conflict, FederatedTaskErrorCodes.StudyVersionOpen,
                        $"version {latest.Version} of study '{spec.StudyId}' is still open; cancel it or wait for it to end");
                    ((FederatedApiError)conflict.Value!).VersionId = latest.VersionId;
                    return conflict;
                }

                var submittedAt = DateTime.UtcNow;
                var version = new FederatedStudyVersion
                {
                    VersionId = Guid.NewGuid(),
                    StudyId = spec.StudyId,
                    Version = (latest?.Version ?? 0) + 1,
                    Sites = string.Join('|', spec.Sites),
                    CodeSha256 = spec.CodeSha256,
                    TesTaskJson = tesTaskJson,
                    SubmittedAt = submittedAt,
                    SubmittedBy = user.FindFirst("preferred_username")?.Value,
                    // A study keeps its owner: a version the admin adds to a submitter's study stays the submitter's, so DAAMS
                    // never loses a study an operator resubmitted. A new study belongs to whoever submits it.
                    SubmitterId = latest != null ? latest.SubmitterId : FederatedCallers.SubjectOf(user),
                    PermitId = spec.PermitId,
                    RequestedBy = spec.RequestedBy,
                    RequestId = spec.RequestId,
                    PermitEndsAt = permitEndsAt,
                    DeadlineAt = permitEndsAt is { } end && end < submittedAt.AddMinutes(_settings.StudyTimeoutMinutes)
                        ? end
                        : submittedAt.AddMinutes(_settings.StudyTimeoutMinutes)
                };
                // Each hospital's task is signed for that hospital before anything is stored: its Agent refuses a task without
                // a valid signature. If the signer (Vault) can't sign, the study is refused and nothing is stored.
                var keyId = await _signer.CurrentKeyIdAsync(cancellationToken);
                var issuedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                // Each hospital's task first (with only its own dataset when the study lists one per hospital), then the signature
                // over exactly that task.
                var signatures = new Dictionary<string, (Guid TaskId, TesTask HospitalTask, string Jws)>();
                foreach (var site in spec.Sites)
                {
                    var taskId = Guid.NewGuid();
                    var hospitalTask = FederatedStudyFanOut.HospitalTask(task, site, spec.Sites.Count, spec.HospitalDatasets is null ? null : spec.DatasetFor(site));
                    var input = keyId is null ? null
                        : TaskSignature.SigningInput(keyId, TaskSignature.Claims(hospitalTask, taskId.ToString(), site, spec with { Dataset = spec.DatasetFor(site) },
                            spec.Sites.Count, issuedAt, new DateTimeOffset(DateTime.SpecifyKind(version.DeadlineAt, DateTimeKind.Utc)).ToUnixTimeSeconds()));
                    var signature = input is null ? null : await _signer.SignAsync(keyId!, Encoding.ASCII.GetBytes(input), cancellationToken);
                    if (signature is null)
                    {
                        return Error(StatusCodes.Status503ServiceUnavailable, FederatedTaskErrorCodes.SigningUnavailable,
                            "the study could not be signed; try again later");
                    }
                    signatures[site] = (taskId, hospitalTask, TaskSignature.Compact(input!, signature));
                }

                foreach (var site in spec.Sites)
                {
                    var part = FederatedStudyFanOut.BuildPart(signatures[site].HospitalTask, version, tresBySite[site], site,
                        signatures[site].TaskId, signatures[site].Jws);
                    part.Operation = spec.Operation;
                    part.Dataset = spec.DatasetFor(site);
                    part.Round = spec.Round;
                    version.Parts.Add(part);
                }

                _db.FederatedStudyVersions.Add(version);
                FederatedAudit.Add(_db, FiveSafesTes.Core.Models.LogType.FederatedStudySubmitted, user, http,
                    new { versionId = version.VersionId, studyId = version.StudyId, version = version.Version, codeSha256 = version.CodeSha256, sites = version.Sites,
                        permitId = version.PermitId, requestedBy = version.RequestedBy }, submittedAt);
                try
                {
                    await _db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
                {
                    // A concurrent submission took this version number (unique StudyId, Version) or this fed.request_id: read again.
                    // Any other save error (a TRE deleted meanwhile, the database down) is not a collision and fails.
                    Log.Warning(ex, "Enqueueing version {Version} of study {StudyId} collided with another submission on {Constraint}; reading again",
                        version.Version, spec.StudyId, ((Npgsql.PostgresException)ex.InnerException!).ConstraintName);
                    _db.ChangeTracker.Clear();
                    continue;
                }

                foreach (var part in version.Parts)
                {
                    await _dispatch.SendAsync(part, cancellationToken);
                }

                return new OkObjectResult(new TesCreateTaskResponse { Id = version.VersionId.ToString() });
            }

            return Error(StatusCodes.Status409Conflict, FederatedTaskErrorCodes.TaskBusy,
                "the study is being submitted by other requests, try again");
        }

        /// <summary>
        /// Refuses a study its permit doesn't cover: each hospital of fed.sites must be one of the permit's hospitals (by NIF) and
        /// the dataset the study names for it one of that hospital's datasets, ignoring case. A permit with no list is not a
        /// federated study's permit. Null when everything is covered. The message repeats nothing submitted; the log names what isn't covered.
        /// </summary>
        private static ObjectResult? CoverageRefusal(FederatedTaskSpec spec, DaamsPermit permit)
        {
            if (permit.Hospitals is not { } hospitals)
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.PermitMismatch,
                    "the data permit is not for a federated study");
            }

            foreach (var site in spec.Sites)
            {
                var hospital = hospitals.FirstOrDefault(h => string.Equals(h.TaxNumber, site, StringComparison.OrdinalIgnoreCase));
                if (hospital is null)
                {
                    Log.Information("Study {StudyId} refused: data permit {PermitId} does not cover hospital {Site}", spec.StudyId, spec.PermitId, site);
                    return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.PermitMismatch,
                        "the data permit does not cover one of the study's hospitals");
                }

                var dataset = spec.DatasetFor(site);
                if (!hospital.Datasets.Contains(dataset, StringComparer.OrdinalIgnoreCase))
                {
                    Log.Information("Study {StudyId} refused: data permit {PermitId} does not cover dataset {Dataset} at hospital {Site}",
                        spec.StudyId, spec.PermitId, dataset, site);
                    return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.PermitMismatch,
                        "the data permit does not cover the dataset of one of the study's hospitals");
                }
            }

            return null;
        }

        private static ObjectResult? PermitRefusal(DaamsPermitStatus status) => status switch
        {
            DaamsPermitStatus.Active => null,
            DaamsPermitStatus.NotFound => Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.PermitMissing,
                "the data permit is not known to DAAMS"),
            DaamsPermitStatus.Expired => Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.PermitExpired,
                "the data permit has expired"),
            DaamsPermitStatus.Revoked => Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.PermitRevoked,
                "the data permit was revoked"),
            DaamsPermitStatus.NotStarted => Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.PermitNotStarted,
                "the data permit has not started yet"),
            _ => Error(StatusCodes.Status503ServiceUnavailable, FederatedTaskErrorCodes.PermitUnavailable,
                "the data permit could not be checked with DAAMS; try again later")
        };

        private static ObjectResult Error(int status, string code, string message) =>
            new(new FederatedApiError { ErrorCode = code, ErrorMessage = message }) { StatusCode = status };
    }
}
