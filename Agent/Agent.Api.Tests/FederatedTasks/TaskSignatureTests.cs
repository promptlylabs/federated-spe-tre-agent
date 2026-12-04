using System.Security.Cryptography;
using System.Text;
using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;
using Xunit;

namespace Agent.Api.Tests.FederatedTasks;

public class TaskSignatureTests
{
    private const string Code = "def site_analysis(df):\n    return {'n': len(df)}\n";
    private const string Kid = "task-signing:1";
    private static readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly ECDsa OtherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly IReadOnlyDictionary<string, ECDsa> Trusted = new Dictionary<string, ECDsa> { [Kid] = Key };

    /// <summary>A hospital's part as intake builds it: one hospital, the permit and researcher, signed with the given key.</summary>
    private const long IssuedAt = 1_764_000_000;
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(IssuedAt + 600);

    public static TesTask SignedPart(ECDsa key, string kid = Kid, string taskId = "task-1", string tre = "tre-a",
        long expiresAt = IssuedAt + 3600, Action<System.Text.Json.Nodes.JsonObject>? editClaims = null)
    {
        var task = FederatedTesProfile.BuildCodeTask("cohort_2024", Code, "study-1", tre);
        task.Id = taskId;
        task.Tags![FederatedTesProfile.PermitIdTag] = "PERMIT-1";
        task.Tags[FederatedTesProfile.RequestedByTag] = "ana.silva";
        task.Tags[FederatedTesProfile.HospitalsTag] = "2";
        task.Resources = new TesResources { CpuCores = 1, RamGb = 2 };
        var spec = FederatedTesProfile.Parse(task).Spec!;
        var claims = TaskSignature.Claims(task, taskId, tre, spec, 2, IssuedAt, expiresAt);
        editClaims?.Invoke(claims);
        var input = TaskSignature.SigningInput(kid, claims);
        task.Tags[FederatedTesProfile.SignatureTag] =
            TaskSignature.Compact(input, key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256));
        return task;
    }

    private static string? Verify(TesTask task, string tre = "tre-a", DateTimeOffset? now = null) =>
        TaskSignature.Verify(task, FederatedTesProfile.Parse(task).Spec!, tre, Trusted, now ?? Now);

    // A signature is valid until the study version's deadline (exp), with 5 minutes for clocks that differ.
    [Theory]
    [InlineData(-240, true)]
    [InlineData(-360, false)]
    public void A_signature_expires_at_the_version_deadline(int deadlineSecondsAgo, bool accepted)
    {
        var task = SignedPart(Key, expiresAt: Now.ToUnixTimeSeconds() + deadlineSecondsAgo);

        Assert.Equal(accepted, Verify(task) is null);
    }

    [Fact]
    public void A_signed_task_is_accepted()
    {
        Assert.Null(Verify(SignedPart(Key)));
    }

    // The permit and the researcher are signed as sent, not as this node reads them: a node with a stricter rule for them
    // (they are informational at a node) leaves them out of its spec and still accepts the orchestrator's signature.
    [Fact]
    public void A_node_that_cant_read_the_permit_or_researcher_still_accepts_the_signature()
    {
        var task = SignedPart(Key);
        var spec = FederatedTesProfile.Parse(task).Spec! with { PermitId = null, RequestedBy = null };

        Assert.Null(TaskSignature.Verify(task, spec, "tre-a", Trusted, Now));
    }

    [Fact]
    public void The_tag_and_the_hospital_are_read_in_any_case()
    {
        var task = SignedPart(Key);
        var jws = task.Tags![FederatedTesProfile.SignatureTag];
        task.Tags.Remove(FederatedTesProfile.SignatureTag);
        task.Tags["FED.Signature"] = jws;

        Assert.Null(Verify(task, tre: "TRE-A"));
    }

    [Theory]
    [InlineData("no tag")]
    [InlineData("garbage")]
    [InlineData("alg none")]
    [InlineData("alg HS256")]
    [InlineData("alg not a string")]
    [InlineData("no exp")]
    [InlineData("unknown kid")]
    [InlineData("other key")]
    [InlineData("task id")]
    [InlineData("study")]
    [InlineData("dataset")]
    [InlineData("image")]
    [InlineData("code hash")]
    [InlineData("resources")]
    [InlineData("permit")]
    [InlineData("researcher")]
    [InlineData("hospitals")]
    public void An_unsigned_or_altered_task_is_refused(string what)
    {
        var task = what switch
        {
            "unknown kid" => SignedPart(Key, kid: "task-signing:9"),
            "other key" => SignedPart(OtherKey),
            "no exp" => SignedPart(Key, editClaims: c => c.Remove("exp")),
            _ => SignedPart(Key)
        };
        var tags = task.Tags!;
        var jws = tags[FederatedTesProfile.SignatureTag];
        var parts = jws.Split('.');
        string Header(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        switch (what)
        {
            case "no tag": tags.Remove(FederatedTesProfile.SignatureTag); break;
            case "garbage": tags[FederatedTesProfile.SignatureTag] = "not.a.jws"; break;
            case "alg none": tags[FederatedTesProfile.SignatureTag] = $"{Header("{\"alg\":\"none\",\"kid\":\"" + Kid + "\"}")}.{parts[1]}."; break;
            case "alg not a string": tags[FederatedTesProfile.SignatureTag] = $"{Header("{\"alg\":1,\"kid\":{}}")}.{parts[1]}.{parts[2]}"; break;
            case "alg HS256": tags[FederatedTesProfile.SignatureTag] = $"{Header("{\"alg\":\"HS256\",\"kid\":\"" + Kid + "\"}")}.{parts[1]}.{parts[2]}"; break;
            case "task id": task.Id = "task-2"; break;
            case "study": tags[FederatedTesProfile.StudyIdTag] = "study-2"; break;
            case "dataset":
                task.Inputs[1].Url = "dataset://other"; task.Inputs[1].Path = "/data/other";
                task.Executors[0].Command = ["run-analysis", "/code/analysis.py", "/data/other", "/outputs/result.json"]; break;
            case "image": task.Executors[0].Image = "federated.local/spms-datalake/federated-runner:2.0.1"; break;
            case "code hash":
                const string other = "def site_analysis(df):\n    return {'n': 0}\n";
                task.Inputs[0].Content = other;
                tags[FederatedTesProfile.CodeSha256Tag] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(other))); break;
            case "resources": task.Resources!.RamGb = 4; break;
            case "permit": tags[FederatedTesProfile.PermitIdTag] = "PERMIT-2"; break;
            case "researcher": tags[FederatedTesProfile.RequestedByTag] = "someone.else"; break;
            case "hospitals": tags[FederatedTesProfile.HospitalsTag] = "1"; break;
        }

        Assert.NotNull(Verify(task));
    }

    [Fact]
    public void A_task_for_another_hospital_is_refused()
    {
        Assert.NotNull(Verify(SignedPart(Key), tre: "tre-b"));
    }
}
