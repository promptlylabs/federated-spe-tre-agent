using FiveSafesTes.Core.Models.FederatedTasks;

namespace Submission.Api.Models
{
    /// <summary>
    /// What intake allows a code task to ask for: the runner images it may use and the largest resources.
    /// The resource defaults are placeholders until the hospitals confirm their capacity.
    /// </summary>
    public class FederatedTaskSettings
    {
        public const string SectionName = "FederatedTaskSettings";

        public static readonly IReadOnlyList<string> DefaultRunnerImages = [FederatedTesProfile.DevRunnerImage];

        /// <summary>
        /// Executor images a code task may use. Exact, case-sensitive match. Empty rejects every code task. The default
        /// lives here, not in appsettings.json: configuration lists merge by index, so a shipped list could never be
        /// shortened or emptied by an override file or environment variables.
        /// </summary>
        public string[] ApprovedRunnerImages { get; set; } = [.. DefaultRunnerImages];

        public long MaxCpuCores { get; set; } = 4;
        public double MaxRamGb { get; set; } = 16;
        public double MaxDiskGb { get; set; } = 20;

        /// <summary>
        /// How long a study version may wait for its hospitals, from intake. It limits how long one hospital (a reviewer who
        /// doesn't answer, an Agent that is gone) can hold up the others; a run itself is limited by the Agent. 7 days.
        /// </summary>
        public int StudyTimeoutMinutes { get; set; } = 10080;

        public const int DefaultSmallNumberMinimum = 10;

        /// <summary>
        /// A released hospital's n below this is shown to DAAMS as "&lt;minimum", never the number. Keep it equal to the aggregator's
        /// SmallNumberMinimum and to SPMS's ACRO minimum: the default is SPMS_SAFE_THRESHOLD in images/versions.env, checked by
        /// RunnerImageVersionsTests. A value below 1 is used as 1.
        /// </summary>
        public int SmallNumberMinimum { get; set; } = DefaultSmallNumberMinimum;

        /// <summary>How often the sweep decides study versions' outcomes. Deadlines are in days, so this need not be fast.</summary>
        public int StudySweepSeconds { get; set; } = 300;

        /// <summary>
        /// How long a version ready for aggregation may wait for the aggregator before it fails with aggregation_timeout
        /// (an admin can retry it). 24 hours.
        /// </summary>
        public int AggregationTimeoutMinutes { get; set; } = 1440;

        /// <summary>TES service-info: this deployment's id, in reverse domain name format. Set it per deployment.</summary>
        public string ServiceId { get; set; } = "local.federated-spe.tes";

        /// <summary>TES service-info: the organization that runs this service, and its web address.</summary>
        public string OrganizationName { get; set; } = "Federated SPE (development)";

        public string OrganizationUrl { get; set; } = "http://localhost";

        /// <summary>TES service-info: the version of this deployment.</summary>
        public string ServiceVersion { get; set; } = "0.1.0";

        /// <summary>
        /// A warning when intake still approves the development runner image outside Development: its registry
        /// (federated.local) exists only on a developer's machine, so hospitals could not pull tasks that use it. Null otherwise.
        /// </summary>
        public string? DevRunnerImageProblem(bool isDevelopment) =>
            !isDevelopment && ApprovedRunnerImages.Contains(FederatedTesProfile.DevRunnerImage, StringComparer.Ordinal)
                ? $"{SectionName}:{nameof(ApprovedRunnerImages)} approves the development image {FederatedTesProfile.DevRunnerImage}, " +
                  "which hospitals cannot pull. Set it to the published runner image."
                : null;

        /// <summary>Settings that would make intake behave wrongly; Submission refuses to start with any.</summary>
        public IReadOnlyList<string> Problems()
        {
            var problems = new List<string>();
            if (MaxCpuCores <= 0) problems.Add($"{SectionName}:{nameof(MaxCpuCores)} must be more than 0");
            if (!(MaxRamGb > 0) || !double.IsFinite(MaxRamGb)) problems.Add($"{SectionName}:{nameof(MaxRamGb)} must be more than 0");
            if (!(MaxDiskGb > 0) || !double.IsFinite(MaxDiskGb)) problems.Add($"{SectionName}:{nameof(MaxDiskGb)} must be more than 0");
            if (StudyTimeoutMinutes <= 0) problems.Add($"{SectionName}:{nameof(StudyTimeoutMinutes)} must be more than 0");
            if (StudySweepSeconds <= 0) problems.Add($"{SectionName}:{nameof(StudySweepSeconds)} must be more than 0");
            if (AggregationTimeoutMinutes <= 0) problems.Add($"{SectionName}:{nameof(AggregationTimeoutMinutes)} must be more than 0");
            return problems;
        }

        public FederatedIntakeLimits ToIntakeLimits() => new(
            ApprovedRunnerImages.Select(i => i.Trim()).Where(i => i.Length > 0).ToArray(),
            MaxCpuCores, MaxRamGb, MaxDiskGb);

        public static FederatedTaskSettings FromConfiguration(IConfiguration configuration)
        {
            var section = configuration.GetSection(SectionName);
            // The binder adds configured array entries to the ones already there, so start the list empty: configured
            // images replace the default instead of adding to it.
            var settings = new FederatedTaskSettings { ApprovedRunnerImages = [] };
            section.Bind(settings);
            if (!section.GetSection(nameof(ApprovedRunnerImages)).Exists())
                settings.ApprovedRunnerImages = [.. DefaultRunnerImages];
            return settings;
        }
    }
}
