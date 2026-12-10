using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Submission.Api.Attributes;
using Submission.Api.ContractResolvers;
using Submission.Api.Models;
using Submission.Api.Repositories.DbContexts;
using Submission.Api.Services;
using Swashbuckle.AspNetCore.Annotations;

namespace Submission.Api.Controllers
{
    /// <summary>
    /// The GA4GH TES API (1.1) for federated studies, for TES clients such as DAAMS. A task here is a study
    /// version: CreateTask submits one (the same rules as FederatedTask/Enqueue), GetTask and ListTasks show it with a
    /// standard TES state, CancelTask cancels it. GetTask also shows one hospital's part by its task id. The 5S-TES native
    /// tasks are not served (docs/5s-tes-fork.md). No response contains result content.
    /// </summary>
    [ApiExplorerSettings(GroupName = "ga4gh-tes")]
    [ApiController]
    public class TaskServiceApiController : ControllerBase
    {
        private const string AdminRole = "dare-control-admin";

        /// <summary>Reading: an orchestrator admin (study versions) or a hospital's Agent (its own parts only).</summary>
        private const string ReadRoles = "dare-control-admin," + FederatedCallers.AuditorRole + ",dare-federated-submitter,dare-tre-admin";
        private const string WriteRoles = AdminRole + "," + FederatedCallers.SubmitterRole;
        private const int DefaultPageSize = 256;

        private static readonly Dictionary<TesView, JsonSerializerSettings> TesJsonSerializerSettings = new()
        {
            { TesView.MINIMAL, new JsonSerializerSettings { ContractResolver = MinimalTesTaskContractResolver.Instance } },
            { TesView.BASIC, new JsonSerializerSettings { ContractResolver = BasicTesTaskContractResolver.Instance } },
            { TesView.FULL, new JsonSerializerSettings { ContractResolver = FullTesTaskContractResolver.Instance } }
        };

        private readonly ApplicationDbContext _db;
        private readonly FederatedTaskSettings _settings;
        private readonly IFederatedTaskDispatch _dispatch;
        private readonly IDaamsPermits _permits;
        private readonly Services.TaskSigning.ITaskSigner _signer;

        public TaskServiceApiController(ApplicationDbContext db, FederatedTaskSettings settings, IFederatedTaskDispatch dispatch,
            IDaamsPermits permits, Services.TaskSigning.ITaskSigner signer)
        {
            _signer = signer;
            _permits = permits;
            _db = db;
            _settings = settings;
            _dispatch = dispatch;
        }

        /// <summary>Cancels a study version; a hospital's part is cancelled through its version.</summary>
        [HttpPost]
        [Authorize(Roles = WriteRoles)]
        [Route("/v1/tasks/{id}:cancel")]
        [ValidateModelState]
        [SwaggerOperation("CancelTask")]
        [SwaggerResponse(statusCode: 200, type: typeof(TesCancelTaskResponse), description: "")]
        [SwaggerResponse(statusCode: 400, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 404, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 409, type: typeof(FederatedApiError), description: "")]
        public virtual async Task<IActionResult> CancelTask([FromRoute][Required] string id, CancellationToken cancellationToken)
        {
            if (!Guid.TryParse(id, out var guid))
            {
                return TaskNotFound();
            }

            // Another submitter's version, or a part of it, is not found: the caller can't tell it exists.
            var own = await _db.FederatedStudyVersions.AsNoTracking().FirstOrDefaultAsync(v => v.VersionId == guid, cancellationToken);
            if (own != null && !FederatedCallers.CanSee(own, User))
            {
                return TaskNotFound();
            }

            if (own == null)
            {
                var part = await _db.FederatedTasks.AsNoTracking().Include(t => t.StudyVersion)
                    .FirstOrDefaultAsync(t => t.TaskId == guid, cancellationToken);
                return part == null || !FederatedCallers.CanSee(part.StudyVersion, User)
                    ? TaskNotFound()
                    : Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask,
                        $"task {id} is one hospital's part of study version {part.StudyVersion.VersionId}; cancel the version");
            }

            // DAAMS's client cancels for the researcher; the orchestrator's own admin (a token with both roles too) for itself.
            var stop = FederatedCallers.IsAdmin(User)
                ? FederatedStop.ByOrchestrator()
                : FederatedStop.ByResearcher();
            var result = await new FederatedStudyCancel(_db).CancelAsync(id, stop, User, HttpContext, cancellationToken);
            return result.StatusCode switch
            {
                StatusCodes.Status200OK => Ok(new TesCancelTaskResponse()),
                StatusCodes.Status404NotFound => TaskNotFound(),   // removed since the check above
                _ => result
            };
        }

