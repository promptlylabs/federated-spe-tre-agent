using System.Security.Cryptography;
using System.Text.Json;
using Agent.Api.FederatedTasks;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Agent.Api.Tests.FederatedTasks;

public class TrustedTaskKeysTests
{
    private static readonly string Pem = ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportSubjectPublicKeyInfoPem();

    // Key ids contain ':' ("task-signing:1"), which .NET configuration reads as a section separator, so settings and
    // environment variables give the keys as a list of {KeyId, Pem}; the file is a plain map.
    [Theory]
    [InlineData("settings")]
    [InlineData("file")]
    public void Keys_load_from_settings_or_a_file(string from)
    {
        var values = new Dictionary<string, string?>();
        var file = Path.GetTempFileName();
        if (from == "settings")
        {
            values["TaskSigning:TrustedKeys:0:KeyId"] = "task-signing:1";
            values["TaskSigning:TrustedKeys:0:Pem"] = Pem;
        }
        else
        {
            File.WriteAllText(file, JsonSerializer.Serialize(new Dictionary<string, string> { ["task-signing:1"] = Pem }));
            values["TaskSigning:TrustedKeysPath"] = file;
        }

        var keys = TrustedTaskKeys.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

        Assert.Equal(["task-signing:1"], keys.Keys.Keys);
    }
}
