using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;
using Submission.Api.Services;

namespace Submission.Api.Tests
{
    /// <summary>Stands in for DAAMS's permit read API: every permit has <see cref="Status"/>; records each lookup.</summary>
    public sealed class FakeDaamsPermits(DaamsPermitStatus status = DaamsPermitStatus.Active) : IDaamsPermits
    {
        public DaamsPermitStatus Status { get; set; } = status;
        public List<string> Lookups { get; } = new();

        public Task<DaamsPermitStatus> GetStatusAsync(string permitId, CancellationToken ct)
        {
            Lookups.Add(permitId);
            return Task.FromResult(Status);
        }

        /// <summary>The researcher and data permit intake requires on every study (the permit is active in this fake).</summary>
        public static TesTask WithPermit(TesTask task, string permitId = "PERMIT-1", string researcher = "ana.silva")
        {
            task.Tags![FederatedTesProfile.PermitIdTag] = permitId;
            task.Tags[FederatedTesProfile.RequestedByTag] = researcher;
            return task;
        }
    }
}