        /// <summary>Submits a study version. Only federated studies (with fed.* tags) are accepted.</summary>
        [HttpPost]
        [Authorize(Roles = WriteRoles)]
        [Route("/v1/tasks")]
        [ValidateModelState]
        [SwaggerOperation("CreateTask")]
        [SwaggerResponse(statusCode: 200, type: typeof(TesCreateTaskResponse), description: "")]
        [SwaggerResponse(statusCode: 400, type: typeof(FederatedApiError), description: "")]
        [SwaggerResponse(statusCode: 409, type: typeof(FederatedApiError), description: "")]
        public virtual async Task<IActionResult> CreateTaskAsync([FromBody] TesTask tesTask, CancellationToken cancellationToken)
        {
            if (tesTask.Tags?.Keys.Any(k => k.Equals(FederatedTesProfile.SitesTag, StringComparison.OrdinalIgnoreCase)) != true)
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask,
                    $"this TES service accepts federated studies only (tags {FederatedTesProfile.SitesTag}, {FederatedTesProfile.StudyIdTag}, {FederatedTesProfile.CodeSha256Tag})");
            }

            // A submitter is known by its Keycloak subject; a token without one can own nothing.
            if (!FederatedCallers.IsAdmin(User) && FederatedCallers.SubjectOf(User) == null)
            {
                return Forbid();
            }

            return await new FederatedStudyIntake(_db, _settings, _dispatch, _permits, _signer).SubmitAsync(tesTask, User, HttpContext, cancellationToken);
        }

        /// <summary>The service and the federated profile it accepts: what a TES client reads first.</summary>
        [AllowAnonymous]
        [HttpGet]
        [Route("/v1/service-info")]
        [SwaggerOperation("GetServiceInfo")]
        [SwaggerResponse(statusCode: 200, type: typeof(TesServiceInfo), description: "")]
        public virtual IActionResult GetServiceInfo() => StatusCode(StatusCodes.Status200OK, new TesServiceInfo
        {
            Id = _settings.ServiceId,
            Name = "SPMS federated TES",
            Type = new TesServiceType(),
            Description = "GA4GH TES 1.1, federated studies only. A task is a study version: required tags " +
                  $"{FederatedTesProfile.SitesTag} (1 or more hospitals, separated by '|'), {FederatedTesProfile.StudyIdTag}, " +
                  $"{FederatedTesProfile.CodeSha256Tag}, {FederatedTesProfile.PermitIdTag} (an active DAAMS data permit) and " +
                  $"{FederatedTesProfile.RequestedByTag} (the researcher); optional {FederatedTesProfile.RequestIdTag} (makes the submission " +
                  $"idempotent) and {FederatedTesProfile.RoundTag}. Pooled results only; no task returns a hospital's result. " +
                  "Hospital nodes fetch their parts with ListTasks and their own login. See docs/federated-tasks.md, \"The TES API\", " +
                  "and docs/node-contract.md.",
            Organization = new TesServiceOrganization { Name = _settings.OrganizationName, Url = _settings.OrganizationUrl },
            Version = _settings.ServiceVersion,
            Storage = [],
            TesResourcesSupportedBackendParameters = []
        });

        /// <summary>A study version by its id, or one hospital's part by its task id; a hospital's Agent reads only its own parts.</summary>
        [HttpGet]
        [Authorize(Roles = ReadRoles)]
        [Route("/v1/tasks/{id}")]
        [SwaggerOperation("GetTask")]
        [SwaggerResponse(statusCode: 200, type: typeof(TesTask), description: "")]
        [SwaggerResponse(statusCode: 404, type: typeof(FederatedApiError), description: "")]
        public virtual async Task<IActionResult> GetTaskAsync([FromRoute][Required] string id, [FromQuery] string? view,
            CancellationToken cancellationToken)
        {
            if (ParseView(view) is not { } viewEnum)
            {
                return BadView();
            }

            if (!Guid.TryParse(id, out var guid))
            {
                return TaskNotFound();
            }

            // A hospital's Agent reads only its own parts; everything else is not found for it. Any other caller must be an
            // orchestrator admin or a submitter: a hospital's human admin (dare-tre-admin, not the Agent's service account) gets
            // nothing. A token that resolves to a hospital gets the hospital's view, whatever its other roles.
            var hospital = ControllerHelpers.GetAgentTre(User, _db);
            if (hospital == null && !FederatedCallers.SeesEveryStudy(User) && !User.IsInRole(FederatedCallers.SubmitterRole))
            {
                return Forbid();
            }

            if (hospital != null)
            {
                var own = await _db.FederatedTasks.AsNoTracking().Include(t => t.PhaseChanges)
                    .FirstOrDefaultAsync(t => t.TaskId == guid && t.TreId == hospital.Id, cancellationToken);
                return own == null ? TaskNotFound() : TesJson(PartTask(own), viewEnum);
            }

            // An admin reads every version and part; a submitter only its own versions and their parts. Anything else is not found.
            var version = await _db.FederatedStudyVersions.AsNoTracking().Include(v => v.Parts)
                .FirstOrDefaultAsync(v => v.VersionId == guid, cancellationToken);
            if (version != null)
            {
                return FederatedCallers.CanRead(version, User) ? TesJson(FederatedStudyVersions.ToTesTask(version, _settings.SmallNumberMinimum), viewEnum) : TaskNotFound();
            }

            var part = await _db.FederatedTasks.AsNoTracking().Include(t => t.PhaseChanges).Include(t => t.StudyVersion)
                .FirstOrDefaultAsync(t => t.TaskId == guid, cancellationToken);
            if (part == null || !FederatedCallers.CanRead(part.StudyVersion, User))
            {
                return TaskNotFound();
            }

            return TesJson(PartTask(part), viewEnum);
        }

        /// <summary>
        /// For an admin, study versions, newest first (hospitals' parts are in their version's metadata). For a hospital's
        /// Agent, its own pending parts: how a hospital fetches its work with a standard TES call.
        /// </summary>
        [HttpGet]
        [Authorize(Roles = ReadRoles)]
        [Route("/v1/tasks")]
        [SwaggerOperation("ListTasks")]
        [SwaggerResponse(statusCode: 200, type: typeof(TesListTasksResponse), description: "")]
        public virtual async Task<IActionResult> ListTasks([FromQuery(Name = "name_prefix")] string? namePrefix,
            [FromQuery(Name = "page_size")] long? pageSize, [FromQuery(Name = "page_token")] string? pageToken,
            [FromQuery] string? view, CancellationToken cancellationToken, [FromQuery] string? state = null,
            [FromQuery(Name = "tag_key")] string[]? tagKey = null, [FromQuery(Name = "tag_value")] string[]? tagValue = null)
        {
            if (ParseView(view) is not { } viewEnum)
            {
                return BadView();
            }

            if (pageSize is < 1 or > 2047)
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask,
                    "page_size must be more than 0 and less than 2048; it defaults to 256");
            }

            TesState? stateFilter = null;
            if (!string.IsNullOrEmpty(state))
            {
                stateFilter = TesStates.FromWire(state);
                if (stateFilter == null)
                {
                    return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask, "state is not a TES state");
                }
            }

            // TES 1.1: tag_key and tag_value are zipped; a key without a value (or with an empty one) matches any value.
            var tagFilters = (tagKey ?? []).Select((key, i) => (Key: key, Value: tagValue is { } v && i < v.Length ? v[i] : null)).ToList();
            bool Matches(TesTask t) =>
                (stateFilter == null || t.State == stateFilter)
                && tagFilters.All(f => t.Tags != null && t.Tags.TryGetValue(f.Key, out var value) && (string.IsNullOrEmpty(f.Value) || value == f.Value));

            // A hospital's Agent: its pending parts, most urgent first, as it polls for work (at most 50, one page; the state
            // and tag filters apply to those). Any other caller must be an orchestrator admin or a
            // submitter, as in GetTask.
            var hospital = ControllerHelpers.GetAgentTre(User, _db);
            if (hospital == null && !FederatedCallers.SeesEveryStudy(User) && !User.IsInRole(FederatedCallers.SubmitterRole))
            {
                return Forbid();
            }

            if (hospital != null)
            {
                var pending = await FederatedHospitalTasks.PendingAsync(_db, hospital, FederatedHospitalTasks.MaxPendingTasks, cancellationToken);
                return TesJson(new TesListTasksResponse { Tasks = pending.Select(PartTask).Where(Matches).ToList() }, viewEnum);
            }

            var start = 0;
            if (!string.IsNullOrEmpty(pageToken) && !TryReadToken(pageToken, out start))
            {
                return Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask, "page_token is not a token this service gave");
            }

            var size = (int)(pageSize ?? DefaultPageSize);
            // The study and the permit are columns, read from the tags at intake whatever their case: filtering on them in the
            // database keeps a listing by permit (how DAAMS builds its timeline) from reading every version, and finds a
            // version whose submitter spelled the tag key differently. The permit number matches ignoring case, as DAAMS
            // matches it. Any other tag, and the name, live only in the stored
            // task, so they are applied after reading.
            // A submitter lists only its own versions, before any filter or paging, so counts and page tokens cover only those.
            var query = FederatedCallers.Visible(_db.FederatedStudyVersions.AsNoTracking().Include(v => v.Parts), User);
            var columnFilters = tagFilters.Where(f => IsColumnTag(f.Key)).ToList();
            foreach (var (key, value) in columnFilters)
            {
                var isStudy = key.Equals(FederatedTesProfile.StudyIdTag, StringComparison.OrdinalIgnoreCase);
                query = string.IsNullOrEmpty(value)
                    ? isStudy ? query : query.Where(v => v.PermitId != null)
                    : isStudy ? query.Where(v => v.StudyId == value) : WithPermit(query, value);
            }
            var versions = await query
                .OrderByDescending(v => v.SubmittedAt).ThenByDescending(v => v.Id)
                .ToListAsync(cancellationToken);
            var otherTags = tagFilters.Where(f => !IsColumnTag(f.Key)).ToList();
            bool MatchesOther(TesTask t) =>
                (stateFilter == null || t.State == stateFilter)
                && otherTags.All(f => t.Tags != null && t.Tags.TryGetValue(f.Key, out var v) && (string.IsNullOrEmpty(f.Value) || v == f.Value));
            var tasks = versions.Select(v => FederatedStudyVersions.ToTesTask(v, _settings.SmallNumberMinimum))
                .Where(t => string.IsNullOrEmpty(namePrefix) || (t.Name ?? "").StartsWith(namePrefix, StringComparison.OrdinalIgnoreCase))
                .Where(MatchesOther)
                .ToList();
            var page = tasks.Skip(start).Take(size).ToList();
            var next = (long)start + size < tasks.Count
                ? Microsoft.AspNetCore.Authentication.Base64UrlTextEncoder.Encode(Encoding.UTF8.GetBytes((start + size).ToString(CultureInfo.InvariantCulture)))
                : null;
            return TesJson(new TesListTasksResponse { Tasks = page, NextPageToken = next }, viewEnum);
        }

        private static IQueryable<FederatedStudyVersion> WithPermit(IQueryable<FederatedStudyVersion> query, string permitId)
        {
            var lowered = permitId.ToLowerInvariant();
            return query.Where(v => v.PermitId != null && v.PermitId.ToLower() == lowered);
        }

        private static bool IsColumnTag(string key) =>
            key.Equals(FederatedTesProfile.StudyIdTag, StringComparison.OrdinalIgnoreCase)
            || key.Equals(FederatedTesProfile.PermitIdTag, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// A hospital's part as a TES task, without its result's hash or location: a small JSON result could be guessed from
        /// its hash, and TES clients such as DAAMS sit close to the researcher. A hospital's own Agent never needs them.
        /// </summary>
        private static TesTask PartTask(FederatedTask part)
        {
            var task = part.ToTesTask();
            // The signature too: its claims carry the result's hash. The key it was made with (signature_kid) stays.
            foreach (var key in new[] { "result_bucket", "result_key", "result_sha256", "signature" })
            {
                task.Logs?.FirstOrDefault()?.Metadata?.Remove(key);
            }

            return task;
        }

        private static bool TryReadToken(string token, out int start)
        {
            start = 0;
            try
            {
                var text = Encoding.UTF8.GetString(Microsoft.AspNetCore.Authentication.Base64UrlTextEncoder.Decode(token));
                return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out start);
            }
            catch (FormatException)
            {
                return false;
            }
        }

        private static TesView? ParseView(string? view) =>
            string.IsNullOrEmpty(view) ? TesView.MINIMAL
            : Enum.TryParse<TesView>(view, true, out var parsed) && Enum.IsDefined(parsed) ? parsed
            : null;

        private ObjectResult BadView() =>
            Error(StatusCodes.Status400BadRequest, FederatedTaskErrorCodes.InvalidTask,
                $"view must be one of: {string.Join(", ", Enum.GetNames<TesView>())}");

        private static JsonResult TesJson(object value, TesView view) =>
            new(value, TesJsonSerializerSettings[view]) { StatusCode = StatusCodes.Status200OK };

        private static ObjectResult TaskNotFound() =>
            Error(StatusCodes.Status404NotFound, FederatedTaskErrorCodes.TaskNotFound, "task not found");

        private static ObjectResult Error(int status, string code, string message) =>
            new(new FederatedApiError { ErrorCode = code, ErrorMessage = message }) { StatusCode = status };

        private enum TesView
        {
            MINIMAL,
            BASIC,
            FULL
        }
    }
}
