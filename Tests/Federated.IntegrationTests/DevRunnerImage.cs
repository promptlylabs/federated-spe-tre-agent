namespace Federated.IntegrationTests;

/// <summary>
/// The dev runner image, as images/build.sh and the dev stack name it: RUNNER_VERSION from the environment, or from
/// images/versions.env above the test binaries.
/// </summary>
internal static class DevRunnerImage
{
    public static readonly string Name = "federated.local/spms-datalake/federated-runner:" + Version();

    private static string Version()
    {
        if (Environment.GetEnvironmentVariable("RUNNER_VERSION") is { Length: > 0 } fromEnvironment) return fromEnvironment;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "images", "versions.env");
            if (File.Exists(file))
                return File.ReadLines(file).Select(l => l.Trim()).First(l => l.StartsWith("RUNNER_VERSION=", StringComparison.Ordinal))
                    ["RUNNER_VERSION=".Length..];
        }

        throw new FileNotFoundException("Set RUNNER_VERSION, or run the tests from a checkout with images/versions.env");
    }
}
