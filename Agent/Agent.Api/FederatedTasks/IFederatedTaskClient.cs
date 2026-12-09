using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;

namespace Agent.Api.FederatedTasks
{
    /// <summary>
    /// Talks to the Submission layer's federated task endpoints as the TRE service account.
    /// </summary>
    public interface IFederatedTaskClient
    {
        /// <summary>
        /// True only when the TRE service account credentials have been uploaded (ConfigInputMethod Upload).
        /// </summary>
        bool IsConfigured { get; }

        Task<List<TesTask>> GetPendingAsync();

        /// <summary>
        /// Sends the report, with the result file for a COMPLETE one. Returns what Submission answered;
        /// throws only on a network or token failure.
        /// </summary>
        Task<FederatedReportOutcome> ReportAsync(FederatedTaskResultReport report, byte[]? resultFile);

        /// <summary>
        /// Tells Submission the task reached a phase. Parses the answer like <see cref="ReportAsync"/>;
        /// throws only on a network or token failure.
        /// </summary>
        Task<FederatedReportOutcome> ReportProgressAsync(string taskId, FederatedTaskPhase phase);

        /// <summary>
        /// The TES state of one of this hospital's parts (TES GetTask), or null when Submission doesn't know it. Throws on a
        /// network or token failure, or another answer.
        /// </summary>
        Task<TesState?> GetStateAsync(string taskId);

        /// <summary>
        /// Sends what the hospital deleted or kept for its part of the task (the latest list replaces an earlier one).
        /// Parses the answer like <see cref="ReportAsync"/>; throws only on a network or token failure.
        /// </summary>
        Task<FederatedReportOutcome> ReportCleanupAsync(string taskId, IReadOnlyList<FederatedCleanupItem> items);

        /// <summary>Aggregator role: the study versions ready for aggregation, each with the released hospitals' values.</summary>
        Task<List<FederatedAggregationJob>> GetPendingAggregationsAsync();

        /// <summary>Aggregator role: reports running, aggregated (with the pooled document) or failed (with a code).</summary>
        Task<FederatedReportOutcome> ReportAggregationAsync(FederatedAggregationReport report, byte[]? pooledFile);
    }
}
