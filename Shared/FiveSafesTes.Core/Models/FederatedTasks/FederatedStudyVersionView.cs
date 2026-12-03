using FiveSafesTes.Core.Models.Tes;
using Newtonsoft.Json;

namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>One submission of a study and how each hospital is getting on with it. Never carries result content.</summary>
    // IsReference = false: the global PreserveReferencesHandling would otherwise add a "$id" key.
    [JsonObject(IsReference = false)]
    public sealed class FederatedStudyVersionView
    {
        [JsonProperty("study_id")]
        public string StudyId { get; set; } = "";

        [JsonProperty("version")]
        public int Version { get; set; }

        [JsonProperty("version_id")]
        public Guid VersionId { get; set; }

        [JsonProperty("submitted_at")]
        public DateTime SubmittedAt { get; set; }

        [JsonProperty("code_sha256")]
        public string CodeSha256 { get; set; } = "";

        /// <summary>open (no outcome yet), canceling (decided, a hospital is still cleaning up) or ended.</summary>
        [JsonProperty("state")]
        public string State { get; set; } = "";

        /// <summary>ready_for_aggregation, incomplete or canceled; null while open.</summary>
        [JsonProperty("outcome")]
        public string? Outcome { get; set; }

        /// <summary>
        /// all_final, timeout, minimum_unreachable, timeout_below_minimum, result_ready's reasons, or for canceled: canceled_by_researcher,
        /// halted_by_administrator, permit_revoked, permit_ended or canceled_by_orchestrator.
        /// </summary>
        [JsonProperty("outcome_reason")]
        public string? OutcomeReason { get; set; }

        /// <summary>Who stopped the version: DAAMS's administrator (halted_by_administrator) or the orchestrator's admin.</summary>
        [JsonProperty("stopped_by")]
        public string? StoppedBy { get; set; }

        /// <summary>Why DAAMS's administrator halted the version.</summary>
        [JsonProperty("stop_reason")]
        public string? StopReason { get; set; }

        [JsonProperty("outcome_message")]
        public string? OutcomeMessage { get; set; }

        [JsonProperty("outcome_at")]
        public DateTime? OutcomeAt { get; set; }

        [JsonProperty("deadline_at")]
        public DateTime DeadlineAt { get; set; }

        [JsonProperty("permit_id")]
        public string? PermitId { get; set; }

        [JsonProperty("requested_by")]
        public string? RequestedBy { get; set; }

        [JsonProperty("ready_at")]
        public DateTime? ReadyAt { get; set; }

        [JsonProperty("aggregation_started_at")]
        public DateTime? AggregationStartedAt { get; set; }

        /// <summary>Why aggregation failed, for outcome failed.</summary>
        [JsonProperty("aggregation_error_code")]
        public string? AggregationErrorCode { get; set; }

        /// <summary>The SHA-256 of the study's stored result (pooled, or one hospital's released as it is).</summary>
        [JsonProperty("result_sha256")]
        public string? PooledResultSha256 { get; set; }

        /// <summary>The outcome's time when an admin cancelled the version.</summary>
        [JsonProperty("canceled_at")]
        public DateTime? CanceledAt { get; set; }

        /// <summary>Every version number of the study, ascending. Only set by GetStudy.</summary>
        [JsonProperty("versions", NullValueHandling = NullValueHandling.Ignore)]
        public int[]? Versions { get; set; }

        [JsonProperty("hospitals")]
        public List<FederatedHospitalView> Hospitals { get; set; } = [];
    }

    [JsonObject(IsReference = false)]
    public sealed class FederatedHospitalView
    {
        [JsonProperty("tre")]
        public string Tre { get; set; } = "";

        [JsonProperty("task_id")]
        public Guid TaskId { get; set; }

        [JsonProperty("phase")]
        public string Phase { get; set; } = "";

        /// <summary>The TES state.</summary>
        [JsonProperty("state")]
        public TesState State { get; set; }

        [JsonProperty("times", IsReference = false)]
        public Dictionary<string, string> Times { get; set; } = [];

        [JsonProperty("error_code", NullValueHandling = NullValueHandling.Ignore)]
        public string? ErrorCode { get; set; }

        [JsonProperty("result_sha256", NullValueHandling = NullValueHandling.Ignore)]
        public string? ResultSha256 { get; set; }

        [JsonProperty("scan_rules_version", NullValueHandling = NullValueHandling.Ignore)]
        public string? ScanRulesVersion { get; set; }

        [JsonProperty("scan_rules_sha256", NullValueHandling = NullValueHandling.Ignore)]
        public string? ScanRulesSha256 { get; set; }
    }
}
