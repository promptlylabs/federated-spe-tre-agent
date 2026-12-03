using System.Security.Cryptography;
using System.Text;
using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;
using Xunit;

namespace Agent.Api.Tests.FederatedTasks;

public class FederatedCodeTaskProfileTests
{
    private const string Code = "def site_analysis(df):\n    return {'n': len(df)}\n";

    private static string Sha(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static FederatedIntakeLimits Limits(params string[] images) =>
        new(images.Length == 0 ? ["federated.local/spms-datalake/federated-runner:2.0.0"] : images, 4, 16, 20);

    private static TesTask ValidCodeTask(string code = Code) => new()
    {
        Executors =
        [
            new TesExecutor
            {
                Image = "federated.local/spms-datalake/federated-runner:2.0.0",
                Command = ["run-analysis", "/code/analysis.py", "/data/cohort_2024", "/outputs/result.json"]
            }
        ],
        Inputs =
        [
            new TesInput { Path = "/code/analysis.py", Type = TesFileType.FILEEnum, Content = code },
            new TesInput { Url = "dataset://cohort_2024", Path = "/data/cohort_2024", Type = TesFileType.DIRECTORYEnum }
        ],
        Outputs = [new TesOutput { Path = "/outputs/result.json", Url = "result://", Type = TesFileType.FILEEnum }],
        Resources = new TesResources { CpuCores = 2, RamGb = 8, DiskGb = 10 },
        Tags = new Dictionary<string, string>
        {
            ["fed.sites"] = "tre-a",
            ["fed.study_id"] = "s1",
            ["fed.code_sha256"] = Sha(code)
        }
    };

    [Fact]
    public void Valid_code_task_parses()
    {
        var result = FederatedTesProfile.Parse(ValidCodeTask(), Limits());

        Assert.True(result.IsSuccess, result.ErrorMessage);
        var spec = result.Spec!;
        Assert.Equal("run-analysis", spec.Operation);
        Assert.Equal("cohort_2024", spec.Dataset);
        Assert.Equal(Sha(Code), spec.CodeSha256);
        Assert.Equal("tre-a", spec.TreName);
        Assert.Equal("s1", spec.StudyId);
    }

    [Fact]
    public void BuildCodeTask_ParsesAsCodeTask()
    {
        const string code = "def site_analysis(df): return {'n': 0}\n";

        var result = FederatedTesProfile.Parse(FederatedTesProfile.BuildCodeTask("cohort_2024", code, "study-1", "my-tre"));

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Equal("run-analysis", result.Spec!.Operation);
        Assert.Equal(Sha(code), result.Spec.CodeSha256);
        Assert.Equal("cohort_2024", result.Spec.Dataset);
        Assert.Equal("study-1", result.Spec.StudyId);
        Assert.Equal("my-tre", result.Spec.TreName);
    }

    [Fact]
    public void Valid_code_task_parses_without_limits()
    {
        var task = ValidCodeTask();
        task.Executors[0].Image = "my/other:1";

        var result = FederatedTesProfile.Parse(task);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Equal(Sha(Code), result.Spec!.CodeSha256);
    }

    public static TheoryData<string, Action<TesTask>, string> Violations => new()
    {
        { "env set", t => t.Executors[0].Env = new Dictionary<string, string> { ["PYTHONPATH"] = "/x" },
            "executor env, workdir, stdin, stdout and stderr must not be set" },
        { "workdir set", t => t.Executors[0].Workdir = "/tmp",
            "executor env, workdir, stdin, stdout and stderr must not be set" },
        // TES 1.1 fields: each would change how the run behaves or where its output goes.
        { "ignore_error set", t => t.Executors[0].IgnoreError = true, "executor ignore_error must not be set" },
        { "streamable input", t => t.Inputs[1].Streamable = true, "inputs must not be streamable" },
        { "output path_prefix", t => t.Outputs[0].PathPrefix = "/outputs/", "task must have exactly one output, /outputs/result.json" },
        { "three inputs", t => t.Inputs.Add(new TesInput { Path = "/code/other.py", Type = TesFileType.FILEEnum, Content = "x" }),
            "task must have one code input and one dataset input" },
        { "no code input", t => t.Inputs[0].Path = "/code/main.py",
            "task must have one code input and one dataset input" },
        { "code input with url", t => t.Inputs[0].Url = "https://example.org/analysis.py",
            "the code input must have content and no url" },
        { "code input empty", t => t.Inputs[0].Content = "",
            "the code input must have content and no url" },
        { "code input is a directory", t => t.Inputs[0].Type = TesFileType.DIRECTORYEnum,
            "the code input must be a FILE" },
        { "dataset path differs", t => t.Inputs[1].Path = "/data/other",
            "the dataset input path must be /data/cohort_2024" },
        { "--debug", t => t.Executors[0].Command = ["run-analysis", "--debug", "/code/analysis.py", "/data/cohort_2024", "/outputs/result.json"],
            "executor command must be run-analysis /code/analysis.py /data/<dataset> /outputs/result.json" },
        { "wrong dataset path in command", t => t.Executors[0].Command![2] = "/data/other",
            "executor command must be run-analysis /code/analysis.py /data/<dataset> /outputs/result.json" },
        { "other command", t => t.Executors[0].Command = ["python3", "/code/analysis.py"],
            "executor command must be run-analysis /code/analysis.py /data/<dataset> /outputs/result.json" },
        { "two outputs", t => t.Outputs!.Add(new TesOutput { Path = "/outputs/x.json", Url = "result://", Type = TesFileType.FILEEnum }),
            "task must have exactly one output, /outputs/result.json" },
        { "other output path", t => t.Outputs![0].Path = "/outputs/x.json",
            "task must have exactly one output, /outputs/result.json" },
        { "no outputs", t => t.Outputs = [],
            "task must have exactly one output, /outputs/result.json" },
        { "too many cores", t => t.Resources!.CpuCores = 5, "resources.cpu_cores must be more than 0 and at most 4" },
        { "too much ram", t => t.Resources!.RamGb = 17, "resources.ram_gb must be more than 0 and at most 16" },
        { "too much disk", t => t.Resources!.DiskGb = 21, "resources.disk_gb must be more than 0 and at most 20" },
        { "no code hash", t => t.Tags!.Remove("fed.code_sha256"),
            "tag 'fed.code_sha256' must be a lowercase hex SHA-256" },
        { "no study id", t => t.Tags!.Remove("fed.study_id"), "tag 'fed.study_id' is required" },
        { "resource zones", t => t.Resources!.Zones = ["eu-west-1a"], "resources may only set cpu_cores, ram_gb and disk_gb" },
        { "resource backend parameters", t => t.Resources!.BackendParameters = new Dictionary<string, string> { ["x"] = "y" },
            "resources may only set cpu_cores, ram_gb and disk_gb" },
        { "resource preemptible", t => t.Resources!.Preemptible = true, "resources may only set cpu_cores, ram_gb and disk_gb" },
        { "output url elsewhere", t => t.Outputs![0].Url = "https://example.org/upload", "the output url must be result://" },
        { "output url missing", t => t.Outputs![0].Url = null!, "the output url must be result://" },
        { "null code hash", t => t.Tags!["fed.code_sha256"] = null!,
            "tag 'fed.code_sha256' must be a lowercase hex SHA-256" },
        { "volumes", t => t.Volumes = ["/data/c1", "/outputs"], "task must not declare volumes" },
        { "dataset input with content", t => t.Inputs[1].Content = "age\n1\n", "the dataset input must not have content" },
    };

    [Theory]
    [MemberData(nameof(Violations))]
    public void Rule_violations_are_invalid_task(string name, Action<TesTask> breakIt, string message)
    {
        var task = ValidCodeTask();
        breakIt(task);

        var result = FederatedTesProfile.Parse(task, Limits());

        Assert.False(result.IsSuccess, name);
        Assert.Equal("invalid_task", result.ErrorCode);
        Assert.Equal(message, result.ErrorMessage);
    }

    // Refusals DAAMS can expect have their own code and a message for the researcher that repeats nothing submitted.
    [Theory]
    [InlineData("image", "image_not_approved", "the analysis must run in an approved runner image")]
    [InlineData("hash", "code_hash_mismatch", "the analysis file changed after its hash was taken; submit it again")]
    [InlineData("size", "code_too_large", "the analysis file is larger than 256 KiB")]
    public void Refusals_DAAMS_can_expect_have_their_own_code(string what, string code, string message)
    {
        var task = what == "size" ? ValidCodeTask(new string('a', 262145)) : ValidCodeTask();
        if (what == "image") task.Executors[0].Image = "federated.local/spms-datalake/federated-runner:2.0.1";
        if (what == "hash") task.Tags!["fed.code_sha256"] = Sha("print(1)\n");

        var result = FederatedTesProfile.Parse(task, Limits());

        Assert.Equal((code, message), (result.ErrorCode, result.ErrorMessage));
    }

    [Fact]
    public void Empty_approved_list_rejects_every_code_task()
    {
        var result = FederatedTesProfile.Parse(ValidCodeTask(), new FederatedIntakeLimits([], 4, 16, 20));

        Assert.Equal("invalid_task", result.ErrorCode);
        Assert.Equal("no runner image is approved", result.ErrorMessage);
    }

    [Fact]
    public void Invalid_dataset_name_in_code_task()
    {
        var task = ValidCodeTask();
        task.Inputs[1].Url = "dataset://Bad Name";

        var result = FederatedTesProfile.Parse(task, Limits());

        Assert.Equal("invalid_dataset_name", result.ErrorCode);
    }

    [Fact]
    public void Code_over_256_KiB_is_rejected()
    {
        var atLimit = FederatedTesProfile.Parse(ValidCodeTask(new string('a', 262144)), Limits());
        var over = FederatedTesProfile.Parse(ValidCodeTask(new string('a', 262145)), Limits());

        Assert.True(atLimit.IsSuccess, atLimit.ErrorMessage);
        Assert.Equal("code_too_large", over.ErrorCode);
    }

    [Fact]
    public void Code_size_and_hash_use_utf8_bytes()
    {
        var accented = FederatedTesProfile.Parse(ValidCodeTask("# é\n" + Code), Limits());
        // 131073 chars, 262146 UTF-8 bytes.
        var tooLong = FederatedTesProfile.Parse(ValidCodeTask(new string('é', 131073)), Limits());

        Assert.True(accented.IsSuccess, accented.ErrorMessage);
        Assert.Equal("code_too_large", tooLong.ErrorCode);
    }

    [Fact]
    public void Uppercase_code_sha256_is_rejected()
    {
        var task = ValidCodeTask();
        task.Tags!["fed.code_sha256"] = Sha(Code).ToUpperInvariant();

        var result = FederatedTesProfile.Parse(task, Limits());

        Assert.Equal("tag 'fed.code_sha256' must be a lowercase hex SHA-256", result.ErrorMessage);
    }

    [Fact]
    public void Inputs_in_either_order_are_accepted()
    {
        var task = ValidCodeTask();
        task.Inputs.Reverse();

        var result = FederatedTesProfile.Parse(task, Limits());

        Assert.True(result.IsSuccess, result.ErrorMessage);
    }

    [Fact]
    public void Resources_may_be_absent()
    {
        var task = ValidCodeTask();
        task.Resources = null;

        Assert.True(FederatedTesProfile.Parse(task, Limits()).IsSuccess);
    }

    [Theory]
    [InlineData("PERMIT-2026-000482", "ana.silva", null)]
    [InlineData(null, null, null)]
    [InlineData("Pedido 12/2026", "ana", null)]  // written by hand in Lake Admin: free text, slash and spaces included
    [InlineData("a/b", "ana", null)]
    [InlineData("../x", "ana", "invalid_task")]  // a proxy that decodes %2F before routing would read a path segment ".."
    [InlineData("a/./b", "ana", "invalid_task")]
    [InlineData("a/.../b", "ana", null)]
    [InlineData("P\u202E1", "ana", "invalid_task")] // right-to-left override: shows the number reversed
    [InlineData("P\u200B1", "ana", "invalid_task")] // zero-width space
    [InlineData("-x", "ana", null)]
    [InlineData("..", "ana", "invalid_task")]   // would change the lookup's path
    [InlineData(".", "ana", "invalid_task")]
    [InlineData("   ", "ana", "invalid_task")]
    [InlineData(" P-1", "ana", "invalid_task")]  // a space before or after: DAAMS would answer 404 with no hint why
    [InlineData("P-1 ", "ana", "invalid_task")]
    [InlineData("P\n1", "ana", "invalid_task")]
    [InlineData("", "ana", "invalid_task")]
    [InlineData("pppppppppppppppppppppppppppppppppppppppppppppppppp1", "ana", "invalid_task")]
    [InlineData("P-1", "", "invalid_task")]
    [InlineData("P-1", "ana\nx", "invalid_task")]
    public void Parse_reads_permit_and_researcher_tags(string? permit, string? researcher, string? expectedError)
    {
        var task = ValidCodeTask();
        if (permit != null) task.Tags!["fed.permit_id"] = permit;
        if (researcher != null) task.Tags!["fed.requested_by"] = researcher;

        var result = FederatedTesProfile.Parse(task, Limits());

        Assert.Equal(expectedError, result.ErrorCode);
        if (expectedError == null)
        {
            Assert.Equal(permit, result.Spec!.PermitId);
            Assert.Equal(researcher, result.Spec!.RequestedBy);
        }
    }

    // A lone surrogate is not text: it can't be escaped into DAAMS's URL or signed. Built here, as xUnit replaces it in
    // InlineData before the test sees it.
    [Fact]
    public void A_permit_number_with_a_lone_surrogate_is_refused()
    {
        var task = ValidCodeTask();
        task.Tags!["fed.permit_id"] = "P" + (char)0xD800 + "1";
        task.Tags!["fed.requested_by"] = "ana";

        Assert.Equal("invalid_task", FederatedTesProfile.Parse(task, Limits()).ErrorCode);
    }

    // Informational at a hospital (no intake limits): a value it can't read is left out, never a reason to refuse the task.
    [Theory]
    [InlineData("P\n1", "ana")]
    [InlineData("P-1", "ana\nx")]
    public void A_hospital_ignores_an_unreadable_permit_or_researcher(string permit, string researcher)
    {
        var task = ValidCodeTask();
        task.Tags!["fed.permit_id"] = permit;
        task.Tags!["fed.requested_by"] = researcher;

        var result = FederatedTesProfile.Parse(task);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.Equal(permit.Contains('\n') ? null : permit, result.Spec!.PermitId);
        Assert.Equal(researcher.Contains('\n') ? null : researcher, result.Spec!.RequestedBy);
    }

    [Fact]
    public void Parse_refuses_a_researcher_over_256_characters()
    {
        var task = ValidCodeTask();
        task.Tags!["fed.permit_id"] = "P-1";
        task.Tags!["fed.requested_by"] = new string('r', 257);

        Assert.Equal("invalid_task", FederatedTesProfile.Parse(task, Limits()).ErrorCode);
    }

    [Fact]
    public void Parse_reads_permit_tags_case_insensitively()
    {
        var task = ValidCodeTask();
        task.Tags!["Fed.Permit_Id"] = "P-1";
        task.Tags!["FED.REQUESTED_BY"] = "ana";

        var spec = FederatedTesProfile.Parse(task, Limits()).Spec!;

        Assert.Equal(("P-1", "ana"), (spec.PermitId, spec.RequestedBy));
    }

    // A study can list each hospital's own dataset: one input per hospital, named by the hospital, and the command naming
    // /data, the folder that holds them all. Every rule of the form refuses with invalid_task.
    private static TesTask PerHospital() =>
        FederatedTesProfile.BuildPerHospitalCodeTask(Code, "study-1", [("tre-a", "ds-a"), ("tre-b", "ds-b")]);

    [Fact]
    public void Per_hospital_form_gives_each_hospital_its_dataset()
    {
        var task = FederatedTesProfile.BuildPerHospitalCodeTask(Code, "study-1", [("Tre-A", "ds-a"), ("tre-b", "ds-b")]);
        task.Tags!["fed.sites"] = "tre-a|TRE-B";

        var spec = FederatedTesProfile.Parse(task).Spec!;

        Assert.Equal(("ds-a", "ds-b"), (spec.DatasetFor("tre-a"), spec.DatasetFor("tre-b")));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("twice")]
    [InlineData("unnamed")]
    [InlineData("shared command")]
    [InlineData("wrong path")]
    [InlineData("content")]
    public void Per_hospital_form_is_refused_when_broken(string how)
    {
        var task = PerHospital();
        var datasets = task.Inputs!.Where(i => i.Url != null).ToList();
        switch (how)
        {
            case "missing": task.Inputs!.Remove(datasets[1]); break;
            case "extra": task.Inputs!.Add(new TesInput { Name = "tre-c", Url = "dataset://ds-c", Path = "/data/ds-c", Type = TesFileType.DIRECTORYEnum }); break;
            case "twice": datasets[1].Name = "tre-a"; break;
            case "unnamed": datasets[1].Name = null; break;
            case "shared command": task.Executors![0].Command = ["run-analysis", "/code/analysis.py", "/data/ds-a", "/outputs/result.json"]; break;
            case "wrong path": datasets[1].Path = "/data/other"; break;
            case "content": datasets[1].Content = "age\n1"; break;
        }

        var parsed = FederatedTesProfile.Parse(task);

        Assert.False(parsed.IsSuccess);
        Assert.Equal("invalid_task", parsed.ErrorCode);
    }

    [Fact]
    public void Per_hospital_form_refuses_an_invalid_dataset_id()
    {
        var task = PerHospital();
        var b = task.Inputs!.Single(i => i.Name == "tre-b");
        b.Url = "dataset://Bad Name";
        b.Path = "/data/Bad Name";

        Assert.Equal("invalid_dataset_name", FederatedTesProfile.Parse(task).ErrorCode);
    }

    // A task with one dataset and no hospital names is the single-dataset form, whatever its command: a command naming /data
    // gets the command message, as it always did.
    [Fact]
    public void A_single_unnamed_dataset_with_the_data_folder_command_gets_the_command_message()
    {
        var task = ValidCodeTask();
        task.Executors![0].Command = ["run-analysis", "/code/analysis.py", "/data", "/outputs/result.json"];

        var parsed = FederatedTesProfile.Parse(task);

        Assert.Equal(("invalid_task", "executor command must be run-analysis /code/analysis.py /data/<dataset> /outputs/result.json"),
            (parsed.ErrorCode, parsed.ErrorMessage));
    }

    [Fact]
    public void A_name_on_the_shared_dataset_input_is_ignored()
    {
        var task = ValidCodeTask();
        task.Inputs![1].Name = "anything";

        var spec = FederatedTesProfile.Parse(task).Spec!;

        Assert.Equal(("cohort_2024", (IReadOnlyDictionary<string, string>?)null), (spec.Dataset, spec.HospitalDatasets));
    }
}
