using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FiveSafesTes.Core.Models.Tes;

namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>
    /// The restricted TES "federated profile": validates a <see cref="TesTask"/> and converts it to a
    /// <see cref="FederatedTaskSpec"/>, and builds a task that passes (<see cref="BuildCodeTask"/>).
    /// </summary>
    public static class FederatedTesProfile
    {
        public const string DatasetUrlScheme = "dataset://";

        public const string SitesTag = "fed.sites";
        public const string StudyIdTag = "fed.study_id";
        public const string CodeSha256Tag = "fed.code_sha256";
        public const string RoundTag = "fed.round";

        /// <summary>
        /// Informational: the number of hospitals in the study, set by the orchestrator on each hospital's part (whatever the
        /// submitter sent), so the hospital's reviewer knows when the result is released on its own. Never required or
        /// validated: a node must not refuse a task without it.
        /// </summary>
        public const string HospitalsTag = "fed.hospitals";

        /// <summary>Optional: the submitter's key that makes a submission idempotent. 1–128 of [A-Za-z0-9._:-].</summary>
        public const string RequestIdTag = "fed.request_id";

        /// <summary>
        /// The orchestrator's signature on a hospital's task (see <see cref="TaskSignature"/>). Set by the orchestrator when it
        /// builds the part; a value the submitter sends is replaced. A node must refuse a task without a valid one.
        /// </summary>
        public const string SignatureTag = "fed.signature";

        private static readonly System.Text.RegularExpressions.Regex RequestIdPattern =
            new(@"^[A-Za-z0-9._:-]{1,128}\z", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// The data permit the study runs under, as DAAMS knows it: 1–50 of [A-Za-z0-9._-], starting with a letter or digit
        /// (so "." and ".." can't change the DAAMS lookup's path). Intake requires it and checks it with DAAMS; at a hospital
        /// it is informational, and a node must not refuse a task without it or with a value it can't read.
        /// </summary>
        public const string PermitIdTag = "fed.permit_id";

        /// <summary>
        /// The researcher behind the study, as DAAMS knows them: 1–256 characters, no control characters. Required at
        /// intake; informational at a hospital.
        /// </summary>
        public const string RequestedByTag = "fed.requested_by";

        private const int MaxRequestedByLength = 256;

        private const int MaxPermitIdLength = 50;

        /// <summary>
        /// A permit number as DAAMS writes it: generated (PT-HDAB-YYYY-NNNNN) or typed by hand in Lake Admin, free text that may
        /// hold a slash or a space. 1 to 50 UTF-16 code units, with no whitespace at either end; no control, invisible or direction-changing
        /// characters (Unicode Cc, Cf, Zl, Zp) and no lone surrogates; and no "." or ".." between slashes. The number is escaped
        /// into one path segment of DAAMS's lookup, but a proxy that decodes %2F before routing would read those as path steps.
        /// </summary>
        private static bool IsValidPermitId(string? value)
        {
            // No space before or after: DAAMS would look the number up with it and answer 404, with no hint why.
            if (string.IsNullOrWhiteSpace(value) || value.Length > MaxPermitIdLength
                || char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1])) return false;
            for (var i = 0; i < value.Length; i++)
            {
                if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    i++;
                    continue;
                }
                if (char.IsSurrogate(value[i])) return false;
                if (char.GetUnicodeCategory(value[i]) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
            }
            return !value.Split('/').Any(segment => segment is "." or "..");
        }

        // Code tasks: the researcher's file, run by run-analysis in an approved runner image.
        public const string RunAnalysisCommand = "run-analysis";
        public const string CodePath = "/code/analysis.py";
        public const string DataPathPrefix = "/data/";
        /// <summary>The folder that holds every dataset: what the command names when each hospital has its own.</summary>
        public const string DataRoot = "/data";
        public const string ResultPath = "/outputs/result.json";

        /// <summary>
        /// The only output url a code task may give. TES requires a url; a real address could let a runtime upload the
        /// result past output approval, so none is accepted. The result leaves through output approval and ReportResult.
        /// </summary>
        public const string ResultUrl = "result://";
        public const int MaxSites = 20;
        public const int MaxCodeBytes = 262144;

        private static readonly Regex Sha256Pattern = new(@"^[0-9a-f]{64}\z", RegexOptions.Compiled);

        /// <summary>
        /// Applies the code-task rules in order; the first failure wins. Every federated task is a code task: the
        /// researcher's file, run by run-analysis in a runner image. <paramref name="intake"/> carries the
        /// orchestrator's approved runner images and resource limits; the Agent passes none, and its own ApprovedImages
        /// decides which images it runs.
        /// </summary>
        public static FederatedTaskParseResult Parse(TesTask task, FederatedIntakeLimits? intake = null)
        {
            // Executors
            if (task.Executors == null || task.Executors.Count != 1)
                return Fail(FederatedTaskErrorCodes.InvalidTask, "task must have exactly one executor");
            var executor = task.Executors[0];
            if (executor == null)
                return Fail(FederatedTaskErrorCodes.InvalidTask, "executor must not be null");

            return ParseCodeTask(task, executor, intake);
        }

        // Code tasks: exactly `run-analysis /code/analysis.py /data/<dataset> /outputs/result.json`, the code inline.
        private static FederatedTaskParseResult ParseCodeTask(TesTask task, TesExecutor executor, FederatedIntakeLimits? intake)
        {
            // Image: at intake it must be an approved runner image. The Agent checks its own ApprovedImages later.
            if (intake != null)
            {
                if (intake.ApprovedRunnerImages.Count == 0)
                    return Fail(FederatedTaskErrorCodes.InvalidTask, "no runner image is approved");
                if (!intake.ApprovedRunnerImages.Contains(executor.Image, StringComparer.Ordinal))
                    return Fail(FederatedTaskErrorCodes.ImageNotApproved, "the analysis must run in an approved runner image");
            }

            // Nothing that could change how the code runs.
            if (executor.Env is { Count: > 0 } || !string.IsNullOrEmpty(executor.Workdir) || !string.IsNullOrEmpty(executor.Stdin)
                || !string.IsNullOrEmpty(executor.Stdout) || !string.IsNullOrEmpty(executor.Stderr))
                return Fail(FederatedTaskErrorCodes.InvalidTask, "executor env, workdir, stdin, stdout and stderr must not be set");
            if (executor.IgnoreError == true)
                return Fail(FederatedTaskErrorCodes.InvalidTask, "executor ignore_error must not be set");
            if (task.Inputs?.Any(i => i?.Streamable == true) == true)
                return Fail(FederatedTaskErrorCodes.InvalidTask, "inputs must not be streamable");
            if (task.Volumes is { Count: > 0 })
                return Fail(FederatedTaskErrorCodes.InvalidTask, "task must not declare volumes");

            // Inputs: the code and the dataset, in any order. Checked before the command, which names the dataset path. A study
            // either names one dataset for every hospital, or lists each hospital's own (the command then names DataRoot, and
            // each dataset input names its hospital in TES's own `name` field).
            var inputs = task.Inputs is { Count: >= 2 } && task.Inputs.All(i => i != null) ? task.Inputs : [];
            var codeInputs = inputs.Where(i => i.Path == CodePath).ToList();
            var code = codeInputs.Count == 1 ? codeInputs[0] : null;
            var dataInputs = inputs.Where(i => i != code).ToList();
            // The per-hospital form: the command names DataRoot and the dataset inputs name hospitals. One unnamed dataset is the
            // single-dataset form whatever the command says, so a wrong command there gets the usual command message.
            var perHospital = executor.Command is { Count: 4 } && executor.Command[2] == DataRoot
                && (dataInputs.Count > 1 || dataInputs.Any(i => !string.IsNullOrWhiteSpace(i.Name)));
            if (code == null || dataInputs.Count == 0
                || dataInputs.Any(i => i.Url == null || !i.Url.StartsWith(DatasetUrlScheme, StringComparison.Ordinal))
                || (!perHospital && dataInputs.Count != 1))
                return Fail(FederatedTaskErrorCodes.InvalidTask, perHospital
                    ? "task must have one code input and one dataset input for each hospital"
                    : "task must have one code input and one dataset input");
            if (code.Type != TesFileType.FILEEnum)
                return Fail(FederatedTaskErrorCodes.InvalidTask, "the code input must be a FILE");
            if (string.IsNullOrEmpty(code.Content) || !string.IsNullOrEmpty(code.Url))
                return Fail(FederatedTaskErrorCodes.InvalidTask, "the code input must have content and no url");
            var codeBytes = Encoding.UTF8.GetBytes(code.Content);
            if (codeBytes.Length > MaxCodeBytes)
                return Fail(FederatedTaskErrorCodes.CodeTooLarge, "the analysis file is larger than 256 KiB");

            foreach (var data in dataInputs)
            {
                if (DatasetInputProblem(data) is { } problem) return problem;
            }

            Dictionary<string, string>? hospitalDatasets = null;
            string dataset;
            string dataPath;
            if (perHospital)
            {
                hospitalDatasets = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var data in dataInputs)
                {
                    if (string.IsNullOrWhiteSpace(data.Name))
                        return Fail(FederatedTaskErrorCodes.InvalidTask, "in a study with a dataset per hospital, every dataset input must name its hospital");
                    if (!hospitalDatasets.TryAdd(data.Name.Trim().ToLowerInvariant(), data.Url!.Substring(DatasetUrlScheme.Length)))
                        return Fail(FederatedTaskErrorCodes.InvalidTask, "a hospital has more than one dataset input");
                }
                dataset = string.Empty;
                dataPath = DataRoot;
            }
            else
            {
                // The shared form: one dataset for every hospital. A name on its input is valid TES and is not used.
                dataset = dataInputs[0].Url!.Substring(DatasetUrlScheme.Length);
                dataPath = DataPathPrefix + dataset;
            }

            // Command: exactly run-analysis and the three paths. No --debug: its traceback can hold data values.
            string[] expected = [RunAnalysisCommand, CodePath, dataPath, ResultPath];
            if (executor.Command == null || !executor.Command.SequenceEqual(expected, StringComparer.Ordinal))
                return Fail(FederatedTaskErrorCodes.InvalidTask, perHospital
                    ? $"executor command must be {RunAnalysisCommand} {CodePath} {DataRoot} {ResultPath} for a dataset per hospital"
                    : $"executor command must be {RunAnalysisCommand} {CodePath} {DataPathPrefix}<dataset> {ResultPath}");

            // Outputs: the one file the result may leave in, with a url that points nowhere.
            if (task.Outputs is not { Count: 1 } || task.Outputs[0] is not { } output
                || output.Path != ResultPath || output.Type != TesFileType.FILEEnum || !string.IsNullOrEmpty(output.PathPrefix))
                return Fail(FederatedTaskErrorCodes.InvalidTask, $"task must have exactly one output, {ResultPath}");
            if (output.Url != ResultUrl)
                return Fail(FederatedTaskErrorCodes.InvalidTask, $"the output url must be {ResultUrl}");

            // Resources: only cpu, memory and disk; the rest would be passed to a runtime unchecked.
            if (task.Resources is { } given && (given.Zones is { Count: > 0 } || given.BackendParameters is { Count: > 0 }
                    || given.Preemptible != null || given.BackendParametersStrict != null))
                return Fail(FederatedTaskErrorCodes.InvalidTask, "resources may only set cpu_cores, ram_gb and disk_gb");

            // Resource limits: checked at intake only, and only those given.
            if (intake != null && task.Resources is { } resources)
            {
                if (OutOfRange("cpu_cores", resources.CpuCores, intake.MaxCpuCores) is { } cpu) return cpu;
                if (OutOfRange("ram_gb", resources.RamGb, intake.MaxRamGb) is { } ram) return ram;
                if (OutOfRange("disk_gb", resources.DiskGb, intake.MaxDiskGb) is { } disk) return disk;
            }

            // Tags: the TRE and study, plus the hash of the code that runs.
            if (ReadTags(task, out var tags, out var sites, out var studyId) is { } tagFailure)
                return tagFailure;
            if (!tags.TryGetValue(CodeSha256Tag, out var codeSha) || codeSha is null || !Sha256Pattern.IsMatch(codeSha))
                return Fail(FederatedTaskErrorCodes.InvalidTask, $"tag '{CodeSha256Tag}' must be a lowercase hex SHA-256");
            if (codeSha != Convert.ToHexStringLower(SHA256.HashData(codeBytes)))
                return Fail(FederatedTaskErrorCodes.CodeHashMismatch, "the analysis file changed after its hash was taken; submit it again");

            // A dataset per hospital: exactly the hospitals of the study, each once.
            if (hospitalDatasets != null && !hospitalDatasets.Keys.ToHashSet().SetEquals(sites))
                return Fail(FederatedTaskErrorCodes.InvalidTask, "each hospital of the study needs exactly one dataset input, and no other hospital may have one");

            // A study version runs one round of analysis; later rounds (federated learning) come after the PoC.
            if (tags.TryGetValue(RoundTag, out var round) && round != "1")
                return Fail(FederatedTaskErrorCodes.InvalidTask, $"tag '{RoundTag}' must be 1: a study version runs one round");

            string? requestId = null;
            if (tags.TryGetValue(RequestIdTag, out var requested))
            {
                if (requested is null || !RequestIdPattern.IsMatch(requested))
                    return Fail(FederatedTaskErrorCodes.InvalidTask,
                        $"tag '{RequestIdTag}' must be 1 to 128 letters, digits or the characters . _ : -");
                requestId = requested;
            }

            // Intake (with its limits) refuses a malformed permit or researcher. At a hospital they are informational: a value
            // the node can't read is left out, never a reason to refuse the task.
            string? permitId = null;
            if (tags.TryGetValue(PermitIdTag, out var permit))
            {
                if (IsValidPermitId(permit))
                    permitId = permit;
                else if (intake is not null)
                    return Fail(FederatedTaskErrorCodes.InvalidTask,
                        $"tag '{PermitIdTag}' must be 1 to {MaxPermitIdLength} characters, not starting or ending with a space, without control or invisible characters, and with no '.' or '..' between slashes");
            }

            string? requestedBy = null;
            if (tags.TryGetValue(RequestedByTag, out var researcher))
            {
                if (!string.IsNullOrWhiteSpace(researcher) && researcher.Length <= MaxRequestedByLength && !researcher.Any(char.IsControl))
                    requestedBy = researcher;
                else if (intake is not null)
                    return Fail(FederatedTaskErrorCodes.InvalidTask,
                        $"tag '{RequestedByTag}' must be 1 to {MaxRequestedByLength} characters, without control characters");
            }

            var spec = new FederatedTaskSpec(RunAnalysisCommand, dataset, studyId, sites, codeSha)
            {
                Round = 1, RequestId = requestId, PermitId = permitId, RequestedBy = requestedBy, HospitalDatasets = hospitalDatasets
            };
            return new FederatedTaskParseResult(spec, null, null);
        }

        /// <summary>A dataset input's own rules: a valid name, at /data/&lt;name&gt;, a DIRECTORY, with no content.</summary>
        private static FederatedTaskParseResult? DatasetInputProblem(TesInput data)
        {
            var dataset = data.Url!.Substring(DatasetUrlScheme.Length);
            if (!FederatedTaskNames.IsValidDatasetName(dataset))
                return Fail(FederatedTaskErrorCodes.InvalidDatasetName, "invalid dataset name");
            if (data.Path != DataPathPrefix + dataset)
                return Fail(FederatedTaskErrorCodes.InvalidTask, $"the dataset input path must be {DataPathPrefix + dataset}");
            if (data.Type != TesFileType.DIRECTORYEnum)
                return Fail(FederatedTaskErrorCodes.InvalidTask, "the dataset input must be a DIRECTORY");
            // In TES, content wins over url: a dataset input with content would bring its own data.
            if (!string.IsNullOrEmpty(data.Content))
                return Fail(FederatedTaskErrorCodes.InvalidTask, "the dataset input must not have content");
            return null;
        }

        private static FederatedTaskParseResult? OutOfRange(string field, double? value, double max)
        {
            if (value is not { } v || (double.IsFinite(v) && v > 0 && v <= max))
                return null;
            return Fail(FederatedTaskErrorCodes.InvalidTask,
                $"resources.{field} must be more than 0 and at most {max.ToString(CultureInfo.InvariantCulture)}");
        }

        /// <summary>
        /// The fed.* tags every task needs. <paramref name="sites"/> is the '|' list of hospitals, each trimmed and
        /// lowercased, in the submitted order. Returns null when they are valid, otherwise the failure.
        /// </summary>
        private static FederatedTaskParseResult? ReadTags(
            TesTask task, out Dictionary<string, string> tags, out IReadOnlyList<string> sites, out string studyId)
        {
            tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            sites = [];
            studyId = string.Empty;
            foreach (var tag in task.Tags ?? [])
            {
                if (!tags.TryAdd(tag.Key, tag.Value))
                    return Fail(FederatedTaskErrorCodes.InvalidTask, "duplicate tag key");
            }

            // One or more hospitals separated by '|'. Existence is checked later.
            if (!tags.TryGetValue(SitesTag, out var sitesTag) || string.IsNullOrWhiteSpace(sitesTag))
                return Fail(FederatedTaskErrorCodes.InvalidTask, $"tag '{SitesTag}' must name at least one TRE");
            if (!tags.TryGetValue(StudyIdTag, out var study) || string.IsNullOrWhiteSpace(study))
                return Fail(FederatedTaskErrorCodes.InvalidTask, $"tag '{StudyIdTag}' is required");
            if (sitesTag.Length > FederatedResultLimits.MaxStringLength || study.Length > FederatedResultLimits.MaxStringLength)
                return Fail(FederatedTaskErrorCodes.InvalidTask,
                    $"tags '{SitesTag}' and '{StudyIdTag}' must be at most {FederatedResultLimits.MaxStringLength} characters");

            var names = sitesTag.Split('|').Select(n => n.Trim().ToLowerInvariant()).ToList();
            if (names.Any(n => n.Length == 0))
                return Fail(FederatedTaskErrorCodes.InvalidTask, $"tag '{SitesTag}' must not contain an empty TRE name");
            if (names.Distinct().Count() != names.Count)
                return Fail(FederatedTaskErrorCodes.InvalidTask, $"tag '{SitesTag}' must not name a TRE twice");
            if (names.Count > MaxSites)
                return Fail(FederatedTaskErrorCodes.InvalidTask, $"tag '{SitesTag}' must name at most {MaxSites} TREs");

            sites = names;
            studyId = study;
            return null;
        }

        /// <summary>
        /// Builds a code task that passes <see cref="Parse"/>: the exact run-analysis command, the code inline, the
        /// dataset, the result output and the fed.* tags with the code's SHA-256.
        /// </summary>
        public static TesTask BuildCodeTask(string dataset, string code, string studyId, string treName,
            string image = "python-runner:1")
        {
            var dataPath = DataPathPrefix + dataset;
            return new TesTask
            {
                Executors = [new TesExecutor { Image = image, Command = [RunAnalysisCommand, CodePath, dataPath, ResultPath] }],
                Inputs =
                [
                    new TesInput { Path = CodePath, Type = TesFileType.FILEEnum, Content = code },
                    new TesInput { Url = DatasetUrlScheme + dataset, Path = dataPath, Type = TesFileType.DIRECTORYEnum }
                ],
                Outputs = [new TesOutput { Path = ResultPath, Url = ResultUrl, Type = TesFileType.FILEEnum }],
                Tags = new Dictionary<string, string>
                {
                    [SitesTag] = treName,
                    [StudyIdTag] = studyId,
                    [CodeSha256Tag] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(code)))
                }
            };
        }

        /// <summary>
        /// Builds a code task that lists each hospital's own dataset (the per-hospital form that passes <see cref="Parse"/>):
        /// one dataset input per hospital, named by the hospital, and the command naming <see cref="DataRoot"/>.
        /// </summary>
        public static TesTask BuildPerHospitalCodeTask(string code, string studyId, IReadOnlyList<(string Site, string Dataset)> datasets,
            string image = "python-runner:1")
        {
            var task = BuildCodeTask(datasets[0].Dataset, code, studyId, string.Join('|', datasets.Select(d => d.Site)), image);
            task.Executors![0].Command = [RunAnalysisCommand, CodePath, DataRoot, ResultPath];
            task.Inputs = [task.Inputs![0], ..datasets.Select(d => new TesInput
            {
                Name = d.Site, Url = DatasetUrlScheme + d.Dataset, Path = DataPathPrefix + d.Dataset, Type = TesFileType.DIRECTORYEnum
            })];
            return task;
        }

        private static FederatedTaskParseResult Fail(string code, string message) =>
            new(null, code, message);
    }
}
