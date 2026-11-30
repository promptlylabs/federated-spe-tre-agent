namespace Submission.Api.Models
{
    /// <summary>
    /// Where intake checks a study's data permit: the DAAMS permit read API and the orchestrator's key for it. With no
    /// <see cref="BaseUrl"/>, every federated study is refused with permit_unavailable; there is no switch to skip the check.
    /// </summary>
    public class DaamsSettings
    {
        public const string SectionName = "DaamsSettings";

        public string? BaseUrl { get; set; }

        /// <summary>Sent as the X-API-Key header. Never logged.</summary>
        public string? ApiKey { get; set; }

        /// <summary>The longest one attempt may take. The whole lookup, retries included, stays under 5 seconds.</summary>
        public int TimeoutSeconds { get; set; } = 1;
    }
}
