namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>Decides when a study version is finished.</summary>
    public static class FederatedStudyOutcomes
    {
        /// <summary>
        /// Recorded on a part's cancel step (its phase history only, never the part's own error code) when the study's
        /// deadline cancels it, so the audit can say it timed out even after the version is later stopped otherwise.
        /// </summary>
        public const string DeadlineCause = "study_deadline";

        /// <summary>
        /// Sets the version's outcome when it can be decided, and asks every unfinished part to cancel. Only released parts
        /// count, and the version needs <see cref="FederatedStudyOutcomeReasons.RequiredReleases"/> of them (1 for one hospital,
        /// otherwise 2). The version ends incomplete as soon as fewer than that can still release, is ready for aggregation
        /// when every part is final with enough released, and at its deadline is ready with enough released, otherwise
        /// incomplete. The parts must be loaded. Nothing is saved here.
        /// </summary>
        /// <returns>True when an outcome was set; false when the version already had one or must keep waiting.</returns>
        public static bool Decide(FederatedStudyVersion version, DateTime nowUtc)
        {
            if (version.Outcome is not null)
            {
                return false;
            }

            var released = version.Parts.Count(p => p.Phase == FederatedTaskPhase.Released);
            var unfinished = version.Parts.Count(p => !FederatedTaskPhases.IsFinal(p.Phase));
            var parts = version.Parts.Count;
            var minimum = FederatedStudyOutcomeReasons.RequiredReleases(parts);

            (FederatedStudyOutcome Outcome, string Reason, string Message) decision;
            // Once the data permit has ended, nothing more is done under it: the version is stopped and nothing is pooled,
            // even when every part finished, as a hospital may have released just after the end, before this sweep ran.
            if (PermitEnded(version, nowUtc))
            {
                decision = (FederatedStudyOutcome.Canceled, FederatedStudyOutcomeReasons.PermitEnded,
                    "the data permit ended; the study was stopped and nothing was pooled");
            }
            else if (released + unfinished < minimum)
            {
                decision = (FederatedStudyOutcome.Incomplete, FederatedStudyOutcomeReasons.MinimumUnreachable,
                    $"only {released + unfinished} hospital(s) released or can still release a result; a study with {parts} hospital(s) needs at least {minimum}");
            }
            else if (unfinished == 0)
            {
                decision = (FederatedStudyOutcome.ReadyForAggregation, FederatedStudyOutcomeReasons.AllFinal,
                    $"{released} hospitals released a result");
            }
            // Compared on ticks, so the DateTime kind never shifts it: both hold UTC.
            else if (nowUtc.Ticks >= version.DeadlineAt.Ticks)
            {
                decision = released >= minimum
                    ? (FederatedStudyOutcome.ReadyForAggregation, FederatedStudyOutcomeReasons.Timeout,
                        $"the deadline passed with {released} released results; the hospitals still working were cancelled")
                    : (FederatedStudyOutcome.Incomplete, FederatedStudyOutcomeReasons.TimeoutBelowMinimum,
                        $"the deadline passed with {released} released result(s); a study with {parts} hospital(s) needs at least {minimum}");
            }
            else
            {
                return false;
            }

            version.Outcome = decision.Outcome;
            version.OutcomeReason = decision.Reason;
            version.OutcomeMessage = decision.Message;
            version.OutcomeAt = nowUtc;
            if (decision.Outcome == FederatedStudyOutcome.ReadyForAggregation)
            {
                version.ReadyAt = nowUtc;
            }

            var cause = decision.Reason is FederatedStudyOutcomeReasons.Timeout or FederatedStudyOutcomeReasons.TimeoutBelowMinimum
                ? DeadlineCause : null;
            foreach (var part in version.Parts.Where(p => !FederatedTaskPhases.IsFinal(p.Phase)))
            {
                part.RequestCancel(nowUtc, FederatedActor.Orchestrator, cause);
            }

            return true;
        }

        /// <summary>True once the version's data permit has ended: nothing more is done under it.</summary>
        public static bool PermitEnded(FederatedStudyVersion version, DateTime nowUtc) =>
            version.PermitEndsAt is { } permitEnd && nowUtc.Ticks >= permitEnd.Ticks;

        /// <summary>
        /// Stops a version still waiting to be pooled once its data permit has ended: canceled with permit_ended, and
        /// nothing is pooled. Its parts are final or already cancelling. Nothing is saved here.
        /// </summary>
        /// <returns>True when the version was stopped.</returns>
        public static bool EndAtPermitEnd(FederatedStudyVersion version, DateTime nowUtc)
        {
            if (version.Outcome != FederatedStudyOutcome.ReadyForAggregation || !PermitEnded(version, nowUtc))
            {
                return false;
            }

            version.Outcome = FederatedStudyOutcome.Canceled;
            version.OutcomeReason = FederatedStudyOutcomeReasons.PermitEnded;
            version.OutcomeMessage = "the data permit ended before the results were pooled; nothing was pooled";
            version.OutcomeAt = nowUtc;
            return true;
        }

        /// <summary>
        /// Fails a version that has waited <paramref name="timeoutMinutes"/> since it became ready for aggregation, so an
        /// aggregator that is down or misconfigured can't leave it waiting for ever. An admin can retry it.
        /// </summary>
        /// <returns>True when the version was failed.</returns>
        public static bool TimeOutAggregation(FederatedStudyVersion version, DateTime nowUtc, int timeoutMinutes)
        {
            if (version.Outcome != FederatedStudyOutcome.ReadyForAggregation || version.ReadyAt is not { } readyAt
                || nowUtc.Ticks < readyAt.AddMinutes(timeoutMinutes).Ticks)
            {
                return false;
            }

            Fail(version, nowUtc, FederatedTaskErrorCodes.AggregationTimeout,
                $"the orchestrator did not pool the results within {timeoutMinutes} minutes; an admin can retry");
            return true;
        }

        /// <summary>
        /// Ends aggregation as failed with <paramref name="code"/>, and <paramref name="line"/> when aggregate() failed at a known
        /// line of analysis.py. No pooled result. Nothing is saved here.
        /// </summary>
        public static void Fail(FederatedStudyVersion version, DateTime nowUtc, string code, string message, int? line = null)
        {
            version.Outcome = FederatedStudyOutcome.Failed;
            version.AggregationErrorCode = code;
            version.AggregationErrorLine = line;
            version.OutcomeMessage = message;
            version.OutcomeAt = nowUtc;
        }

        /// <summary>Records the stored pooled result. Nothing is saved here.</summary>
        public static void Aggregate(FederatedStudyVersion version, DateTime nowUtc, string bucket, string key, string sha256)
        {
            version.Outcome = FederatedStudyOutcome.Aggregated;
            version.PooledResultBucket = bucket;
            version.PooledResultKey = key;
            version.PooledResultSha256 = sha256;
            version.OutcomeMessage = "the hospitals' results were pooled";
            version.OutcomeAt = nowUtc;
        }
    }
}
