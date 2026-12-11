using System.Text.Json.Nodes;
using FiveSafesTes.Core.Models;
using FiveSafesTes.Core.Models.FederatedTasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Submission.Api.Models;
using Submission.Api.Repositories.DbContexts;
using Submission.Api.Services;
using Submission.Api.Services.Contract;

namespace Submission.Api.Controllers
{
    /// <summary>
    /// The hospitals' and the aggregator's public keys (ANZE-6014). An operator registers a key with the fingerprint the
    /// hospital gave, and removes it as rotated or compromised; keys are never replaced or deleted. Keycloak reads each
    /// owner's current keys from the JWKS route, so the hospitals log in with their own keys.
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    public class FederatedKeysController(ApplicationDbContext db, IKeycloakAdminService keycloak, FederatedTaskSettings settings) : Controller
    {
        [Authorize(Roles = "orchestrator-admin")]
        [HttpPost("Register")]
        public async Task<IActionResult> Register([FromBody] FederatedKeyRegistration body, CancellationToken ct = default)
        {
            var owner = body.Owner?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(owner) || (owner != FederatedKeys.Aggregator && !await db.Tres.AnyAsync(t => t.Name.ToLower() == owner, ct)))
            {
                return InvalidKey("owner must be a registered TRE's name or \"aggregator\"");
            }

            if (FederatedKeys.ReadPublicJwk(body.Jwk) is not { } jwk)
            {
                return InvalidKey("jwk must be an EC P-256 public key (kty EC, crv P-256, x, y; no private part)");
            }

            var fingerprint = FederatedKeys.Thumbprint(jwk);
            if (!string.Equals(fingerprint, body.Fingerprint?.Trim(), StringComparison.Ordinal))
            {
                return InvalidKey("the key's fingerprint (RFC 7638) is not the one given");
            }

            // A key is registered once, whatever its owner or status: a removed key can't come back, and two owners can't share one.
            if (await db.FederatedKeys.AnyAsync(k => k.Fingerprint == fingerprint, ct))
            {
                return InvalidKey("this key is already registered (a key is never registered again, even after it was removed)");
            }

            var now = DateTime.UtcNow;
            var expiresAt = body.ExpiresAt?.ToUniversalTime() ?? now.AddDays(settings.KeyValidityDays);
            if (expiresAt.Ticks <= now.Ticks)
            {
                return InvalidKey("expires_at must be in the future");
            }

            var number = (await db.FederatedKeys.Where(k => k.Owner == owner).MaxAsync(k => (int?)k.Number, ct) ?? 0) + 1;
            var key = new FederatedKey
            {
                Owner = owner, Number = number, Kid = $"{owner}:{number}", PublicJwk = jwk.ToJsonString(), Fingerprint = fingerprint,
                AddedAt = now, AddedBy = User.FindFirst("preferred_username")?.Value, ExpiresAt = expiresAt
            };
            db.FederatedKeys.Add(key);
            FederatedAudit.Add(db, LogType.FederatedKeyRegistered, User, HttpContext, new { owner, kid = key.Kid, fingerprint, expires_at = expiresAt });
            await db.SaveChangesAsync(ct);
            Log.Information("Federated keys: registered {Kid} ({Fingerprint})", key.Kid, fingerprint);

            // Keycloak reloads a client's keys at most every 10 seconds; clear its cache so the new key logs in now.
            var registered = FederatedKeyView.Of(key, settings.KeyWarnDays);
            registered.KeycloakCacheCleared = await ClearKeycloakCacheAsync(key.Kid);
            return Ok(registered);
        }

        [Authorize(Roles = "orchestrator-admin")]
        [HttpPost("Remove")]
        public async Task<IActionResult> Remove([FromBody] FederatedKeyRemoval body, CancellationToken ct = default)
        {
            if (body.Reason is not (FederatedKeys.Rotated or FederatedKeys.Compromised))
            {
                return InvalidKey("reason must be \"rotated\" or \"compromised\"");
            }

            var kid = body.Kid?.Trim().ToLowerInvariant();
            var key = await db.FederatedKeys.FirstOrDefaultAsync(k => k.Kid == kid && k.RemovedAt == null, ct);
            if (key == null)
            {
                return InvalidKey("no current key with that kid");
            }

            key.RemovedAt = DateTime.UtcNow;
            key.RemovedBy = User.FindFirst("preferred_username")?.Value;
            key.RemovalReason = body.Reason;
            FederatedAudit.Add(db, LogType.FederatedKeyRemoved, User, HttpContext, new { owner = key.Owner, kid = key.Kid, reason = body.Reason });
            await db.SaveChangesAsync(ct);
            Log.Warning("Federated keys: removed {Kid} as {Reason}", key.Kid, body.Reason);

            // Keycloak caches the keys it reads; clear it so logins with this key stop now. The removal stands either way.
            var removed = FederatedKeyView.Of(key, settings.KeyWarnDays);
            removed.KeycloakCacheCleared = await ClearKeycloakCacheAsync(key.Kid);
            return Ok(removed);
        }

        /// <summary>Clears Keycloak's key cache; false (logged) when it failed. The registry change stands either way.</summary>
        private async Task<bool> ClearKeycloakCacheAsync(string kid)
        {
            try
            {
                await keycloak.ClearKeysCacheAsync();
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Federated keys: Keycloak's key cache could not be cleared after a change to {Kid}; clear it again (POST /admin/realms/<realm>/clear-keys-cache) or Keycloak may keep using its old list", kid);
                return false;
            }
        }

        [Authorize(Roles = "orchestrator-admin,orchestrator-auditor")]
        [HttpGet("List")]
        public async Task<IActionResult> List([FromQuery] string? owner, CancellationToken ct = default)
        {
            var query = db.FederatedKeys.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(owner)) query = query.Where(k => k.Owner == owner.Trim().ToLower());
            var keys = await query.OrderBy(k => k.Owner).ThenBy(k => k.Number).ToListAsync(ct);
            return Ok(keys.Select(k => FederatedKeyView.Of(k, settings.KeyWarnDays)).ToList());
        }

        /// <summary>
        /// The owner's current keys as a JWKS, for Keycloak (and the aggregator). Internal only: not on the public proxy. A key
        /// past its expiry date is left out at once, before the sweep removes it.
        /// </summary>
        [AllowAnonymous]
        [HttpGet("{owner}/jwks")]
        public async Task<IActionResult> Jwks([FromRoute] string owner, CancellationToken ct = default)
        {
            var name = owner.Trim().ToLowerInvariant();
            var now = DateTime.UtcNow;
            var keys = await db.FederatedKeys.AsNoTracking().Where(k => k.Owner == name && k.RemovedAt == null && k.ExpiresAt > now)
                .OrderBy(k => k.Number).ToListAsync(ct);
            var array = new JsonArray();
            foreach (var k in keys)
            {
                var jwk = JsonNode.Parse(k.PublicJwk)!.AsObject();
                jwk["kid"] = k.Kid;
                jwk["use"] = "sig";
                jwk["alg"] = "ES256";
                array.Add(jwk);
            }

            return Content(new JsonObject { ["keys"] = array }.ToJsonString(), "application/json");
        }

        private static ObjectResult InvalidKey(string message) =>
            new(new FederatedApiError { ErrorCode = FederatedTaskErrorCodes.InvalidKey, ErrorMessage = message }) { StatusCode = StatusCodes.Status400BadRequest };
    }
}
