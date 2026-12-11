using Agent.Api.FederatedTasks;

namespace Agent.Api.Tests.FederatedTasks;

/// <summary>Clean-up records in memory, as the TRE bucket keeps them (one per task).</summary>
public sealed class FakeCleanupRecords : ICleanupRecordStore
{
    public Dictionary<string, CleanupRecord> Records { get; } = new();

    public Task<CleanupRecord?> GetAsync(string taskId, CancellationToken ct) =>
        Task.FromResult(Records.TryGetValue(taskId, out var r) ? Copy(r) : null);

    public Task SaveAsync(string taskId, CleanupRecord record, CancellationToken ct)
    {
        Records[taskId] = Copy(record);
        return Task.CompletedTask;
    }

    public Task<List<string>> ListTaskIdsAsync(CancellationToken ct) => Task.FromResult(Records.Keys.ToList());

    // Stored as a copy, as the bucket stores bytes: a caller changing its object afterwards changes nothing here.
    private static CleanupRecord Copy(CleanupRecord r) => new()
    {
        Items = r.Items.Select(i => new FiveSafesTes.Core.Models.FederatedTasks.FederatedCleanupItem
            { Item = i.Item, Action = i.Action, Sha256 = i.Sha256, At = i.At, Reason = i.Reason }).ToList(),
        Ended = r.Ended,
        Reported = r.Reported
    };
}
