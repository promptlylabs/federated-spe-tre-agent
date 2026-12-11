using Agent.Api.Models;
using FiveSafesTes.Core.Models.FederatedTasks;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Agent.Api.Tests;

public class FederatedTaskSettingsTests
{
    private static FederatedTaskSettings Bind(Dictionary<string, string?> values) =>
        FederatedTaskSettings.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

    [Fact]
    public void FromConfiguration_Unset_UsesCsv()
    {
        var settings = Bind(new Dictionary<string, string?>());

        Assert.Equal(["csv"], settings.AllowedExtensions);
        Assert.Equal("federated-datasets", settings.DatasetBucket);
    }

    [Fact]
    public void FromConfiguration_ConfiguredExtensions_ReplaceTheDefault()
    {
        var settings = Bind(new Dictionary<string, string?>
        {
            ["FederatedTaskSettings:AllowedExtensions:0"] = "sql",
            ["FederatedTaskSettings:DatasetBucket"] = "other"
        });

        Assert.Equal(["sql"], settings.AllowedExtensions);
        Assert.Equal("other", settings.DatasetBucket);
    }

    [Fact]
    public void Defaults_include_output_bucket_and_read_policy()
    {
        var settings = Bind(new Dictionary<string, string?>());

        Assert.Equal("federated-outputs", settings.OutputBucket);
        Assert.Equal("federated-outputs-read", settings.OutputReadPolicyName);
    }

    [Fact]
    public void FromConfiguration_ApprovedImages_unset_is_empty() =>
        Assert.Empty(Bind(new Dictionary<string, string?>()).ApprovedImages);

    [Fact]
    public void FromConfiguration_ApprovedImages_are_trimmed_and_blank_entries_dropped()
    {
        var settings = Bind(new Dictionary<string, string?>
        {
            ["FederatedTaskSettings:ApprovedImages:0"] = " federated.local/spms-datalake/federated-runner:2.0.0 ",
            ["FederatedTaskSettings:ApprovedImages:1"] = "  ",
        });

        Assert.Equal(["federated.local/spms-datalake/federated-runner:2.0.0"], settings.ApprovedImages);
    }

    [Fact]
    public void Image_not_approved_is_an_input_check_code() =>
        Assert.Contains("image_not_approved", FederatedTaskErrorCodes.InputCheckCodes);

    [Fact]
    public void ApprovedImages_set_directly_are_trimmed_and_blank_entries_dropped()
    {
        var settings = new FederatedTaskSettings { ApprovedImages = [" federated.local/spms-datalake/federated-runner:2.0.0 ", "", "  "] };

        Assert.Equal(["federated.local/spms-datalake/federated-runner:2.0.0"], settings.ApprovedImages);
    }

    [Fact]
    public void FromConfiguration_ApprovedImages_as_one_comma_separated_value_is_split()
    {
        var settings = Bind(new Dictionary<string, string?>
        {
            ["FederatedTaskSettings:ApprovedImages"] = "federated.local/spms-datalake/federated-runner:2.0.0, other:2",
        });

        Assert.Equal(["federated.local/spms-datalake/federated-runner:2.0.0", "other:2"], settings.ApprovedImages);
    }

    [Fact]
    public void CodeRunDefaults()
    {
        var s = new FederatedTaskSettings();
        Assert.Equal(30, s.MaxRunMinutes);
        Assert.Equal(1, s.DefaultCpuCores);
        Assert.Equal(4, s.MaxCpuCores);
        Assert.Equal(8, s.DefaultRamGb);
        Assert.Equal(16, s.MaxRamGb);
        Assert.Equal(1, s.DefaultDiskGb);
        Assert.Equal(4, s.MaxDiskGb);
        Assert.Equal(2, s.MaxConcurrentRuns);
        Assert.Equal("unix:///var/run/docker.sock", s.DockerEndpoint);
    }

