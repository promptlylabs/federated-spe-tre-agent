using Agent.Api.Models;
using FiveSafesTes.Core.Services;
using Newtonsoft.Json;

namespace Agent.Api.FederatedTasks
{
    /// <summary>Keeps each task's clean-up record in the TRE output bucket as "&lt;taskId&gt;.cleanup.json".</summary>
    public class MinioCleanupRecordStore : ICleanupRecordStore
    {
        private const string Suffix = ".cleanup.json";
        private readonly IMinioTreHelper _helper;
        private readonly FederatedTaskSettings _settings;

        public MinioCleanupRecordStore(IMinioTreHelper helper, FederatedTaskSettings settings)
        {
            _helper = helper;
            _settings = settings;
        }

        private static string KeyFor(string taskId) => taskId + Suffix;

        public async Task<CleanupRecord?> GetAsync(string taskId, CancellationToken ct)
        {
            var bytes = await MissingBucketRecovery.ReadAsync(
                () => _helper.GetObjectBytesAsync(_settings.OutputBucket, KeyFor(taskId), ct),
                () => _helper.CreateBucket(_settings.OutputBucket),
                _settings.OutputBucket);
            return bytes == null ? null : JsonConvert.DeserializeObject<CleanupRecord>(System.Text.Encoding.UTF8.GetString(bytes));
        }

        public Task SaveAsync(string taskId, CleanupRecord record, CancellationToken ct) =>
            MissingBucketRecovery.RunAsync(
                () => _helper.PutObjectAsync(_settings.OutputBucket, KeyFor(taskId),
                    System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(record)), "application/json", null, ct),
                () => _helper.CreateBucket(_settings.OutputBucket),
                _settings.OutputBucket);

        public async Task<List<string>> ListTaskIdsAsync(CancellationToken ct) =>
            (await _helper.ListObjectKeysAsync(_settings.OutputBucket, "", ct))
                .Where(k => k.EndsWith(Suffix, StringComparison.Ordinal))
                .Select(k => k[..^Suffix.Length])
                .ToList();
    }
}
