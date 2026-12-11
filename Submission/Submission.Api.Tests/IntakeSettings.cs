using FiveSafesTes.Core.Models.FederatedTasks;
using Submission.Api.Models;

namespace Submission.Api.Tests
{
    /// <summary>Intake settings for tests: the defaults, with the example runner image approved (the default approves none).</summary>
    internal static class IntakeSettings
    {
        public static FederatedTaskSettings Default() => new() { ApprovedRunnerImages = [FederatedTesProfile.ExampleRunnerImage] };
    }
}
