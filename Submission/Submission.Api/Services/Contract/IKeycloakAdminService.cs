namespace Submission.Api.Services.Contract
{
    public interface IKeycloakAdminService
    {
        /// <summary>Creates (or reuses) the TRE's Keycloak client; it logs in with its key (private_key_jwt), so it has no secret.</summary>
        Task<(string clientUuid, string clientId)> CreateServiceAccountAsync(string treName);
        Task<bool> DeleteServiceAccountAsync(string clientUuid);

        /// <summary>Clears the realm's key cache, so a removed client key stops working at once. Throws when Keycloak refuses.</summary>
        Task ClearKeysCacheAsync();
    }
}
