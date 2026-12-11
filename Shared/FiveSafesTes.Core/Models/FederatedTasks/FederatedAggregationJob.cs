namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>
    /// A study version ready for aggregation, as Submission hands it to the aggregator. <see cref="ResultsJson"/> is a
    /// JSON array of each released hospital's <c>result.value</c>, in <c>fed.sites</c> order, read back from the stored
    /// files after their hashes were checked. It carries no hospital names or task IDs: aggregate() sees values only.
    /// </summary>
    public sealed class FederatedAggregationJob
    {
        public Guid VersionId { get; set; }
        public string StudyId { get; set; } = string.Empty;
        public int Version { get; set; }

        /// <summary>The TES task as submitted. The aggregator takes the code from it and checks its hash.</summary>
        public string TesTaskJson { get; set; } = string.Empty;

        public string CodeSha256 { get; set; } = string.Empty;
        /// <summary>
        /// The released hospitals' results, in fed.sites order, each encrypted to the aggregator's key (crypt4gh) with the
        /// hash its reviewer approved. Only the aggregator can read them.
        /// </summary>
        public List<FederatedEncryptedResult> Results { get; set; } = [];

        /// <summary>Built by the aggregator from the decrypted results (each result.value, in order); not sent by Submission.</summary>
        public string ResultsJson { get; set; } = "[]";

        /// <summary>
        /// Each released hospital's <c>result.acro</c> (ACRO evidence), or null for a hospital without, as a JSON array in
        /// the same order as <see cref="ResultsJson"/>. The aggregator pools it itself; aggregate() never sees it.
        /// </summary>
        public string EvidenceJson { get; set; } = "[]";
    }

    /// <summary>
    /// What the aggregator reports for a version: phase running, aggregated (with the pooled file) or failed (with a code).
    /// <paramref name="ErrorLine"/>, for code_error only, is the line of the researcher's file that failed: a number, so no
    /// text from the code reaches Submission.
    /// </summary>
    public sealed record FederatedAggregationReport(string VersionId, string Phase, string? ErrorCode, int? ErrorLine = null,
        IReadOnlyList<FederatedHospitalFigures>? Hospitals = null);

    /// <summary>One hospital's released result as the orchestrator holds it: ciphertext, and what identifies and checks it.</summary>
    public sealed class FederatedEncryptedResult
    {
        public Guid TaskId { get; set; }
        public string Tre { get; set; } = string.Empty;
        public string Operation { get; set; } = string.Empty;
        public string Dataset { get; set; } = string.Empty;
        public string CiphertextBase64 { get; set; } = string.Empty;

        /// <summary>The plaintext's SHA-256, the one the hospital's reviewer approved.</summary>
        public string ResultSha256 { get; set; } = string.Empty;

        /// <summary>The hospital's signature on the release (ReleaseStatement) and the key it was made with.</summary>
        public string? Signature { get; set; }

        public string? SignatureKid { get; set; }

        /// <summary>That key's public JWK, from the registry's history (it may have been removed since).</summary>
        public string? KeyJwk { get; set; }

        /// <summary>True when the key was removed as compromised: nothing it signed is trusted any more.</summary>
        public bool KeyCompromised { get; set; }
    }

    /// <summary>What the aggregator read from one hospital's result, for Submission: the n and the hashes it can't read itself.</summary>
    public sealed class FederatedHospitalFigures
    {
        [Newtonsoft.Json.JsonProperty("task_id")] public Guid TaskId { get; set; }
        [Newtonsoft.Json.JsonProperty("n")] public long N { get; set; }
        [Newtonsoft.Json.JsonProperty("dataset_sha256")] public string? DatasetSha256 { get; set; }
        [Newtonsoft.Json.JsonProperty("acro_evidence_sha256")] public string? AcroEvidenceSha256 { get; set; }
    }

    /// <summary>The phases and form fields of an aggregation report (multipart/form-data, file part <c>result</c>).</summary>
    public static class FederatedAggregationPhases
    {
        public const string Running = "running";
        public const string Aggregated = "aggregated";
        public const string Failed = "failed";

        public const string VersionIdField = "VersionId";
        public const string PhaseField = "Phase";
        public const string ErrorCodeField = "ErrorCode";
        public const string ErrorLineField = "ErrorLine";

        /// <summary>JSON array of <see cref="FederatedHospitalFigures"/>: what the aggregator read from each hospital's result.</summary>
        public const string HospitalsField = "HospitalsJson";

        /// <summary>The codes an aggregation may fail with; a report with any other is refused.</summary>
        public static readonly IReadOnlySet<string> FailureCodes = new HashSet<string>
        {
            FederatedTaskErrorCodes.InvalidTask, FederatedTaskErrorCodes.ImageNotApproved, FederatedTaskErrorCodes.UnsafeCode,
            FederatedTaskErrorCodes.CodeError,
            FederatedTaskErrorCodes.InvalidResult, FederatedTaskErrorCodes.ResultTooLarge, FederatedTaskErrorCodes.Timeout,
            FederatedTaskErrorCodes.OutOfMemory, FederatedTaskErrorCodes.RunFailed, FederatedTaskErrorCodes.InternalError,
            FederatedTaskErrorCodes.SmallNumbers, FederatedTaskErrorCodes.ResultUnreadable, FederatedTaskErrorCodes.InvalidSignature
        };
    }
}
