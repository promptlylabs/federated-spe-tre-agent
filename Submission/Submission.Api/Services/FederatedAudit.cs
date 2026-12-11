using System.Security.Claims;
using FiveSafesTes.Core.Models;
using FiveSafesTes.Core.Models.FederatedTasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Submission.Api.Repositories.DbContexts;

namespace Submission.Api.Services
{
    /// <summary>
    /// Audit-log entries for federated studies. Added, not saved: the caller saves the entry in the same save
    /// as the change it records, so there is never an entry without the change or a change without its entry.
    /// Each entry names its actor in its details (<c>"actor"</c>).
    /// </summary>
    public static class FederatedAudit
    {
        /// <summary>The federated study entries, with their wire names.</summary>
        public static readonly IReadOnlyDictionary<LogType, string> Types = new Dictionary<LogType, string>
        {
            [LogType.FederatedStudySubmitted] = "study_submitted",
            [LogType.FederatedStudyCanceled] = "study_canceled",
            [LogType.FederatedStudyHalted] = "study_halted",
            [LogType.FederatedAggregationRetried] = "aggregation_retried",
            [LogType.FederatedPooledResultStored] = "pooled_result_stored",
            [LogType.FederatedCleanupReported] = "cleanup_reported",
            [LogType.FederatedOutcomeDecided] = "outcome_decided",
            [LogType.FederatedAggregationStarted] = "aggregation_started",
            [LogType.FederatedResultRead] = "result_read",
            [LogType.FederatedHospitalResultRead] = "hospital_result_read",
            [LogType.FederatedKeyRegistered] = "key_registered",
            [LogType.FederatedKeyRemoved] = "key_removed",
            [LogType.FederatedReleaseRefused] = "release_refused"
        };

        /// <summary>An entry for a call by a person or DAAMS's client: the actor is the token's user.</summary>
        public static AuditLog Add(ApplicationDbContext db, LogType type, ClaimsPrincipal user, HttpContext? http, object details,
            DateTime? atUtc = null) =>
            Add(db, type, FederatedActor.User(UserName(user) ?? "unknown"), user, http, details, atUtc);

        /// <param name="atUtc">The time of the change the entry records, when the caller stamped the change itself: the
        /// entry then has the same time and comes first in the trail, before the phases it caused. Now otherwise.</param>
        public static AuditLog Add(ApplicationDbContext db, LogType type, FederatedActor actor, ClaimsPrincipal? user, HttpContext? http,
            object details, DateTime? atUtc = null)
        {
            var json = JObject.FromObject(details, JsonSerializer.CreateDefault());
            json["actor"] = JObject.FromObject(actor);
            var entry = new AuditLog
            {
                LogType = type,
                LoggedInUserName = user == null ? null : UserName(user),
                IPaddress = http?.Connection.RemoteIpAddress?.ToString(),
                HistoricFormData = json.ToString(Formatting.None),
                Date = atUtc ?? DateTime.UtcNow
            };
            db.AuditLogs.Add(entry);
            return entry;
        }

        /// <summary>
        /// The version's outcome was decided (or the version stopped) without a person's call: by the orchestrator, or
        /// on the aggregator's report. Call only when the outcome changed.
        /// </summary>
        public static AuditLog OutcomeDecided(ApplicationDbContext db, FederatedStudyVersion version, FederatedActor actor,
            ClaimsPrincipal? user = null, HttpContext? http = null) =>
            Add(db, LogType.FederatedOutcomeDecided, actor, user, http, new
            {
                versionId = version.VersionId, studyId = version.StudyId, version = version.Version,
                outcome = version.Outcome?.ToWire(), outcome_reason = version.OutcomeReason, error_code = version.AggregationErrorCode
            }, version.OutcomeAt);

        /// <summary>
        /// The entry's actor: the stored one, or for an entry from before it was stored: no user is the orchestrator; a
        /// stored pooled result the aggregator's; a clean-up report the hospital in its details; anything else the user.
        /// </summary>
        public static FederatedActor ActorOf(AuditLog entry)
        {
            JObject? details = null;
            try
            {
                details = entry.HistoricFormData == null ? null : JObject.Parse(entry.HistoricFormData);
            }
            catch (JsonException)
            {
                // Unreadable details: fall back on the user below.
            }

            if (details?["actor"] is JObject stored && stored.Value<string>("kind") is { } kind && stored.Value<string>("name") is { } name)
            {
                return new FederatedActor(kind, name);
            }

            if (entry.LogType == LogType.FederatedCleanupReported && details?.Value<string>("tre") is { } tre)
            {
                return FederatedActor.Hospital(tre);
            }

            if (entry.LoggedInUserName is not { } user)
            {
                return FederatedActor.Orchestrator;
            }

            return entry.LogType == LogType.FederatedPooledResultStored ? FederatedActor.Aggregator(user) : FederatedActor.User(user);
        }

        private static string? UserName(ClaimsPrincipal user) => user.FindFirst("preferred_username")?.Value;
    }
}
