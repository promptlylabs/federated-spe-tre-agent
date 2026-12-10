using FiveSafesTes.Core.Models.Tes;

namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>
    /// The outcome a TRE Agent reports back to the orchestrator for a federated task.
    /// </summary>
    public class FederatedTaskResultReport
    {
        public string TaskId { get; set; } = string.Empty;
        public TesState State { get; set; }
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }

        /// <summary>Lowercase hex SHA-256 of the dataset file that was read; null when it was never read.</summary>
        public string? DatasetSha256 { get; set; }

        /// <summary>COMPLETE only: the SHA-256 of the plaintext result the reviewer approved; the file sent is its crypt4gh encryption.</summary>
        public string? ResultSha256 { get; set; }

        /// <summary>COMPLETE only: the hospital's signature on the release (<see cref="ReleaseStatement"/>).</summary>
        public string? Signature { get; set; }

        /// <summary>For a CANCELED report: where the task was rejected (input_checks or output_approval).</summary>
        public string? RejectedAt { get; set; }

        /// <summary>Version of the code-scan rule file the task was checked with; null when the scan did not run.</summary>
        public string? ScanRulesVersion { get; set; }

        /// <summary>Lowercase hex SHA-256 of that rule file; null when the scan did not run.</summary>
        public string? ScanRulesSha256 { get; set; }
    }
}
