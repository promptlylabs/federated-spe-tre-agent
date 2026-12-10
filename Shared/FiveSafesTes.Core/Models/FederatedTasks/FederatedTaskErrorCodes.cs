namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>
    /// Error codes reported back to the orchestrator when a federated task fails.
    /// </summary>
    public static class FederatedTaskErrorCodes
    {
        /// <summary>
        /// Every code the orchestrator and the hospitals can return: the one list DAAMS builds against (docs/federated-tasks.md,
        /// "Error codes"). A new code is a contract change: add it here, to the docs table and to the contract test.
        /// </summary>
        public static IReadOnlyList<string> All { get; } = typeof(FederatedTaskErrorCodes)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();

        /// <summary>Runner: the dataset is larger than the runner's 256 MiB limit.</summary>
        public const string DatasetTooLarge = "dataset_too_large";

        /// <summary>Runner: the dataset's schema.json is not valid.</summary>
        public const string InvalidSchema = "invalid_schema";

        /// <summary>Runner: the dataset does not match its schema.json.</summary>
        public const string SchemaMismatch = "schema_mismatch";

        public const string InvalidTask = "invalid_task";
        public const string InvalidDatasetName = "invalid_dataset_name";
        public const string DatasetNotFound = "dataset_not_found";
        public const string AmbiguousDataset = "ambiguous_dataset";
        public const string InvalidDataset = "invalid_dataset";
        public const string SchemaNotFound = "schema_not_found";
        public const string ImageNotApproved = "image_not_approved";
        public const string UnsafeCode = "unsafe_code";
        public const string InternalError = "internal_error";
        public const string TreRenamed = "tre_renamed";
        public const string InvalidResult = "invalid_result";
        public const string ResultTooLarge = "result_too_large";
        public const string ResultNotFound = "result_not_found";
        public const string StorageUnavailable = "storage_unavailable";
        public const string RejectedByReviewer = "rejected_by_reviewer";
        public const string ResultChangedAfterReview = "result_changed_after_review";
        public const string Timeout = "timeout";
        public const string OutOfMemory = "out_of_memory";
        public const string RunFailed = "run_failed";

        /// <summary>The researcher's code could not be imported, lacks the function, or raised (a runner code).</summary>
        public const string CodeError = "code_error";

        /// <summary>A study version waited longer than AggregationTimeoutMinutes for the aggregator.</summary>
        public const string AggregationTimeout = "aggregation_timeout";

        /// <summary>
        /// Aggregation only: a hospital's released result could not be decrypted with the aggregator's key, or doesn't
        /// match the hash its reviewer approved. Retryable once the aggregator's key is fixed.
        /// </summary>
        public const string ResultUnreadable = "result_unreadable";

        /// <summary>The hospitals' n add up to fewer people than the aggregator's small-number minimum; nothing is pooled.</summary>
        public const string SmallNumbers = "small_numbers";

        /// <summary>Codes that mean the task was rejected by the input checks; every other code is a failure.</summary>
        public static readonly IReadOnlySet<string> InputCheckCodes = new HashSet<string>
        {
            InvalidTask, InvalidDatasetName, DatasetNotFound, AmbiguousDataset, SchemaNotFound, ImageNotApproved, UnsafeCode,
            CodeHashMismatch, CodeTooLarge, InvalidSignature
        };

        // Returned only in API error bodies, never in task metadata.
        public const string TaskNotFound = "task_not_found";
        public const string TaskAlreadyReported = "task_already_reported";
        public const string InvalidTransition = "invalid_transition";
        // Other reports for the same task kept winning the race; the report was not applied and can be sent again.
        public const string TaskBusy = "task_busy";

        /// <summary>The orchestrator cancelled the task; it accepts no result or progress until the hospital confirms.</summary>
        public const string TaskCanceling = "task_canceling";

        /// <summary>A cancel was asked for a task that is already in a final phase.</summary>
        public const string TaskAlreadyFinished = "task_already_finished";

        /// <summary>A new version of a study was submitted while its latest version is still open.</summary>
        public const string StudyVersionOpen = "study_version_open";

        /// <summary>A submission reuses a fed.request_id that was already used for a different submission.</summary>
        public const string RequestIdConflict = "request_id_conflict";

        /// <summary>No version of the study exists.</summary>
        public const string StudyNotFound = "study_not_found";

        /// <summary>Intake: a hospital the study names is not registered in the federation.</summary>
        public const string UnknownHospital = "unknown_hospital";

        /// <summary>The code does not match fed.code_sha256: the file changed after its hash was taken.</summary>
        public const string CodeHashMismatch = "code_hash_mismatch";

        /// <summary>The code is larger than 256 KiB.</summary>
        public const string CodeTooLarge = "code_too_large";

        /// <summary>Intake: a study with more than one hospital has no top-level aggregate(results) to pool their results.</summary>
        public const string AggregateMissing = "aggregate_missing";

        /// <summary>A hospital refused a task whose signature is missing, not trusted, or doesn't match the task (TaskSignature).</summary>
        public const string InvalidSignature = "invalid_signature";

        /// <summary>Key registry only (admin): a key that isn't an EC P-256 public JWK, a wrong fingerprint, an unknown owner or kid, or a bad removal reason.</summary>
        public const string InvalidKey = "invalid_key";

        /// <summary>Intake, 503: the orchestrator could not sign the study's tasks (Vault unreachable or refused); try again later.</summary>
        public const string SigningUnavailable = "signing_unavailable";

        /// <summary>DAAMS doesn't know the study's data permit.</summary>
        public const string PermitMissing = "permit_missing";

        /// <summary>DAAMS reports the study's data permit as expired.</summary>
        public const string PermitExpired = "permit_expired";

        /// <summary>DAAMS reports the study's data permit as revoked.</summary>
        public const string PermitRevoked = "permit_revoked";

        /// <summary>DAAMS reports the study's data permit as active but not started yet (its first day is still to come).</summary>
        public const string PermitNotStarted = "permit_not_started";

        /// <summary>The data permit could not be checked with DAAMS (unreachable, refused the orchestrator, or answered badly); try again later.</summary>
        public const string PermitUnavailable = "permit_unavailable";

        /// <summary>The data permit doesn't cover one of the study's hospitals or datasets, or isn't a federated study's permit.</summary>
        public const string PermitMismatch = "permit_mismatch";
    }
}