    [Theory]
    [InlineData("federated.local/spms-datalake/federated-runner:2.0.0")]
    [InlineData("registry.example/spms/federated-runner:2.0.0")]
    [InlineData("registry.example/spms/federated-runner@sha256:0f92a44d9f739c0feaf8e6e86fe4269d7a4f2c7a78034a0cb7f70a314702f75f")]
    [InlineData("registry.example:5000/spms/federated-runner:2.0.0@sha256:0f92a44d9f739c0feaf8e6e86fe4269d7a4f2c7a78034a0cb7f70a314702f75f")]
    public void ApprovedImagesProblem_NullForKnownImageNames(string image) =>
        Assert.Null(new FederatedTaskSettings { ApprovedImages = [image] }.ApprovedImagesProblem());

    [Fact]
    public void ApprovedImagesProblem_FlagsTypo() =>
        Assert.NotNull(new FederatedTaskSettings { ApprovedImages = ["fedrated-runner:2.0.0"] }.ApprovedImagesProblem());

    [Fact]
    public void ApprovedImagesProblem_is_null_when_the_list_is_empty_or_has_the_runner_image()
    {
        Assert.Null(new FederatedTaskSettings().ApprovedImagesProblem());
        Assert.Null(new FederatedTaskSettings { ApprovedImages = ["other:1", "federated.local/spms-datalake/federated-runner:2.0.0"] }.ApprovedImagesProblem());
    }

    [Fact]
    public void ApprovedImagesProblem_names_the_runner_image_when_the_list_lacks_it()
    {
        var warning = new FederatedTaskSettings { ApprovedImages = ["docker.io/spms/federated-runnr:2.0.0"] }.ApprovedImagesProblem();

        Assert.NotNull(warning);
        Assert.Contains("federated-runner", warning);
        Assert.Contains("image_not_approved", warning);
    }

    [Fact]
    public void ApprovedImagesProblem_IgnoresLeftoverOpsImage()
    {
        // Names the old image on purpose: an upgraded hospital whose list still has only the old image must get the startup error.
        Assert.NotNull(new FederatedTaskSettings { ApprovedImages = ["5s-tes/federated-ops:1"] }.ApprovedImagesProblem());
        Assert.Null(new FederatedTaskSettings { ApprovedImages = ["5s-tes/federated-ops:1", "federated.local/spms-datalake/federated-runner:2.0.0"] }.ApprovedImagesProblem());
    }

    [Fact]
    public void FromConfiguration_single_ApprovedImages_value_replaces_indexed_entries()
    {
        // appsettings lists ApprovedImages:0; an environment variable FederatedTaskSettings__ApprovedImages overrides it.
        var settings = Bind(new Dictionary<string, string?>
        {
            ["FederatedTaskSettings:ApprovedImages:0"] = "federated.local/spms-datalake/federated-runner:2.0.0",
            ["FederatedTaskSettings:ApprovedImages"] = "other:1",
        });

        Assert.Equal(["other:1"], settings.ApprovedImages);
    }

    [Theory]
    [InlineData(null, 10, false)]
    [InlineData(5, 5, false)]
    [InlineData(0, 1, true)]
    [InlineData(-3, 1, true)]
    public void SmallNumberMinimum_is_at_least_1(int? configured, int used, bool problem)
    {
        var settings = new FederatedTaskSettings { Role = FederatedTaskSettings.AggregatorRole };
        if (configured is { } value) settings.SmallNumberMinimum = value;

        Assert.Equal(used, settings.PooledMinimum);
        Assert.Equal(problem, settings.RunSettingsProblem()?.Contains("SmallNumberMinimum") == true);
    }

