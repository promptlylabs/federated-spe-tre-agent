using FiveSafesTes.Core.Models.FederatedTasks;
using Xunit;

namespace Submission.Api.Tests
{
    /// <summary>
    /// images/versions.env is the one place the runner's version and SPMS's tag are set. What can't read it (C#, JSON
    /// settings, the integration tests, Python) must name the same runner image.
    /// </summary>
    public class RunnerImageVersionsTests
    {
        private static string RepoRoot()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "images", "versions.env")))
                {
                    return dir.FullName;
                }
            }

            throw new FileNotFoundException("images/versions.env was not found above " + AppContext.BaseDirectory);
        }

        private static Dictionary<string, string> Versions(string root) =>
            File.ReadAllLines(Path.Combine(root, "images", "versions.env"))
                .Where(l => l.Contains('=') && !l.TrimStart().StartsWith('#'))
                .ToDictionary(l => l[..l.IndexOf('=')].Trim(), l => l[(l.IndexOf('=') + 1)..].Trim());

        [Fact]
        public void Default_SmallNumberMinimum_is_SPMSs_ACRO_minimum() =>
            Assert.Equal(Versions(RepoRoot())["SPMS_SAFE_THRESHOLD"], Models.FederatedTaskSettings.DefaultSmallNumberMinimum.ToString());

        [Fact]
        public void The_dev_runner_image_is_flagged_only_outside_Development()
        {
            var settings = new Models.FederatedTaskSettings();
            Assert.Null(settings.DevRunnerImageProblem(isDevelopment: true));
            Assert.Contains(FederatedTesProfile.DevRunnerImage, settings.DevRunnerImageProblem(isDevelopment: false));
            Assert.Null(new Models.FederatedTaskSettings { ApprovedRunnerImages = ["registry.example/federated-runner:2.0.0"] }
                .DevRunnerImageProblem(isDevelopment: false));
        }

        [Fact]
        public void Dev_stacks_env_file_is_a_copy_of_images_versions_env()
        {
            // A copy, not a link: a checkout without symbolic links (Windows) would give compose a file holding a path.
            var root = RepoRoot();
            Assert.Equal(File.ReadAllText(Path.Combine(root, "images", "versions.env")),
                File.ReadAllText(Path.Combine(root, "dev", "federated", ".env")));
        }

        [Fact]
        public void Every_place_that_names_the_dev_runner_image_matches_images_versions_env()
        {
            var root = RepoRoot();
            var versions = Versions(root);
            var runner = $"federated.local/spms-datalake/federated-runner:{versions["RUNNER_VERSION"]}";

            Assert.Equal(runner, FederatedTesProfile.DevRunnerImage);
            foreach (var file in new[]
                     {
                         "Agent/Agent.Api/appsettings.Development.json", "Agent/Agent.Api/appsettings.Development_Notts.json",
                         "Tests/Federated.IntegrationTests/Stack.cs", "dev/federated/tes-conformance/proxy.py",
                         "docs/federated-tasks.md", "Submission/Submission.Api.Tests/FederatedTaskModelValidationTests.cs"
                     })
            {
                Assert.True(File.ReadAllText(Path.Combine(root, file)).Contains($"\"{runner}\""), $"{file} does not name {runner}");
            }
        }
    }
}
