using System.Security.Cryptography;
using System.Text.Json;
using Serilog;

namespace Agent.Api.FederatedTasks
{
    /// <summary>
    /// The orchestrator's public keys this hospital trusts for task signatures, by key id ("task-signing:&lt;n&gt;"). They come
    /// only from the hospital's own configuration, never from the orchestrator: TaskSigning:TrustedKeys, a list of
    /// {KeyId, Pem} (a key id contains ':', which configuration reads as a section separator, so it can't be a key name), and
    /// the JSON file at TaskSigning:TrustedKeysPath ({"task-signing:1": "PEM"}), read at startup. With none, every task is refused.
    /// </summary>
    public sealed class TrustedTaskKeys
    {
        public TrustedTaskKeys(IReadOnlyDictionary<string, ECDsa> keys) => Keys = keys;

        public IReadOnlyDictionary<string, ECDsa> Keys { get; }

        public static TrustedTaskKeys FromConfiguration(IConfiguration configuration)
        {
            var section = configuration.GetSection("TaskSigning");
            var pems = new Dictionary<string, string>(StringComparer.Ordinal);
            if (section["TrustedKeysPath"] is { Length: > 0 } path)
            {
                try
                {
                    foreach (var (kid, pem) in JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? [])
                        pems[kid] = pem;
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                {
                    Log.Error("Federated tasks: the trusted keys file TaskSigning:TrustedKeysPath ({Path}) could not be read: {Error}", path, ex.Message);
                }
            }
            foreach (var entry in section.GetSection("TrustedKeys").GetChildren())
            {
                if (entry["KeyId"] is { Length: > 0 } kid && entry["Pem"] is { Length: > 0 } pem) pems[kid] = pem;
            }

            var keys = new Dictionary<string, ECDsa>(StringComparer.Ordinal);
            foreach (var (kid, pem) in pems)
            {
                try
                {
                    var key = ECDsa.Create();
                    key.ImportFromPem(pem);
                    keys[kid] = key;
                }
                catch (Exception ex) when (ex is ArgumentException or CryptographicException)
                {
                    Log.Error("Federated tasks: trusted key {KeyId} is not a PEM public key and is ignored", kid);
                }
            }
            return new TrustedTaskKeys(keys);
        }
    }
}
