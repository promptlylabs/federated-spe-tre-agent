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

        [Fact]
        public void Every_place_that_names_the_dev_runner_image_matches_images_versions_env()
        {
            var root = RepoRoot();
            var versions = File.ReadAllLines(Path.Combine(root, "images", "versions.env"))
                .Where(l => l.Contains('=') && !l.TrimStart().StartsWith('#'))
                .ToDictionary(l => l[..l.IndexOf('=')].Trim(), l => l[(l.IndexOf('=') + 1)..].Trim());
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
