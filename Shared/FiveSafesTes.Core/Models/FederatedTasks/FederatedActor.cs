using Newtonsoft.Json;

namespace FiveSafesTes.Core.Models.FederatedTasks
{
    /// <summary>
    /// Who did something in a study's audit trail: a person or DAAMS's client (<c>user</c>, by the token's
    /// preferred_username), a hospital (by its TRE name), the orchestrator deciding on its own, or the aggregator.
    /// </summary>
    public sealed record FederatedActor(
        [property: JsonProperty("kind")] string Kind,
        [property: JsonProperty("name")] string Name)
    {
        public const string UserKind = "user";
        public const string HospitalKind = "hospital";
        public const string OrchestratorKind = "orchestrator";
        public const string AggregatorKind = "aggregator";

        public static readonly FederatedActor Orchestrator = new(OrchestratorKind, "orchestrator");

        public static FederatedActor User(string name) => new(UserKind, name);
        public static FederatedActor Hospital(string tre) => new(HospitalKind, tre);
        public static FederatedActor Aggregator(string name) => new(AggregatorKind, name);
    }
}
