using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;
using Newtonsoft.Json;
using Submission.Api.Models;

namespace Submission.Api.Services
{
    /// <summary>The wire view of a study version, and cancelling one.</summary>
    public static class FederatedStudyVersions
    {
        /// <summary>
        /// The version with one entry per part, in <see cref="FederatedStudyVersion.Sites"/> order. The parts and their
        /// phase changes must be loaded. No result content is ever included, only the result's hash.
        /// </summary>
        public static FederatedStudyVersionView ToView(FederatedStudyVersion version)
        {
            var sites = version.Sites.Split('|').ToList();
            return new FederatedStudyVersionView
            {
                StudyId = version.StudyId,
                Version = version.Version,
                VersionId = version.VersionId,
                SubmittedAt = DateTime.SpecifyKind(version.SubmittedAt, DateTimeKind.Utc),
                PermitId = version.PermitId,
                RequestedBy = version.RequestedBy,
                CodeSha256 = version.CodeSha256,
                State = version.State.ToWire(),
                Outcome = version.Outcome?.ToWire(),
                OutcomeReason = version.OutcomeReason,
                OutcomeMessage = version.OutcomeMessage,
                OutcomeAt = Utc(version.OutcomeAt),
                DeadlineAt = DateTime.SpecifyKind(version.DeadlineAt, DateTimeKind.Utc),
                // A person's stop only (researcher, DAAMS's administrator, orchestrator admin): not a permit revoked or ended.
                CanceledAt = version.Outcome == FederatedStudyOutcome.Canceled && version.OutcomeReason is { } reason
                    && FederatedStudyOutcomeReasons.StoppedByAPerson.Contains(reason)
                    ? Utc(version.OutcomeAt) : null,
                StoppedBy = version.StoppedBy,
                StopReason = version.StopReason,
                ReadyAt = Utc(version.ReadyAt),
                AggregationStartedAt = Utc(version.AggregationStartedAt),
                AggregationErrorCode = version.AggregationErrorCode,
                PooledResultSha256 = version.PooledResultSha256,
                Hospitals = version.Parts
                    .OrderBy(p => sites.IndexOf(p.TreName))
                    .Select(p => new FederatedHospitalView
                    {
                        Tre = p.TreName,
                        TaskId = p.TaskId,
                        Phase = FederatedTaskPhases.ToWire(p.Phase),
                        State = p.State,
                        Times = p.PhaseTimes(),
                        ErrorCode = p.Phase == FederatedTaskPhase.Failed || FederatedTaskPhases.IsRejection(p.Phase) ? p.ErrorCode : null,
                        ResultSha256 = p.Phase == FederatedTaskPhase.Released ? p.ResultSha256 : null,
                        ScanRulesVersion = p.ScanRulesVersion,
                        ScanRulesSha256 = p.ScanRulesSha256
                    })
                    .ToList()
            };
        }

        /// <summary>
        /// Failures of the researcher's code: EXECUTOR_ERROR. Any other aggregation failure (the task, the image, the run,
        /// the platform) is SYSTEM_ERROR.
        /// </summary>
        private static readonly HashSet<string> ResearcherCodeFailures =
        [
            FederatedTaskErrorCodes.CodeError, FederatedTaskErrorCodes.InvalidResult, FederatedTaskErrorCodes.ResultTooLarge,
            FederatedTaskErrorCodes.Timeout, FederatedTaskErrorCodes.OutOfMemory, FederatedTaskErrorCodes.UnsafeCode,
            FederatedTaskErrorCodes.SmallNumbers
        ];

