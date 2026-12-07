using Xunit;

namespace Submission.Api.Tests
{
    /// <summary>
    /// images/versions.env is the one place the runner's version and SPMS's tag are set. The dev stack reads it through its
    /// .env copy; Submission and the Agents get the runner image from Compose, and tests that run the image read the file.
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
        public void Runner_image_warnings_name_an_empty_list_and_the_dev_registry_outside_Development()
        {
            Assert.Contains("every code task is refused", new Models.FederatedTaskSettings().RunnerImagesProblem(isDevelopment: true));
            var dev = new Models.FederatedTaskSettings { ApprovedRunnerImages = ["federated.local/spms-datalake/federated-runner:9.9.9"] };
            Assert.Null(dev.RunnerImagesProblem(isDevelopment: true));
            Assert.Contains("federated.local/spms-datalake/federated-runner:9.9.9", dev.RunnerImagesProblem(isDevelopment: false));
            Assert.Null(new Models.FederatedTaskSettings { ApprovedRunnerImages = ["registry.example/federated-runner:2.0.0"] }
                .RunnerImagesProblem(isDevelopment: false));
        }

        [Fact]
        public void Dev_stacks_env_file_is_a_copy_of_images_versions_env()
        {
            // A copy, not a link: a checkout without symbolic links (Windows) would give compose a file holding a path.
            var root = RepoRoot();
            Assert.Equal(File.ReadAllText(Path.Combine(root, "images", "versions.env")),
                File.ReadAllText(Path.Combine(root, "dev", "federated", ".env")));
        }
    }
}
