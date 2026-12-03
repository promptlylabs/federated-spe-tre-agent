using Newtonsoft.Json;

namespace Submission.Api.Models
{
    /// <summary>
    /// The body of <c>POST /api/FederatedTask/Halt</c>, as Lake Admin sends it: <c>{"type": "administrator", "administrator": "&lt;name&gt;",
    /// "reason": "&lt;reason&gt;"}</c> when DAAMS's administrator halts a study, or <c>{"type": "permit_revoked"}</c> when its permit was
    /// revoked.
    /// </summary>
    public sealed class FederatedHaltRequest
    {
        public const string TypeAdministrator = "administrator";
        public const string TypePermitRevoked = "permit_revoked";
        public const int MaxAdministratorLength = 256;
        public const int MaxReasonLength = 2000;

        [JsonProperty("type")] public string? Type { get; set; }
        [JsonProperty("administrator")] public string? Administrator { get; set; }
        [JsonProperty("reason")] public string? Reason { get; set; }
    }
}
