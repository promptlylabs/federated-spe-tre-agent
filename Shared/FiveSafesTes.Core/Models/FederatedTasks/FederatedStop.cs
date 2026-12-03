namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>
    /// Why and by whom a study version is stopped: its outcome reason (one of <see cref="FederatedStudyOutcomeReasons"/>), the
    /// message for people, and for a named person their name and, for DAAMS's administrator, the reason they gave.
    /// </summary>
    public sealed record FederatedStop(string Reason, string Message, string? StoppedBy = null, string? StopReason = null)
    {
        /// <summary>The researcher, through Lake Admin (a TES cancel by DAAMS's client).</summary>
        public static FederatedStop ByResearcher() =>
            new(FederatedStudyOutcomeReasons.CanceledByResearcher, "the researcher cancelled the study");

        /// <summary>
        /// The orchestrator's own admin (dare-control-admin). Shown as "orchestrator": the admin's username is kept in the audit
        /// entry only, never shown to DAAMS.
        /// </summary>
        public static FederatedStop ByOrchestrator() =>
            new(FederatedStudyOutcomeReasons.CanceledByOrchestrator, "an orchestrator admin cancelled the study", Orchestrator);

        /// <summary>What <c>stopped_by</c> says when the orchestrator's own admin stopped the study.</summary>
        public const string Orchestrator = "orchestrator";

        /// <summary>DAAMS's administrator halted the study, with their name and reason.</summary>
        public static FederatedStop ByAdministrator(string name, string reason) =>
            new(FederatedStudyOutcomeReasons.HaltedByAdministrator, "a DAAMS administrator halted the study", name, reason);

        /// <summary>The study's data permit was revoked (Lake Admin halts it).</summary>
        public static FederatedStop PermitRevoked() =>
            new(FederatedStudyOutcomeReasons.PermitRevoked, "the data permit was revoked; the study was stopped and nothing was pooled");
    }
}
