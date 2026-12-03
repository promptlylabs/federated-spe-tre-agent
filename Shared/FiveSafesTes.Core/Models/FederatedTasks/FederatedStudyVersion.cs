using System.ComponentModel.DataAnnotations.Schema;

namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>
    /// One submission of a study, numbered per study. It fans out to one <see cref="FederatedTask"/> per hospital (a part).
    /// </summary>
    public class FederatedStudyVersion : BaseModel
    {
        public int Id { get; set; }
        public Guid VersionId { get; set; }
        public string StudyId { get; set; } = string.Empty;

        /// <summary>1 for the first submission of the study, then one more each time.</summary>
        public int Version { get; set; }

        /// <summary>The normalised hospital list as submitted, joined with <c>|</c>.</summary>
        public string Sites { get; set; } = string.Empty;

        public string CodeSha256 { get; set; } = string.Empty;

        /// <summary>The submitted TES task. Written once, at intake: nothing may change it afterwards (init-only).</summary>
        public string TesTaskJson { get; init; } = string.Empty;

        /// <summary>UTC.</summary>
        public DateTime SubmittedAt { get; set; }

        /// <summary>The submitter's preferred_username, from their token at intake.</summary>
        public string? SubmittedBy { get; set; }

        /// <summary>
        /// The submitter's Keycloak subject (the token's sub), from their token at intake: who owns the version. A submitter sees
        /// only its own versions; null (versions from before it was recorded) is the admin's only. SubmittedBy is for display.
        /// </summary>
        public string? SubmitterId { get; set; }

        /// <summary>
        /// When the version's data permit ends (UTC: midnight after its last day in Lisbon), from DAAMS at intake; null when the
        /// permit has no end date. The deadline is never later. A version still open when it passes is stopped, permit_ended.
        /// </summary>
        public DateTime? PermitEndsAt { get; set; }

        /// <summary>The data permit the version runs under (fed.permit_id), active in DAAMS at intake.</summary>
        public string? PermitId { get; set; }

        /// <summary>The researcher behind the version (fed.requested_by), as DAAMS sent it.</summary>
        public string? RequestedBy { get; set; }

        /// <summary>The submitter's fed.request_id, when given; unique, so a repeated submission finds this version.</summary>
        public string? RequestId { get; set; }

        /// <summary>UTC; <see cref="SubmittedAt"/> plus the study timeout configured at intake. Later config changes don't move it.</summary>
        public DateTime DeadlineAt { get; set; }

        /// <summary>Null until the sweep or an admin cancel decides the version (<see cref="FederatedStudyOutcomes.Decide"/>).</summary>
        public FederatedStudyOutcome? Outcome { get; set; }

        /// <summary>One of <see cref="FederatedStudyOutcomeReasons"/>; set with <see cref="Outcome"/>.</summary>
        public string? OutcomeReason { get; set; }

        /// <summary>A sentence for people saying why the version ended.</summary>
        public string? OutcomeMessage { get; set; }

        /// <summary>
        /// Who stopped the version: DAAMS's administrator's name (halted_by_administrator), or "orchestrator"
        /// (canceled_by_orchestrator; the admin's username is in the audit only). Null otherwise.
        /// </summary>
        public string? StoppedBy { get; set; }

        /// <summary>Why DAAMS's administrator halted the version (halted_by_administrator); null otherwise.</summary>
        public string? StopReason { get; set; }

        /// <summary>UTC; when the outcome was set.</summary>
        public DateTime? OutcomeAt { get; set; }

        /// <summary>UTC; when the version became ready for aggregation (reset by an admin retry). The aggregation timeout counts from here.</summary>
        public DateTime? ReadyAt { get; set; }

        /// <summary>UTC; when the aggregator reported that it started pooling.</summary>
        public DateTime? AggregationStartedAt { get; set; }

        /// <summary>Why aggregation failed (outcome <see cref="FederatedStudyOutcome.Failed"/>).</summary>
        public string? AggregationErrorCode { get; set; }

        /// <summary>
        /// The line of analysis.py where the researcher's aggregate() failed, when pooling failed with code_error and the
        /// aggregator knew it; null otherwise. Shown to DAAMS as error_line. A hospital's failure never carries a line.
        /// </summary>
        public int? AggregationErrorLine { get; set; }

        public string? PooledResultBucket { get; set; }
        public string? PooledResultKey { get; set; }

        /// <summary>SHA-256 of the stored pooled result document.</summary>
        public string? PooledResultSha256 { get; set; }

        public virtual List<FederatedTask> Parts { get; set; } = [];

        /// <summary>
        /// Open until there is an outcome; then Canceling while a part is still being cleaned up at its hospital, and Ended
        /// once every part is final. Only an open version blocks a new one. Any query whose result's State is read must
        /// <c>Include(x =&gt; x.Parts)</c>, or a decided version with no parts loaded would wrongly be Ended.
        /// </summary>
        [NotMapped]
        public FederatedStudyVersionState State =>
            Outcome is null ? FederatedStudyVersionState.Open
            : Parts.All(p => FederatedTaskPhases.IsFinal(p.Phase)) ? FederatedStudyVersionState.Ended
            : FederatedStudyVersionState.Canceling;
    }
}
