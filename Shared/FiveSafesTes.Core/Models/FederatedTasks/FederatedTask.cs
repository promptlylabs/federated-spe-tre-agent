using System.ComponentModel.DataAnnotations;
using FiveSafesTes.Core.Models.Tes;
using Newtonsoft.Json;

namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>
    /// A GA4GH TES task queued by the orchestrator for a TRE Agent, with its outcome.
    /// </summary>
    public class FederatedTask : BaseModel
    {
        public int Id { get; set; }
        public Guid TaskId { get; set; }
        public int TreId { get; set; }
        public virtual Tre? Tre { get; set; }

        /// <summary>
        /// The task's <c>tres</c> tag as enqueued (trimmed, lowercased). If the TRE is renamed later, the task no
        /// longer matches its TRE and is not handed to the Agent.
        /// </summary>
        public string TreName { get; set; } = string.Empty;
        public int StudyVersionId { get; set; }
        public virtual FederatedStudyVersion? StudyVersion { get; set; }
        public string StudyId { get; set; } = string.Empty;
        public string Operation { get; set; } = string.Empty;
        public string Dataset { get; set; } = string.Empty;

        /// <summary>
        /// The submitted TES task, Newtonsoft-serialized. Written once, at intake: for a code task it holds the code the
        /// hospital runs, so nothing may change it afterwards (init-only).
        /// </summary>
        public string TesTaskJson { get; init; } = string.Empty;

        public TesState State { get; set; }

        /// <summary>UTC.</summary>
        public DateTime SubmittedAt { get; set; }
        public DateTime? CompletedAt { get; set; }

        /// <summary>Orchestrator bucket holding the result file; null until a result file is stored.</summary>
        [MaxLength(63)]
        public string? ResultBucket { get; set; }

        /// <summary>Object key of the result file in <see cref="ResultBucket"/>.</summary>
        [MaxLength(256)]
        public string? ResultKey { get; set; }

        /// <summary>Lowercase hex SHA-256 of the stored result file.</summary>
        [MaxLength(64)]
        public string? ResultSha256 { get; set; }

        /// <summary>Lowercase hex SHA-256 of the result's ACRO evidence (result.acro as written), when it has one.</summary>
        [MaxLength(64)]
        public string? AcroEvidenceSha256 { get; set; }

        /// <summary>The SHA-256 of the stored file: the crypt4gh ciphertext of the result whose plaintext hash is <see cref="ResultSha256"/>.</summary>
        public string? ResultCiphertextSha256 { get; set; }

        /// <summary>The hospital's signature on its release (a compact JWS, ReleaseStatement) and the key it was signed with.</summary>
        public string? ResultSignature { get; set; }

        public string? ResultSignatureKid { get; set; }

        /// <summary>
        /// The latest clean-up the hospital reported for this task (JSON list of FederatedCleanupItem): [] when there was
        /// nothing to clean, null when it hasn't reported. Earlier reports are in the audit log.
        /// </summary>
        public string? CleanupJson { get; set; }

        /// <summary>When the latest clean-up report was received (UTC).</summary>
        public DateTime? CleanupReportedAt { get; set; }

        /// <summary>
        /// The hospital's n (the result's n), kept when its result arrives so the study's metadata can show it to DAAMS for the
        /// research environment's reviewer, masked below the minimum. Never the hospital's values.
        /// </summary>
        public long? ResultN { get; set; }
        public string? ErrorCode { get; set; }
        public string? ResultErrorMessage { get; set; }

        /// <summary>Lowercase hex SHA-256 of the dataset file the TRE read; null when it was never read.</summary>
        [MaxLength(64)]
        public string? DatasetSha256 { get; set; }

        /// <summary>Version label of the code-scan rules the TRE applied; null when the report did not carry one.</summary>
        [MaxLength(64)]
        public string? ScanRulesVersion { get; set; }

        /// <summary>Lowercase hex SHA-256 of the code-scan rules the TRE applied.</summary>
        [MaxLength(64)]
        public string? ScanRulesSha256 { get; set; }

        /// <summary>The round of the study version this task belongs to (<c>fed.round</c>). Always 1 in the PoC.</summary>
        public int Round { get; set; } = 1;

        /// <summary>Reserved for VER-3.</summary>
        public string? ManifestHash { get; set; }

        /// <summary>Reserved for VER-3.</summary>
        public string? SiteToken { get; set; }

        /// <summary>Reserved for DAAMS.</summary>
        public string? ApprovalReference { get; set; }

        public FederatedTaskPhase Phase { get; set; } = FederatedTaskPhase.Queued;

        public virtual List<FederatedTaskPhaseChange> PhaseChanges { get; set; } = [];

        /// <summary>
        /// Moves the task to a phase without an error (queued, running, waiting, released, canceling or canceled), updating its TES state
        /// and recording the change. Rejections go through <see cref="Reject"/>, failures through <see cref="Fail"/>.
        /// </summary>
        public void MoveTo(FederatedTaskPhase phase, DateTime atUtc, FederatedActor? actor = null)
        {
            if (phase == FederatedTaskPhase.Failed || FederatedTaskPhases.IsRejection(phase))
            {
                throw new ArgumentException($"use {nameof(Reject)} or {nameof(Fail)} for phase {phase}", nameof(phase));
            }

            Record(phase, FederatedTaskPhases.ToTesState(phase), atUtc, null, null, actor);
        }

        /// <summary>
        /// Cancels the task as the phase graph allows: a queued task to canceled at once, a running or waiting task to
        /// canceling until its hospital confirms. Returns what happened; only <see cref="FederatedTaskTransition.Apply"/>
        /// changes the task. A <paramref name="cause"/> is kept on the recorded step only (see
        /// <see cref="FederatedStudyOutcomes.DeadlineCause"/>), never as the task's own error code.
        /// </summary>
        public FederatedTaskTransition RequestCancel(DateTime atUtc, FederatedActor? actor = null, string? cause = null)
        {
            var next = Phase == FederatedTaskPhase.Queued ? FederatedTaskPhase.Canceled : FederatedTaskPhase.Canceling;
            var transition = FederatedTaskPhases.Check(Phase, next);
            if (transition == FederatedTaskTransition.Apply)
            {
                MoveTo(next, atUtc, actor);
                if (cause != null)
                {
                    PhaseChanges[^1].ErrorCode = cause;
                }
            }

            return transition;
        }

        /// <summary>Moves the task to a rejected phase (TES CANCELED) with the reason.</summary>
        public void Reject(FederatedTaskPhase phase, DateTime atUtc, string errorCode, string errorMessage, FederatedActor? actor = null)
        {
            if (!FederatedTaskPhases.IsRejection(phase))
            {
                throw new ArgumentException($"{phase} is not a rejection", nameof(phase));
            }

            Record(phase, FederatedTaskPhases.ToTesState(phase), atUtc, errorCode, errorMessage, actor);
        }

        /// <summary>Moves the task to failed with <paramref name="state"/> (EXECUTOR_ERROR or SYSTEM_ERROR) and the reason.</summary>
        public void Fail(DateTime atUtc, TesState state, string errorCode, string? errorMessage, FederatedActor? actor = null)
        {
            if (state is not (TesState.EXECUTORERROREnum or TesState.SYSTEMERROREnum))
            {
                throw new ArgumentException("a failed task must be EXECUTOR_ERROR or SYSTEM_ERROR", nameof(state));
            }

            Record(FederatedTaskPhase.Failed, state, atUtc, errorCode, errorMessage, actor);
        }

        private void Record(FederatedTaskPhase phase, TesState state, DateTime atUtc, string? errorCode, string? errorMessage,
            FederatedActor? actor)
        {
            Phase = phase;
            State = state;
            if (FederatedTaskPhases.IsFinal(phase))
            {
                CompletedAt = atUtc;
            }

            ErrorCode = errorCode;
            ResultErrorMessage = errorMessage;
            PhaseChanges.Add(new FederatedTaskPhaseChange
            {
                Phase = phase,
                At = atUtc,
                ErrorCode = errorCode,
                ErrorMessage = errorMessage,
                ActorKind = actor?.Kind,
                ActorName = actor?.Name
            });
        }

        /// <summary>
        /// When each phase was first reached, as <c>"&lt;phase&gt;_at"</c> keys with ISO-8601 UTC values, in the order reached.
        /// A phase is recorded once on Postgres, where a failed save rolls back. The in-memory test provider can keep a
        /// row from a save that lost a race, so the first time a phase was reached wins.
        /// </summary>
        public Dictionary<string, string> PhaseTimes()
        {
            var times = new Dictionary<string, string>();
            foreach (var change in PhaseChanges.OrderBy(c => c.At).ThenBy(c => c.Id))
            {
                times.TryAdd(FederatedTaskPhases.ToWire(change.Phase) + "_at",
                    DateTime.SpecifyKind(change.At, DateTimeKind.Utc).ToString("O"));
            }

            return times;
        }

        public TesTask ToTesTask()
        {
            var task = JsonConvert.DeserializeObject<TesTask>(TesTaskJson) ?? new TesTask();
            task.Id = TaskId.ToString();
            task.State = State;
            task.CreationTime = AsUtc(SubmittedAt);

            var metadata = new Dictionary<string, string> { ["phase"] = FederatedTaskPhases.ToWire(Phase) };
            foreach (var (key, at) in PhaseTimes())
            {
                metadata[key] = at;
            }

            var runningAt = PhaseChanges.Where(c => c.Phase == FederatedTaskPhase.Running).Select(c => (DateTime?)c.At).Min();
            DateTime? finalAt = FederatedTaskPhases.IsFinal(Phase)
                ? PhaseChanges.Where(c => c.Phase == Phase).Select(c => (DateTime?)c.At).Min()
                : null;

            if (Phase == FederatedTaskPhase.Released)
            {
                metadata["result_bucket"] = ResultBucket ?? "";
                metadata["result_key"] = ResultKey ?? "";
                // The stored file's hash, never the plaintext's: a small result could be guessed from it.
                metadata["result_ciphertext_sha256"] = ResultCiphertextSha256 ?? "";
                if (ResultSignatureKid is not null)
                {
                    // The hospital's signature on its release and its key (docs/node-contract.md: verifying a result).
                    metadata["signature"] = ResultSignature ?? "";
                    metadata["signature_kid"] = ResultSignatureKid;
                }
            }
            else if (Phase == FederatedTaskPhase.Failed || FederatedTaskPhases.IsRejection(Phase))
            {
                metadata["error_code"] = ErrorCode ?? "";
                metadata["error_message"] = ResultErrorMessage ?? "";
            }

            if (DatasetSha256 is not null)
            {
                metadata["dataset_sha256"] = DatasetSha256;
            }

            if (ScanRulesVersion is not null)
            {
                metadata["scan_rules_version"] = ScanRulesVersion;
            }

            if (ScanRulesSha256 is not null)
            {
                metadata["scan_rules_sha256"] = ScanRulesSha256;
            }

            metadata["round"] = Round.ToString(System.Globalization.CultureInfo.InvariantCulture);

            task.Logs =
            [
                new TesTaskLog
                {
                    StartTime = runningAt is { } started ? AsUtc(started) : null,
                    EndTime = finalAt is { } ended ? AsUtc(ended) : null,
                    Metadata = metadata
                }
            ];

            return task;
        }

        private static DateTimeOffset AsUtc(DateTime value) =>
            new(DateTime.SpecifyKind(value, DateTimeKind.Utc), TimeSpan.Zero);
    }
}