    [Fact]
    public void RunSettingsProblem_NullForDefaults() =>
        Assert.Null(new FederatedTaskSettings().RunSettingsProblem());

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RunSettingsProblem_FlagsMaxConcurrentRunsZeroOrLess(int value)
    {
        var problem = new FederatedTaskSettings { MaxConcurrentRuns = value }.RunSettingsProblem();

        Assert.NotNull(problem);
        Assert.Contains("FederatedTaskSettings:MaxConcurrentRuns", problem);
        Assert.DoesNotContain("MaxRunMinutes", problem);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void RunSettingsProblem_FlagsMaxRunMinutesZeroOrLess(int value)
    {
        var problem = new FederatedTaskSettings { MaxRunMinutes = value }.RunSettingsProblem();

        Assert.NotNull(problem);
        Assert.Contains("FederatedTaskSettings:MaxRunMinutes", problem);
        Assert.DoesNotContain("MaxConcurrentRuns", problem);
    }

    [Fact]
    public void RunSettingsProblem_NamesEveryWrongSetting()
    {
        var problem = new FederatedTaskSettings { MaxConcurrentRuns = 0, MaxRunMinutes = 0, ScanTimeoutSeconds = 0 }
            .RunSettingsProblem();

        Assert.NotNull(problem);
        Assert.Contains("MaxConcurrentRuns", problem);
        Assert.Contains("MaxRunMinutes", problem);
        Assert.Contains("FederatedTaskSettings:ScanTimeoutSeconds", problem);
    }

    [Theory]
    [InlineData(null, null, "egress-app", null)]
    [InlineData("Hospital", null, "egress-app", null)]
    [InlineData("Hospital", null, null, "FederatedTaskSettings:EgressAccount must name the Egress app's account in this TRE's realm when Role is Hospital")]
    [InlineData("Aggregator", "federated.local/spms-datalake/federated-runner:2.0.0", null, null)]
    [InlineData("Aggregator", null, null, "FederatedTaskSettings:ApprovedImages must list the image aggregate() runs in when Role is Aggregator")]
    [InlineData("aggregator", "federated.local/spms-datalake/federated-runner:2.0.0", null, "FederatedTaskSettings:Role must be Hospital or Aggregator")]
    public void Role_problems(string? role, string? image, string? egressAccount, string? problem)
    {
        var values = new Dictionary<string, string?>();
        if (role != null) values["FederatedTaskSettings:Role"] = role;
        if (image != null) values["FederatedTaskSettings:ApprovedImages:0"] = image;
        if (egressAccount != null) values["FederatedTaskSettings:EgressAccount"] = egressAccount;

        Assert.Equal(problem, Bind(values).RoleProblem());
    }

    [Theory]
    [InlineData(null, "tre-admin")]
    [InlineData("Aggregator", "federated-aggregator")]
    public void The_service_account_role_follows_the_Agent_s_role(string? role, string expected)
    {
        var values = new Dictionary<string, string?> { ["FederatedTaskSettings:ApprovedImages:0"] = "federated.local/spms-datalake/federated-runner:2.0.0" };
        if (role != null) values["FederatedTaskSettings:Role"] = role;

        Assert.Equal(expected, Bind(values).SubmissionRole);
    }

    [Fact]
    public void Default_SmallNumberMinimum_is_SPMSs_ACRO_minimum_from_images_versions_env()
    {
        Assert.Equal(VersionsEnv.Read()["SPMS_SAFE_THRESHOLD"], FederatedTaskSettings.DefaultSmallNumberMinimum.ToString());
        Assert.Equal(FederatedTaskSettings.DefaultSmallNumberMinimum, new FederatedTaskSettings().SmallNumberMinimum);
    }
}

/// <summary>images/versions.env, found above the test's output folder.</summary>
internal static class VersionsEnv
{
    public static Dictionary<string, string> Read()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "images", "versions.env");
            if (File.Exists(file))
                return File.ReadAllLines(file)
                    .Where(l => l.Contains('=') && !l.TrimStart().StartsWith('#'))
                    .ToDictionary(l => l[..l.IndexOf('=')].Trim(), l => l[(l.IndexOf('=') + 1)..].Trim());
        }

        throw new FileNotFoundException("images/versions.env was not found above " + AppContext.BaseDirectory);
    }
}
