using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>
    /// One thing a hospital's Agent deleted or kept after a task: its copy of the dataset (in the run's container) or the
    /// task's result file. A released result is kept, as the hospital's record of what left; everything else is deleted.
    /// The orchestrator records what the hospital declares; it can't check it.
    /// </summary>
    [JsonObject(IsReference = false)]
    public sealed class FederatedCleanupItem
    {
        public const string DatasetCopy = "dataset_copy";
        public const string Result = "result";
        public const string Deleted = "deleted";
        public const string Kept = "kept";
        public const string Failed = "failed";

        /// <summary>dataset_copy or result.</summary>
        [JsonProperty("item")] public string? Item { get; set; }

        /// <summary>deleted, kept (only a released result) or failed.</summary>
        [JsonProperty("action")] public string? Action { get; set; }

        /// <summary>Lowercase hex SHA-256 of what was deleted or kept.</summary>
        [JsonProperty("sha256")] public string? Sha256 { get; set; }

        /// <summary>When the Agent deleted it, kept it, or last failed to delete it (UTC).</summary>
        [JsonProperty("at")] public DateTime At { get; set; }

        /// <summary>Only for failed: a fixed text naming the kind of fault, never an exception's message.</summary>
        [JsonProperty("reason", NullValueHandling = NullValueHandling.Ignore)] public string? Reason { get; set; }

        public const int MaxItems = 10;
        public const int MaxReasonLength = 200;
        private static readonly Regex Sha256Hex = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

        /// <summary>Null when the list is well formed, else a fixed message naming the problem (never the content).</summary>
        public static string? Problem(IReadOnlyList<FederatedCleanupItem?>? items)
        {
            if (items is null) return "items is required";
            if (items.Count > MaxItems) return $"at most {MaxItems} items";
            foreach (var i in items)
            {
                if (i is null) return "an item is null";
                if (i.Item is not (DatasetCopy or Result)) return "item must be dataset_copy or result";
                if (i.Action is not (Deleted or Kept or Failed)) return "action must be deleted, kept or failed";
                if (i.Action == Kept && i.Item != Result) return "only a result can be kept";
                if (i.Sha256 is null || !Sha256Hex.IsMatch(i.Sha256)) return "sha256 must be 64 lowercase hex characters";
                if (i.At == default) return "at is required";
                if (i.Action == Failed != (i.Reason is not null)) return "reason is required for failed and only for failed";
                if (i.Reason is { Length: > MaxReasonLength }) return $"reason must be at most {MaxReasonLength} characters";
            }
            return items.GroupBy(i => i!.Item).Any(g => g.Count() > 1) ? "each item at most once" : null;
        }
    }

    /// <summary>Body of ReportCleanup: what the TRE Agent deleted or kept for one of its ended tasks.</summary>
    [JsonObject(IsReference = false)]
    public sealed class FederatedCleanupReport
    {
        [JsonProperty("task_id")] public string? TaskId { get; set; }

        [JsonProperty("items")] public List<FederatedCleanupItem?>? Items { get; set; }
    }
}
