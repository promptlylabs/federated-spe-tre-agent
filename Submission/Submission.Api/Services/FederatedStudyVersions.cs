using FiveSafesTes.Core.Models;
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
        public static void RequestCancel(FederatedStudyVersion version, DateTime atUtc, FederatedStop stop, FederatedActor actor)
        {
            version.Outcome = FederatedStudyOutcome.Canceled;
            version.OutcomeReason = stop.Reason;
            version.OutcomeMessage = stop.Message;
            version.StoppedBy = stop.StoppedBy;
            version.StopReason = stop.StopReason;
            version.OutcomeAt = atUtc;
            foreach (var part in version.Parts)
            {
                part.RequestCancel(atUtc, actor);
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

        /// <summary>
        /// A hospital's clean-up items as reported, without the result's hash: it is the plaintext's (of a rejected result
        /// too), from which a small result could be guessed. The dataset copy's hash stays.
        /// </summary>
        private static List<FederatedCleanupItem>? WithoutResultHash(List<FederatedCleanupItem>? items)
        {
            foreach (var item in items ?? [])
            {
                if (item.Item == FederatedCleanupItem.Result)
                {
                    item.Sha256 = null;
                }
            }

            return items;
        }

        /// <summary>
        /// The audit trail of a version. The parts and their phase changes must be loaded; <paramref name="keys"/> holds the
        /// registry's rows for the parts' signing keys, by kid.
        /// </summary>
        public static FederatedStudyAuditView ToAudit(FederatedStudyVersion version, IReadOnlyDictionary<string, FederatedKey>? keys = null)
        {
            FederatedKey? KeyOf(FederatedTask part) =>
                part.Phase == FederatedTaskPhase.Released && part.ResultSignatureKid is { } kid && keys != null && keys.TryGetValue(kid, out var key) ? key : null;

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
                        Signature = p.Phase == FederatedTaskPhase.Released ? p.ResultSignature : null,
                        SignatureKid = p.Phase == FederatedTaskPhase.Released ? p.ResultSignatureKid : null,
                        KeyFingerprint = KeyOf(p)?.Fingerprint,
                        KeyRemovedAt = Utc(KeyOf(p)?.RemovedAt),
                        KeyRemovalReason = KeyOf(p)?.RemovalReason,
                        Tre = p.TreName,
                        TaskId = p.TaskId,
                        Phases = Ordered(p.PhaseChanges)
                            .Select((c, i) => new FederatedPhaseAudit
                            {
                                Phase = FederatedTaskPhases.ToWire(c.Phase),
                                At = DateTime.SpecifyKind(c.At, DateTimeKind.Utc),
                                ErrorCode = c.ErrorCode,
                                ErrorMessage = c.ErrorMessage,
                                Actor = PhaseActor(version, p, c, i == 0 ? null : Ordered(p.PhaseChanges)[i - 1])
                            })
                            .ToList(),
                        ResultCiphertextSha256 = p.Phase == FederatedTaskPhase.Released ? p.ResultCiphertextSha256 : null,
                        Contributed = contributed,
                        NotContributedReason = reason,
                        Cleanup = p.CleanupJson is null ? null : WithoutResultHash(JsonConvert.DeserializeObject<List<FederatedCleanupItem>>(p.CleanupJson))
                        };
                    })
                    .ToList()
            };
        }

        /// <summary>
        /// The version's trail: its audit entries and every hospital's phase changes, merged in time order. At the same
        /// instant an entry comes first; then each kind by id, so every read gives the same order. The parts and their phase
        /// changes must be loaded.
        /// </summary>
        public static List<FederatedTrailItem> Trail(FederatedStudyVersion version, IEnumerable<AuditLog> entries)
        {
            var items = entries.Select(e => (At: DateTime.SpecifyKind(e.Date, DateTimeKind.Utc), Kind: 0, Id: e.Id, Item: new FederatedTrailItem
            {
                At = DateTime.SpecifyKind(e.Date, DateTimeKind.Utc),
                Type = FederatedAudit.Types[e.LogType],
                Actor = FederatedAudit.ActorOf(e),
                Details = e.HistoricFormData
            })).ToList();
            foreach (var part in version.Parts)
            {
                var changes = Ordered(part.PhaseChanges);
                items.AddRange(changes.Select((c, i) => (At: DateTime.SpecifyKind(c.At, DateTimeKind.Utc), Kind: 1, Id: c.Id, Item: new FederatedTrailItem
                {
                    At = DateTime.SpecifyKind(c.At, DateTimeKind.Utc),
                    Type = "phase_changed",
                    Actor = PhaseActor(version, part, c, i == 0 ? null : changes[i - 1]),
                    Tre = part.TreName,
                    TaskId = part.TaskId,
                    Phase = FederatedTaskPhases.ToWire(c.Phase),
                    ErrorCode = c.ErrorCode,
                    ErrorMessage = c.ErrorMessage
                })));
            }

            return items.OrderBy(x => x.At.Ticks).ThenBy(x => x.Kind).ThenBy(x => x.Id).Select(x => x.Item).ToList();
        }

        private static List<FederatedTaskPhaseChange> Ordered(IEnumerable<FederatedTaskPhaseChange> changes) =>
            changes.OrderBy(c => c.At).ThenBy(c => c.Id).ToList();

        /// <summary>
        /// Who made a phase change: the stored actor, or for a row from before it was stored: queued is the submitter's;
        /// canceling, or canceled straight from queued, is the person who stopped the study (stopped_by) or else the
        /// orchestrator; failed with tre_renamed is the orchestrator's; anything else the hospital reported.
        /// </summary>
        public static FederatedActor PhaseActor(FederatedStudyVersion version, FederatedTask part, FederatedTaskPhaseChange change,
            FederatedTaskPhaseChange? previous)
        {
            if (change.ActorKind is { } kind && change.ActorName is { } name)
            {
                return new FederatedActor(kind, name);
            }

            switch (change.Phase)
            {
                case FederatedTaskPhase.Queued:
                    return version.SubmittedBy is { } by ? FederatedActor.User(by) : FederatedActor.Orchestrator;
                case FederatedTaskPhase.Canceling:
                case FederatedTaskPhase.Canceled when previous is null || previous.Phase == FederatedTaskPhase.Queued:
                    return version.StoppedBy is { } stopper && stopper != FederatedStop.Orchestrator
                        ? FederatedActor.User(stopper)
                        : FederatedActor.Orchestrator;
                case FederatedTaskPhase.Failed when change.ErrorCode == FederatedTaskErrorCodes.TreRenamed:
                    return FederatedActor.Orchestrator;
                default:
                    return FederatedActor.Hospital(part.TreName);
            }
        }

        /// <summary>Shown when a hospital's n is hidden so that a small one can't be worked out by subtraction.</summary>
        public const string MaskedN = "masked";

        /// <summary>
        /// For the research environment's reviewer: how many people each released hospital's result is based on. Never the hospital's values, and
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
