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

        /// <summary>The dev stack's registry: it exists only on a developer's machine, so hospitals can't pull from it.</summary>
        public const string DevRegistry = "federated.local/";

        /// <summary>
        /// Executor images a code task may use. Exact, case-sensitive match. Empty (the default) rejects every code task:
        /// each deployment names its runner image, and the dev stack's Compose file names it from images/versions.env.
        /// </summary>
        public string[] ApprovedRunnerImages { get; set; } = [];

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
        /// SmallNumberMinimum and to the research environment's ACRO minimum: the default is SPMS_SAFE_THRESHOLD in images/versions.env, checked by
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

        /// <summary>
        /// How long a node key is valid from registration, unless the operator sets an earlier date. Past it the key no
        /// longer logs in or releases (spec TC-06). One year.
        /// </summary>
        public int KeyValidityDays { get; set; } = 365;

        /// <summary>From how many days before its expiry a key is flagged in the key registry and logged as a warning once a day.</summary>
        public int KeyWarnDays { get; set; } = 30;

        /// <summary>
        /// How long audit entries and the hospitals' phase changes are kept, at least: Submission refuses to start below
        /// 365 (one year). A stated minimum: nothing deletes them, before or after.
        /// </summary>
        public int AuditRetentionDays { get; set; } = 365;

        /// <summary>TES service-info: this deployment's id, in reverse domain name format. Set it per deployment.</summary>
        public string ServiceId { get; set; } = "local.federated-spe.tes";

        /// <summary>TES service-info: the organization that runs this service, and its web address.</summary>
        public string OrganizationName { get; set; } = "Federated SPE (development)";

        public string OrganizationUrl { get; set; } = "http://localhost";

        /// <summary>TES service-info: the version of this deployment.</summary>
        public string ServiceVersion { get; set; } = "0.1.0";

        /// <summary>
        /// A warning, or null: no runner image is approved (every code task is refused), or outside Development an approved
        /// image is in the dev registry, which hospitals cannot pull.
        /// </summary>
        public string? RunnerImagesProblem(bool isDevelopment)
        {
            if (ApprovedRunnerImages.Length == 0)
                return $"{SectionName}:{nameof(ApprovedRunnerImages)} is empty, so every code task is refused. Set it to the runner image.";
            var dev = ApprovedRunnerImages.FirstOrDefault(i => i.StartsWith(DevRegistry, StringComparison.Ordinal));
            return !isDevelopment && dev != null
                ? $"{SectionName}:{nameof(ApprovedRunnerImages)} approves the development image {dev}, which hospitals cannot pull. " +
                  "Set it to the published runner image."
                : null;
        }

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
            if (KeyValidityDays <= 0) problems.Add($"{SectionName}:{nameof(KeyValidityDays)} must be more than 0");
            if (KeyWarnDays < 0) problems.Add($"{SectionName}:{nameof(KeyWarnDays)} must not be negative");
            if (AuditRetentionDays < 365) problems.Add($"{SectionName}:{nameof(AuditRetentionDays)} must be at least 365");
            return problems;
        }

        public FederatedIntakeLimits ToIntakeLimits() => new(
            ApprovedRunnerImages.Select(i => i.Trim()).Where(i => i.Length > 0).ToArray(),
            MaxCpuCores, MaxRamGb, MaxDiskGb);

        public static FederatedTaskSettings FromConfiguration(IConfiguration configuration)
        {
            var settings = new FederatedTaskSettings();
            configuration.GetSection(SectionName).Bind(settings);
            return settings;
        }
    }
}
