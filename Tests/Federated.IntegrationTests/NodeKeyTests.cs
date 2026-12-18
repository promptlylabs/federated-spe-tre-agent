using System.Security.Cryptography;
using Xunit;

namespace Federated.IntegrationTests;

/// <summary>
/// A hospital's Agent logs in with its own key (Keycloak private_key_jwt, the keys from Submission's registry), never with
/// a client secret; a removed key stops logging in at once.
/// </summary>
[Collection(StackCollection.Name)]
public class NodeKeyTests
{
    private readonly StackFixture stack;

    public NodeKeyTests(StackFixture stack) => this.stack = stack;

    [SkippableFact]
    public async Task A_hospital_logs_in_with_its_key_and_not_with_a_secret()
    {
        stack.EnsureReady();

        // other-tre's key from the stack (other-tre:1): Keycloak gives a token and Submission accepts it.
        Assert.Equal(200, await stack.OtherTre.PollStatusAsync());

        // Its former client secret no longer logs in.
        using (var withSecret = await stack.OtherTre.LoginAsync("dev-tre-other-tre-secret"))
        {
            Assert.False(withSecret.IsSuccessStatusCode);
        }

        // A second key, registered as an operator does, logs in; once removed, Keycloak refuses it at once.
        using var spare = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var kid = await stack.Submission.RegisterKeyAsync(StackSettings.OtherTre, spare);
        using (var before = await stack.OtherTre.LoginAsync(spare, kid))
        {
            Assert.True(before.IsSuccessStatusCode, await before.Content.ReadAsStringAsync());
        }

        await stack.Submission.RemoveKeyAsync(kid, "rotated");
        using var after = await stack.OtherTre.LoginAsync(spare, kid);
        Assert.False(after.IsSuccessStatusCode);

        // Spec TC-01 and TC-02: Keycloak records each login and each refused one, with the client and the reason.
        var settings = new StackSettings();
        Assert.NotEmpty(await KeycloakEvents.ForClientAsync(settings, "tre-other-tre", "CLIENT_LOGIN"));
        var refused = await KeycloakEvents.ForClientAsync(settings, "tre-other-tre", "CLIENT_LOGIN_ERROR");
        Assert.Contains(refused, e => !string.IsNullOrEmpty(e!["error"]?.GetValue<string>()));
        // The refusal of the removed key names that key.
        Assert.Contains(refused, e => e!["details"]?.ToJsonString().Contains(kid) == true);
    }

    // Spec TC-02: the orchestrator refuses an access token once it has expired (401). The token's lifetime is cut to a
    // few seconds for this test; Submission allows 30 seconds of clock drift past the expiry.
    [SkippableFact]
    public async Task An_expired_access_token_is_refused()
    {
        stack.EnsureReady();
        var settings = new StackSettings();

        var previous = await KeycloakEvents.SetClientAttributeAsync(settings, "tre-other-tre", "access.token.lifespan", "5");
        string accessToken;
        try
        {
            accessToken = await stack.OtherTre.NewTokenAsync();
        }
        finally
        {
            await KeycloakEvents.SetClientAttributeAsync(settings, "tre-other-tre", "access.token.lifespan", previous);
        }

        Assert.Equal(200, await stack.OtherTre.PollStatusAsync(accessToken));
        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(ExpiryOf(accessToken)).UtcDateTime;
        Assert.True(expiresAt < DateTime.UtcNow.AddSeconds(30), $"the token was not short-lived: it expires at {expiresAt:O}");

        var wait = expiresAt.AddSeconds(35) - DateTime.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait);
        Assert.Equal(401, await stack.OtherTre.PollStatusAsync(accessToken));
    }

    private static long ExpiryOf(string jwt)
    {
        var payload = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        return System.Text.Json.Nodes.JsonNode.Parse(Convert.FromBase64String(payload))!["exp"]!.GetValue<long>();
    }

    // Spec TC-06: a key past its expiry date stops logging in, even one Keycloak already knew: the sweep removes it and
    // clears Keycloak's key cache (every 15 seconds on the dev stack).
    [SkippableFact]
    public async Task A_key_past_its_expiry_date_no_longer_logs_in()
    {
        stack.EnsureReady();

        using var spare = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var kid = await stack.Submission.RegisterKeyAsync(StackSettings.OtherTre, spare, DateTime.UtcNow.AddSeconds(5));
        using (var before = await stack.OtherTre.LoginAsync(spare, kid))
        {
            Assert.True(before.IsSuccessStatusCode, await before.Content.ReadAsStringAsync());
        }

        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            using var attempt = await stack.OtherTre.LoginAsync(spare, kid);
            if (!attempt.IsSuccessStatusCode) break;
            Assert.True(DateTime.UtcNow < deadline, "the expired key still logs in after 60 seconds");
            await Task.Delay(TimeSpan.FromSeconds(3));
        }

        // The stack's own key (other-tre:1) still logs in.
        Assert.Equal(200, await stack.OtherTre.PollStatusAsync());
    }
}
