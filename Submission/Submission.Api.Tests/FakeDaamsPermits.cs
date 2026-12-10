using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;
using Submission.Api.Services;

namespace Submission.Api.Tests
{
    /// <summary>Stands in for DAAMS's permit read API: every permit has <see cref="Status"/>; records each lookup.</summary>
    public sealed class FakeDaamsPermits(DaamsPermitStatus status = DaamsPermitStatus.Active) : IDaamsPermits
    {
        public DaamsPermitStatus Status { get; set; } = status;
        /// <summary>The permit's last day, when it has one; returned only while <see cref="Status"/> is active, as DAAMS does.</summary>
        public DateOnly? EndDate { get; set; }
        public List<string> Lookups { get; } = new();

        /// <summary>
        /// The hospitals and datasets the permit covers (a federated study's permit); null for a permit with no list. By default
        /// <see cref="CoversTestData"/>, so the tests' studies pass the coverage check unless a test sets its own.
        /// </summary>
        public IReadOnlyList<DaamsPermitHospital>? Hospitals { get; set; } = CoversTestData;

        /// <summary>Every hospital and dataset name the Submission tests use, each hospital with every dataset.</summary>
        public static readonly IReadOnlyList<DaamsPermitHospital> CoversTestData =
            new[] { "tre-a", "tre-b", "tre-c", "tre-k", "tre-x", "tre-zzz", "my-tre", "other-tre" }
                .Select(tre => new DaamsPermitHospital(tre, ["cohort_2024", "cohort_2025", "ds-a", "ds-b", "ds-k"]))
                .ToList();

        public Task<DaamsPermit> GetAsync(string permitId, CancellationToken ct)
        {
            Lookups.Add(permitId);
            return Task.FromResult(Status == DaamsPermitStatus.Active ? new DaamsPermit(Status, EndDate, Hospitals) : new DaamsPermit(Status));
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
