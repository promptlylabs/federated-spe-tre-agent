using FiveSafesTes.Core.Models;
using FiveSafesTes.Core.Models.FederatedTasks;
using FiveSafesTes.Core.Models.Tes;
using Newtonsoft.Json;

namespace Submission.Api.Services
{
    /// <summary>Turns a submitted study version into the part each hospital runs.</summary>
    public static class FederatedStudyFanOut
    {
        /// <summary>
        /// Server-owned fields: callers must not be able to inject state, logs or results into a queued task.
        /// </summary>
        public static void ClearServerOwnedFields(TesTask task)
        {
            task.Id = null;
            task.State = TesState.UNKNOWNEnum;
            task.Logs = null;
            task.CreationTime = null;
        }

        /// <summary>
        /// The task hospital <paramref name="site"/> runs: a deep copy of the submitted task whose <c>fed.sites</c> names only
        /// that hospital and whose <c>fed.hospitals</c> is <paramref name="hospitals"/>, the number of hospitals in the study.
        /// When the study lists each hospital's own dataset (<paramref name="datasetId"/> set), the copy keeps only that
        /// hospital's dataset input, without the name that said whose it is, and its command names that dataset: the hospital
        /// receives an ordinary task with one dataset. Every other byte is as submitted. No signature yet: it is made over this.
        /// </summary>
        public static TesTask HospitalTask(TesTask submitted, string site, int hospitals, string? datasetId)
        {
            var copy = JsonConvert.DeserializeObject<TesTask>(JsonConvert.SerializeObject(submitted))!;
            ClearServerOwnedFields(copy);
            // Parse reads the tag case-insensitively but Tags is case-sensitive: drop every spelling, then set the canonical key.
            // fed.hospitals and fed.signature are the orchestrator's: what the submitter sent never reaches a hospital.
            foreach (var key in copy.Tags!.Keys.Where(k => k.Equals(FederatedTesProfile.SitesTag, StringComparison.OrdinalIgnoreCase)
                         || k.Equals(FederatedTesProfile.HospitalsTag, StringComparison.OrdinalIgnoreCase)
                         || k.Equals(FederatedTesProfile.SignatureTag, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                copy.Tags.Remove(key);
            }
            copy.Tags[FederatedTesProfile.SitesTag] = site;
            copy.Tags[FederatedTesProfile.HospitalsTag] = hospitals.ToString(System.Globalization.CultureInfo.InvariantCulture);

            if (datasetId != null)
            {
                var code = copy.Inputs!.Single(i => i.Path == FederatedTesProfile.CodePath);
                // The same rule the profile matched it by (trimmed, lowercased), so a name it accepted always matches here.
                var own = copy.Inputs!.Single(i => i != code && i.Name?.Trim().ToLowerInvariant() == site);
                own.Name = null;
                copy.Inputs = [code, own];
                var command = copy.Executors![0].Command;
                command[2] = FederatedTesProfile.DataPathPrefix + datasetId;
            }
            return copy;
        }

        /// <summary>
        /// Hospital <paramref name="site"/>'s part of <paramref name="version"/>: its task (<see cref="HospitalTask"/>) with the
        /// orchestrator's signature for it, queued at the version's submission time. The caller sets
        /// <see cref="FederatedTask.Operation"/>, <see cref="FederatedTask.Dataset"/> and the round.
        /// </summary>
        public static FederatedTask BuildPart(TesTask hospitalTask, FederatedStudyVersion version, Tre tre, string site, Guid taskId, string signature)
        {
            hospitalTask.Tags![FederatedTesProfile.SignatureTag] = signature;
            var part = new FederatedTask
            {
                TaskId = taskId,
                TreId = tre.Id,
                TreName = site,
                StudyId = version.StudyId,
                TesTaskJson = JsonConvert.SerializeObject(hospitalTask),
                SubmittedAt = version.SubmittedAt,
                StudyVersion = version
            };
            // Queued on the submitter's request.
            part.MoveTo(FederatedTaskPhase.Queued, version.SubmittedAt,
                version.SubmittedBy is { } by ? FederatedActor.User(by) : FederatedActor.Orchestrator);
            return part;
        }
    }
}
