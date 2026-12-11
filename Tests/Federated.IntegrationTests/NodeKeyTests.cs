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
    }
}
