using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;

namespace Agent.Api.Tests.FederatedTasks;

/// <summary>Signs tasks as the orchestrator does, with a test key the tests' Agents trust.</summary>
public static class TestTaskSigning
{
    public const string Kid = "task-signing:1";
    public static readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public static IReadOnlyDictionary<string, ECDsa> Trusted { get; } = new Dictionary<string, ECDsa> { [Kid] = Key };

    /// <summary>Signs the task as it is now, for its one hospital; a task outside the profile is left unsigned.</summary>
    public static void Sign(TesTask task)
    {
        var spec = FederatedTesProfile.Parse(task).Spec;
        if (spec is not { Sites.Count: 1 }) return;
        var hospitalsTag = task.Tags?.FirstOrDefault(t => t.Key.Equals(FederatedTesProfile.HospitalsTag, StringComparison.OrdinalIgnoreCase)).Value;
        var hospitals = int.TryParse(hospitalsTag, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
        var input = TaskSignature.SigningInput(Kid, TaskSignature.Claims(task, task.Id ?? "", spec.Sites[0], spec, hospitals, 1_764_000_000, 4_102_444_800));
        task.Tags![FederatedTesProfile.SignatureTag] = TaskSignature.Compact(input, Key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256));
    }
}
