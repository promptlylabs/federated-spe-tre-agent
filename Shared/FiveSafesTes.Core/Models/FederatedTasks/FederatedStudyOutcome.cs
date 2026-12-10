namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>How a study version finished. Plain JSON on the study view, not a TES state.</summary>
    public enum FederatedStudyOutcome
    {
        /// <summary>
        /// Enough hospitals released a result (<see cref="FederatedStudyOutcomeReasons.RequiredReleases"/>: 2, or 1 when the
        /// study names one hospital); the aggregator pools them.
        /// </summary>
        ReadyForAggregation,

        /// <summary>
        /// Fewer hospitals than <see cref="FederatedStudyOutcomeReasons.RequiredReleases"/> released, or could still release, a
        /// result. Nothing is released to researchers.
        /// </summary>
        Incomplete,

        /// <summary>An orchestrator admin cancelled the version.</summary>
        Canceled,

        /// <summary>
        /// The study's result is stored: aggregate() pooled the released results, or, with one hospital, its result was
        /// released as it is. On the wire "result_ready" (stored as "Aggregated", the name from before single-hospital studies).
        /// </summary>
        Aggregated,

        /// <summary>Aggregation failed; <see cref="FederatedStudyVersion.AggregationErrorCode"/> says why. No pooled result.</summary>
        Failed
    }

    public static class FederatedStudyOutcomeReasons
    {
        /// <summary>
        /// A study that names several hospitals is pooled only from at least this many, so a reviewer who approved a result to
        /// be combined never has it released alone.
        /// </summary>
        public const int MinimumHospitals = 2;

        /// <summary>
        /// The released results a version needs: 1 when it names one hospital (its result is released on its own, after the
        /// same checks as a pooled one), otherwise <see cref="MinimumHospitals"/>.
        /// </summary>
        public static int RequiredReleases(int parts) => parts == 1 ? 1 : MinimumHospitals;

        public const string AllFinal = "all_final";
        public const string Timeout = "timeout";
        public const string MinimumUnreachable = "minimum_unreachable";
        public const string TimeoutBelowMinimum = "timeout_below_minimum";
        /// <summary>The researcher cancelled the version, through Lake Admin (a TES cancel by DAAMS's client).</summary>
        public const string CanceledByResearcher = "canceled_by_researcher";

        /// <summary>DAAMS's administrator halted the version, with a name and a reason.</summary>
        public const string HaltedByAdministrator = "halted_by_administrator";

        /// <summary>Lake Admin halted the version because its data permit was revoked.</summary>
        public const string PermitRevoked = "permit_revoked";

        /// <summary>The orchestrator's own admin (orchestrator-admin) cancelled the version.</summary>
        public const string CanceledByOrchestrator = "canceled_by_orchestrator";

        /// <summary>The canceled reasons that mean a person stopped the version (canceled_at is set for these).</summary>
        public static readonly IReadOnlySet<string> StoppedByAPerson = new HashSet<string> { CanceledByResearcher, HaltedByAdministrator, CanceledByOrchestrator };

        /// <summary>The version's data permit ended while it was still open: it was stopped (outcome canceled) and nothing was pooled.</summary>
        public const string PermitEnded = "permit_ended";

        /// <summary>
        /// Aggregation failures an admin may retry: the orchestrator's infrastructure, not the researcher's code, failed.
        /// The same code on the same results and limits would fail again for every other code.
        /// </summary>
        public static readonly IReadOnlySet<string> RetryableAggregationCodes = new HashSet<string>
        {
            FederatedTaskErrorCodes.AggregationTimeout, FederatedTaskErrorCodes.RunFailed, FederatedTaskErrorCodes.InternalError,
            FederatedTaskErrorCodes.ResultUnreadable
        };

        public static string ToWire(this FederatedStudyOutcome outcome) => outcome switch
        {
            FederatedStudyOutcome.ReadyForAggregation => "ready_for_aggregation",
            FederatedStudyOutcome.Incomplete => "incomplete",
            FederatedStudyOutcome.Canceled => "canceled",
            FederatedStudyOutcome.Aggregated => "result_ready",
            FederatedStudyOutcome.Failed => "failed",
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null)
        };
    }
}
