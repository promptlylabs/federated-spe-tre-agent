namespace Submission.Api.Services.Contract
{
    public interface IKeycloakAdminService
    {
        Task<(string clientUuid, string clientId, string clientSecret)> CreateServiceAccountAsync(string treName);
        Task<bool> DeleteServiceAccountAsync(string clientUuid);
        Task<string> GetServiceAccountTokenAsync(string clientId, string clientSecret);

        /// <summary>Clears the realm's key cache, so a removed client key stops working at once. Throws when Keycloak refuses.</summary>
        Task ClearKeysCacheAsync();
    }
}
