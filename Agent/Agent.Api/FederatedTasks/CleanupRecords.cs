using FiveSafesTes.Core.Models.FederatedTasks;
using Serilog;

namespace Agent.Api.FederatedTasks
{
    /// <summary>
    /// What the Agent deleted or kept for one task, kept in the TRE bucket until Submission has it: the dataset copy (deleted
    /// with the run, often days before the reviewer decides) and the result (kept when released, deleted otherwise).
    /// <see cref="Ended"/> once the task's final report is settled; <see cref="Reported"/> once Submission accepted this version.
    /// </summary>
    public sealed class CleanupRecord
    {
        public List<FederatedCleanupItem> Items { get; set; } = [];
        public bool Ended { get; set; }
        public bool Reported { get; set; }
    }

    /// <summary>The clean-up records, one per task, next to its result in the TRE output bucket. Throws on storage failure.</summary>
    public interface ICleanupRecordStore
    {
        Task<CleanupRecord?> GetAsync(string taskId, CancellationToken ct);
        Task SaveAsync(string taskId, CleanupRecord record, CancellationToken ct);
        Task<List<string>> ListTaskIdsAsync(CancellationToken ct);
    }

    public static class CleanupRecords
    {
        public const string StorageReason = "the TRE storage did not answer";
        public const string RuntimeReason = "the container runtime did not answer";

        public static FederatedCleanupItem Item(string item, string action, string sha256, DateTime at, string? reason = null) =>
            new() { Item = item, Action = action, Sha256 = sha256, At = at, Reason = reason };

        /// <summary>
        /// Writes an item (replacing the same item's earlier entry: a later deletion replaces a failed one) and, when asked,
        /// marks the task's part ended. Any change makes the record due for a report again. Best effort: a storage failure is
        /// logged, never thrown, so it can't stop the work it records.
        /// </summary>
        public static async Task RecordAsync(this ICleanupRecordStore store, string taskId, FederatedCleanupItem? item, bool ended,
            CancellationToken ct)
        {
            try
            {
                var record = await store.GetAsync(taskId, ct) ?? new CleanupRecord();
                if (item != null)
                {
                    record.Items.RemoveAll(i => i.Item == item.Item);
                    record.Items.Add(item);
                }
                if (ended) record.Ended = true;
                record.Reported = false;
                await store.SaveAsync(taskId, record, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error(ex, "Federated tasks: could not write the clean-up record of task {TaskId} ({Item} {Action})", taskId,
                    item?.Item, item?.Action);
            }
        }
    }
}
