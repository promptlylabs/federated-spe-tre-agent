using FiveSafesTes.Core.Models;
using FiveSafesTes.Core.Models.FederatedTasks;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Submission.Api.Repositories.DbContexts;
using Submission.Api.Services.Contract;

namespace Submission.Api.Services
{
    /// <summary>
    /// Node keys expire like certificates (spec TC-06). The JWKS leaves a key out from its expiry date; this removes it from
    /// the registry as "expired", records it and clears Keycloak's key cache, so a key Keycloak already knew stops logging in
    /// too. What it signed before stays valid, as with a rotated key.
    /// </summary>
    public static class FederatedKeyExpiry
    {
        /// <summary>
        /// Removes every current key past its expiry date, as of that date, with one audit entry each, and clears Keycloak's
        /// key cache once when any was removed. Saved here.
        /// </summary>
        /// <returns>The current keys that expire within <paramref name="warnDays"/>, soonest first.</returns>
        public static async Task<IReadOnlyList<FederatedKey>> SweepAsync(ApplicationDbContext db, IKeycloakAdminService keycloak,
            DateTime nowUtc, int warnDays, CancellationToken ct)
        {
            var expired = await db.FederatedKeys.Where(k => k.RemovedAt == null && k.ExpiresAt <= nowUtc).ToListAsync(ct);
            foreach (var key in expired)
            {
                key.RemovedAt = key.ExpiresAt;
                key.RemovalReason = FederatedKeys.Expired;
                FederatedAudit.Add(db, LogType.FederatedKeyRemoved, FederatedActor.Orchestrator, null, null,
                    new { owner = key.Owner, kid = key.Kid, reason = FederatedKeys.Expired }, key.ExpiresAt);
                Log.Warning("Federated keys: {Kid} expired at {ExpiresAt:O} and was removed; {Owner} can no longer log in until a new key is registered",
                    key.Kid, key.ExpiresAt, key.Owner);
            }

            if (expired.Count > 0)
            {
                await db.SaveChangesAsync(ct);
                try
                {
                    await keycloak.ClearKeysCacheAsync();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Federated keys: Keycloak's key cache could not be cleared after keys expired; Keycloak may accept them until it is cleared (POST /admin/realms/<realm>/clear-keys-cache)");
                }
            }

            var warnBefore = nowUtc.AddDays(warnDays);
            return await db.FederatedKeys.AsNoTracking().Where(k => k.RemovedAt == null && k.ExpiresAt <= warnBefore)
                .OrderBy(k => k.ExpiresAt).ToListAsync(ct);
        }
    }
}