        /// <summary>
        /// The version as one GA4GH TES task, for TES clients such as DAAMS: the task as submitted, a standard TES state
        /// (docs/federated-tasks.md, "Reading a study") and, in metadata, the outcome and each hospital's task id and phase in
        /// fed.sites order. The parts must be loaded. Never any result content: only the pooled result's hash.
        /// </summary>
        /// <param name="smallNumberMinimum">A released hospital's n below it is shown as "&lt;minimum" (FederatedTaskSettings:SmallNumberMinimum).</param>
        public static TesTask ToTesTask(FederatedStudyVersion version, int smallNumberMinimum = FederatedTaskSettings.DefaultSmallNumberMinimum)
        {
            var task = (string.IsNullOrEmpty(version.TesTaskJson) ? null : JsonConvert.DeserializeObject<TesTask>(version.TesTaskJson)) ?? new TesTask();
            task.Id = version.VersionId.ToString();
            task.State = TesStateOf(version);
            task.CreationTime = DateTime.SpecifyKind(version.SubmittedAt, DateTimeKind.Utc);

            var metadata = new Dictionary<string, string>
            {
                ["study_id"] = version.StudyId,
                ["version"] = version.Version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["version_state"] = version.State.ToWire(),
                ["deadline_at"] = DateTime.SpecifyKind(version.DeadlineAt, DateTimeKind.Utc).ToString("O")
            };
            Add(metadata, "permit_ends_at", Utc(version.PermitEndsAt)?.ToString("O"));
            Add(metadata, "outcome", version.Outcome?.ToWire());
            Add(metadata, "outcome_reason", version.OutcomeReason);
            Add(metadata, "outcome_message", version.OutcomeMessage);
            Add(metadata, "stopped_by", version.StoppedBy);
            Add(metadata, "stop_reason", version.StopReason);
            Add(metadata, "outcome_at", Utc(version.OutcomeAt)?.ToString("O"));
            Add(metadata, "error_code", version.Outcome == FederatedStudyOutcome.Failed ? version.AggregationErrorCode : null);
            // The line of analysis.py where aggregate() failed, so DAAMS can show it in its own words.
            Add(metadata, "error_line", version.Outcome == FederatedStudyOutcome.Failed
                ? version.AggregationErrorLine?.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
            Add(metadata, "result_sha256", version.PooledResultSha256);
            var sites = version.Sites.Split('|').ToList();
            // The stored result's notes, by code, from the same list the pooled file carries (none for one hospital's result).
            Add(metadata, "result_notes", version.PooledResultSha256 is null ? null
                : string.Join(',', FederatedPooledResultDocument.NotesFor(sites.Count).Select(n => n.Code)) is { Length: > 0 } codes ? codes : null);
            // Only once the version has an outcome, when no other hospital can release: a figure shown earlier could be masked
            // by a later release, and subtracting it from the pooled n would undo the masking.
            var shownN = version.Outcome is null
                ? new Dictionary<FederatedTask, string>()
                : HospitalN(version.Parts.OrderBy(p => sites.IndexOf(p.TreName)).ToList(), smallNumberMinimum);
            foreach (var part in version.Parts.OrderBy(p => sites.IndexOf(p.TreName)))
            {
                metadata[$"hospital.{part.TreName}.task_id"] = part.TaskId.ToString();
                metadata[$"hospital.{part.TreName}.phase"] = FederatedTaskPhases.ToWire(part.Phase);
                if (shownN.TryGetValue(part, out var n))
                {
                    metadata[$"hospital.{part.TreName}.n"] = n;
                }
            }

            task.Logs = [new TesTaskLog { Metadata = metadata }];
            return task;
        }

        private static TesState TesStateOf(FederatedStudyVersion version) => version.State switch
        {
            FederatedStudyVersionState.Open => TesState.RUNNINGEnum,
            FederatedStudyVersionState.Canceling => TesState.CANCELINGEnum,
            _ => version.Outcome switch
            {
                FederatedStudyOutcome.ReadyForAggregation => TesState.RUNNINGEnum,
                FederatedStudyOutcome.Aggregated => TesState.COMPLETEEnum,
                FederatedStudyOutcome.Failed when version.AggregationErrorCode is { } code && ResearcherCodeFailures.Contains(code) => TesState.EXECUTORERROREnum,
                FederatedStudyOutcome.Failed => TesState.SYSTEMERROREnum,
                _ => TesState.CANCELEDEnum
            }
        };

        private static void Add(Dictionary<string, string> metadata, string key, string? value)
        {
            if (!string.IsNullOrEmpty(value)) metadata[key] = value;
        }

        /// <summary>
        /// Gives the version the canceled outcome and asks every unfinished part to cancel: a queued part is cancelled at
        /// once, a running or waiting one waits in canceling until its hospital confirms. Nothing is saved here.
        /// </summary>
        public static void RequestCancel(FederatedStudyVersion version, DateTime atUtc, FederatedStop stop)
        {
            version.Outcome = FederatedStudyOutcome.Canceled;
            version.OutcomeReason = stop.Reason;
            version.OutcomeMessage = stop.Message;
            version.StoppedBy = stop.StoppedBy;
            version.StopReason = stop.StopReason;
            version.OutcomeAt = atUtc;
            foreach (var part in version.Parts)
            {
                part.RequestCancel(atUtc);
            }
        }

        /// <summary>
        /// The study-deadline reasons: a part cut off by them timed out, it wasn't cancelled by a person. Read only for parts
        /// cancelled before the deadline cause was recorded on their cancel step (<see cref="FederatedStudyOutcomes.DeadlineCause"/>).
        /// </summary>
        private static readonly HashSet<string> DeadlineReasons =
            [FederatedStudyOutcomeReasons.Timeout, FederatedStudyOutcomeReasons.TimeoutBelowMinimum];

        /// <summary>
        /// Whether a hospital's result went into the version's result, and why not: a released part contributed only to a version
        /// whose result is stored (result_ready); otherwise its final phase, a run timeout or the study's deadline says why.
        /// </summary>
        private static (bool Contributed, string? Reason) Contribution(FederatedTask part, FederatedStudyVersion version) =>
            part.Phase switch
            {
                FederatedTaskPhase.Released when version.Outcome == FederatedStudyOutcome.Aggregated => (true, null),
                FederatedTaskPhase.Released when version.Outcome is null or FederatedStudyOutcome.ReadyForAggregation => (false, "not_finished"),
                FederatedTaskPhase.Released => (false, "no_pooled_result"),
                FederatedTaskPhase.RejectedByInputChecks => (false, "rejected_by_input_checks"),
                FederatedTaskPhase.RejectedAtOutputApproval => (false, "rejected_at_output_approval"),
                FederatedTaskPhase.Failed when part.ErrorCode == FederatedTaskErrorCodes.Timeout => (false, "timed_out"),
                FederatedTaskPhase.Failed => (false, "failed"),
                // Cancelled, or still stopping in a version that has its outcome (its hospital hasn't confirmed yet).
                FederatedTaskPhase.Canceled or FederatedTaskPhase.Canceling when version.Outcome is not null =>
                    part.PhaseChanges.Any(c => c.ErrorCode == FederatedStudyOutcomes.DeadlineCause)
                    || version.OutcomeReason is { } reason && DeadlineReasons.Contains(reason)
                        ? (false, "timed_out") : (false, "canceled"),
                _ => (false, "not_finished")
            };

        /// <summary>The audit trail of a version. The parts and their phase changes must be loaded.</summary>
        public static FederatedStudyAuditView ToAudit(FederatedStudyVersion version)
        {
            var sites = version.Sites.Split('|').ToList();
            return new FederatedStudyAuditView
            {
                StudyId = version.StudyId,
                Version = version.Version,
                VersionId = version.VersionId,
                SubmittedBy = version.SubmittedBy,
                PermitId = version.PermitId,
                RequestedBy = version.RequestedBy,
                SubmittedAt = DateTime.SpecifyKind(version.SubmittedAt, DateTimeKind.Utc),
                CodeSha256 = version.CodeSha256,
                DeadlineAt = DateTime.SpecifyKind(version.DeadlineAt, DateTimeKind.Utc),
                Outcome = version.Outcome?.ToWire(),
                OutcomeReason = version.OutcomeReason,
                StoppedBy = version.StoppedBy,
                StopReason = version.StopReason,
                OutcomeMessage = version.OutcomeMessage,
                OutcomeAt = Utc(version.OutcomeAt),
                ReadyAt = Utc(version.ReadyAt),
                AggregationStartedAt = Utc(version.AggregationStartedAt),
                AggregationErrorCode = version.AggregationErrorCode,
                PooledResultSha256 = version.PooledResultSha256,
                Hospitals = version.Parts
                    .OrderBy(p => sites.IndexOf(p.TreName))
                    .Select(p =>
                    {
                        var (contributed, reason) = Contribution(p, version);
                        return new FederatedHospitalAudit
                        {
                        Tre = p.TreName,
                        TaskId = p.TaskId,
                        Phases = p.PhaseChanges.OrderBy(c => c.At).ThenBy(c => c.Id)
                            .Select(c => new FederatedPhaseAudit
                            {
                                Phase = FederatedTaskPhases.ToWire(c.Phase),
                                At = DateTime.SpecifyKind(c.At, DateTimeKind.Utc),
                                ErrorCode = c.ErrorCode
                            })
                            .ToList(),
                        ResultSha256 = p.Phase == FederatedTaskPhase.Released ? p.ResultSha256 : null,
                        AcroEvidenceSha256 = p.Phase == FederatedTaskPhase.Released ? p.AcroEvidenceSha256 : null,
                        Contributed = contributed,
                        NotContributedReason = reason
                        };
                    })
                    .ToList()
            };
        }

        /// <summary>Shown when a hospital's n is hidden so that a small one can't be worked out by subtraction.</summary>
        public const string MaskedN = "masked";

        /// <summary>
        /// For the SPMS reviewer: how many people each released hospital's result is based on. Never the hospital's values, and
        /// never to reach the researcher. A count below the minimum is shown as "&lt;minimum". The pooled result's n is the sum
        /// of the released ones, so when exactly one is below the minimum the next-smallest is hidden too ("masked"):
        /// subtraction then gives only the sum of two (secondary suppression). Parts in fed.sites order; ties go to the first.
        /// </summary>
        private static Dictionary<FederatedTask, string> HospitalN(IReadOnlyList<FederatedTask> parts, int smallNumberMinimum)
        {
            var minimum = Math.Max(1, smallNumberMinimum);
            var released = parts.Where(p => p.Phase == FederatedTaskPhase.Released && p.ResultN != null).ToList();
            var shown = released.ToDictionary(p => p, p => p.ResultN!.Value < minimum
                ? $"<{minimum}"
                : p.ResultN.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var small = released.Count(p => p.ResultN < minimum);
            if (small == 1 && released.Where(p => p.ResultN >= minimum).OrderBy(p => p.ResultN).FirstOrDefault() is { } next)
            {
                shown[next] = MaskedN;
            }
            return shown;
        }

        private static DateTime? Utc(DateTime? at) => at is { } value ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : null;
    }
}
