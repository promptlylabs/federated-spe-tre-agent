using System.Security.Claims;
using FiveSafesTes.Core.Models.FederatedTasks;

namespace Submission.Api.Services
{
    /// <summary>
    /// Who may see a study version. The orchestrator admin sees every version; a submitter (DAAMS's client) only the versions it
    /// submitted, recognised by its Keycloak subject. Another submitter's version is answered as not found, never as forbidden,
    /// so a caller can't tell it exists.
    /// </summary>
    public static class FederatedCallers
    {
        public const string AdminRole = "dare-control-admin";
        public const string SubmitterRole = "dare-federated-submitter";

        /// <summary>Reads every study's trail and views, never a result file, and changes nothing.</summary>
        public const string AuditorRole = "dare-control-auditor";

        /// <summary>The admin or the auditor: every study is visible. Only <see cref="IsAdmin"/> decides who acts as the orchestrator.</summary>
        public static bool SeesEveryStudy(ClaimsPrincipal user) => IsAdmin(user) || user.IsInRole(AuditorRole);

        /// <summary>The admin, whatever other roles the token also has.</summary>
        public static bool IsAdmin(ClaimsPrincipal user) => user.IsInRole(AdminRole);

        /// <summary>
        /// The token's Keycloak subject: sub, or NameIdentifier when the JWT handler maps it (its default). Never the
        /// preferred_username, which can be renamed.
        /// </summary>
        public static string? SubjectOf(ClaimsPrincipal user)
        {
            var sub = user.FindFirst("sub")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            return string.IsNullOrEmpty(sub) ? null : sub;
        }

        public static bool CanSee(FederatedStudyVersion version, ClaimsPrincipal user)
        {
            if (SeesEveryStudy(user)) return true;
            var sub = SubjectOf(user);
            return sub != null && string.Equals(version.SubmitterId, sub, StringComparison.Ordinal);
        }

        public static IQueryable<FederatedStudyVersion> Visible(IQueryable<FederatedStudyVersion> query, ClaimsPrincipal user)
        {
            if (SeesEveryStudy(user)) return query;
            var sub = SubjectOf(user);
            return sub == null ? query.Where(_ => false) : query.Where(v => v.SubmitterId != null && v.SubmitterId == sub);
        }
    }
}
