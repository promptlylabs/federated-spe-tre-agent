using Newtonsoft.Json;

namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>
    /// How a study version's result was produced, for admins: who submitted what, each hospital's phases with their times
    /// and codes, each released result's hash, the pooling and the pooled result's hash, or why there is none. Reviewer
    /// names are not here: they stay in each hospital's review record. Plain JSON, not TES.
    /// </summary>
    [JsonObject(IsReference = false)]
    public sealed class FederatedStudyAuditView
    {
        [JsonProperty("study_id")] public string StudyId { get; set; } = "";
        [JsonProperty("version")] public int Version { get; set; }
        [JsonProperty("version_id")] public Guid VersionId { get; set; }
        [JsonProperty("submitted_by")] public string? SubmittedBy { get; set; }
        [JsonProperty("permit_id")] public string? PermitId { get; set; }
        [JsonProperty("requested_by")] public string? RequestedBy { get; set; }
        [JsonProperty("submitted_at")] public DateTime SubmittedAt { get; set; }
        [JsonProperty("code_sha256")] public string CodeSha256 { get; set; } = "";
        [JsonProperty("deadline_at")] public DateTime DeadlineAt { get; set; }
        [JsonProperty("outcome")] public string? Outcome { get; set; }
        [JsonProperty("outcome_reason")] public string? OutcomeReason { get; set; }
        /// <summary>Who stopped the version and why, when a named person did (see FederatedStudyVersion.StoppedBy).</summary>
        [JsonProperty("stopped_by")] public string? StoppedBy { get; set; }
        [JsonProperty("stop_reason")] public string? StopReason { get; set; }
        [JsonProperty("outcome_message")] public string? OutcomeMessage { get; set; }
        [JsonProperty("outcome_at")] public DateTime? OutcomeAt { get; set; }
        [JsonProperty("ready_at")] public DateTime? ReadyAt { get; set; }
        [JsonProperty("aggregation_started_at")] public DateTime? AggregationStartedAt { get; set; }
        [JsonProperty("aggregation_error_code")] public string? AggregationErrorCode { get; set; }

        /// <summary>Null when there is no pooled result; outcome and outcome_reason say why.</summary>
        [JsonProperty("result_sha256")] public string? PooledResultSha256 { get; set; }

        [JsonProperty("hospitals")] public List<FederatedHospitalAudit> Hospitals { get; set; } = [];

        /// <summary>
        /// The version's audit-log entries, oldest first: submitted, cancelled, aggregation retried (with the failure it
        /// followed), pooled result stored. A retried aggregation stays visible here after the version's fields move on.
        /// </summary>
        [JsonProperty("audit_log")] public List<FederatedAuditLogEntry> Log { get; set; } = [];

        /// <summary>Everything that happened to the version, in time order: the audit entries and every hospital's phase changes.</summary>
        [JsonProperty("trail")] public List<FederatedTrailItem> Trail { get; set; } = [];
    }

    [JsonObject(IsReference = false)]
    public sealed class FederatedAuditLogEntry
    {
        /// <summary>The entry type: one of the wire names in FederatedAudit.Types (study_submitted, outcome_decided, result_read…).</summary>
        [JsonProperty("type")] public string Type { get; set; } = "";
        [JsonProperty("user")] public string? User { get; set; }
        [JsonProperty("at")] public DateTime At { get; set; }

        /// <summary>The entry's JSON details (version, study, and the pooled hash or the failure a retry followed).</summary>
        [JsonProperty("details")] public string? Details { get; set; }

        /// <summary>Who did it: a user, a hospital, the orchestrator or the aggregator.</summary>
        [JsonProperty("actor")] public FederatedActor? Actor { get; set; }
    }

    [JsonObject(IsReference = false)]
    public sealed class FederatedHospitalAudit
    {
        [JsonProperty("tre")] public string Tre { get; set; } = "";
        [JsonProperty("task_id")] public Guid TaskId { get; set; }
        [JsonProperty("phases")] public List<FederatedPhaseAudit> Phases { get; set; } = [];

        /// <summary>
        /// The hash of the file the hospital released (its result encrypted to the aggregator), when it released one: the
        /// file name of its released-key. Never the plaintext's hash, nor its ACRO evidence's: a small result could be guessed from them.
        /// </summary>
        [JsonProperty("result_ciphertext_sha256")] public string? ResultCiphertextSha256 { get; set; }
        /// <summary>Whether its result went into the study's result (pooled, or released on its own for one hospital).</summary>
        [JsonProperty("contributed")] public bool Contributed { get; set; }
        /// <summary>
        /// Why not, when it didn't: rejected_by_input_checks, rejected_at_output_approval, failed, timed_out, canceled,
        /// no_pooled_result (it released, but the version ended without a result) or not_finished (no outcome yet).
        /// </summary>
        [JsonProperty("not_contributed_reason", NullValueHandling = NullValueHandling.Ignore)] public string? NotContributedReason { get; set; }

        /// <summary>
        /// The hospital's signature on its release (a compact JWS over the ciphertext's and the dataset's hashes, never the
        /// plaintext's; docs/node-contract.md), the key it was made with and that key's fingerprint, and when and why the key
        /// was removed, if it was (a key removed as compromised: results it signed before then are for the reader to judge).
        /// Absent without a release.
        /// </summary>
        [JsonProperty("signature", NullValueHandling = NullValueHandling.Ignore)] public string? Signature { get; set; }
        [JsonProperty("signature_kid", NullValueHandling = NullValueHandling.Ignore)] public string? SignatureKid { get; set; }
        [JsonProperty("key_fingerprint", NullValueHandling = NullValueHandling.Ignore)] public string? KeyFingerprint { get; set; }
        [JsonProperty("key_removed_at", NullValueHandling = NullValueHandling.Ignore)] public DateTime? KeyRemovedAt { get; set; }
        [JsonProperty("key_removal_reason", NullValueHandling = NullValueHandling.Ignore)] public string? KeyRemovalReason { get; set; }

        /// <summary>
        /// What the hospital reported it deleted or kept after the task (its latest report): [] for nothing to clean,
        /// absent when it hasn't reported (an Agent not yet updated, or a report still on its way).
        /// </summary>
        [JsonProperty("cleanup", NullValueHandling = NullValueHandling.Ignore)] public List<FederatedCleanupItem>? Cleanup { get; set; }
    }

    [JsonObject(IsReference = false)]
    /// <summary>
    /// One item of a version's trail: an audit entry (its type and details) or a hospital's phase change
    /// (<c>phase_changed</c>, with the hospital, the task, the phase and its error), with when and who.
    /// </summary>
    public sealed class FederatedTrailItem
    {
        [JsonProperty("at")] public DateTime At { get; set; }
        [JsonProperty("type")] public string Type { get; set; } = "";
        [JsonProperty("actor")] public FederatedActor Actor { get; set; } = FederatedActor.Orchestrator;
        [JsonProperty("details", NullValueHandling = NullValueHandling.Ignore)] public string? Details { get; set; }
        [JsonProperty("tre", NullValueHandling = NullValueHandling.Ignore)] public string? Tre { get; set; }
        [JsonProperty("task_id", NullValueHandling = NullValueHandling.Ignore)] public Guid? TaskId { get; set; }
        [JsonProperty("phase", NullValueHandling = NullValueHandling.Ignore)] public string? Phase { get; set; }
        [JsonProperty("error_code", NullValueHandling = NullValueHandling.Ignore)] public string? ErrorCode { get; set; }
        [JsonProperty("error_message", NullValueHandling = NullValueHandling.Ignore)] public string? ErrorMessage { get; set; }
    }

    public sealed class FederatedPhaseAudit
    {
        [JsonProperty("phase")] public string Phase { get; set; } = "";
        [JsonProperty("at")] public DateTime At { get; set; }
        [JsonProperty("error_code", NullValueHandling = NullValueHandling.Ignore)] public string? ErrorCode { get; set; }

        /// <summary>The reason: the reviewer's for a rejection at output approval, otherwise the Agent's or Submission's message.</summary>
        [JsonProperty("error_message", NullValueHandling = NullValueHandling.Ignore)] public string? ErrorMessage { get; set; }

        /// <summary>Who made the change: the hospital for what it reports, a user or the orchestrator for a cancel or a rename.</summary>
        [JsonProperty("actor")] public FederatedActor? Actor { get; set; }
    }
}
