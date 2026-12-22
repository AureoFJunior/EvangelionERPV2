using System.Security.Cryptography;
using System.Text.Json;
using EvangelionERPV2.Shared.Utils;
using Serilog;

namespace EvangelionERPV2.Web.Security
{
    /// <summary>What an offline approval proof carries, encrypted to <see cref="PdvApprovalKey"/>. <c>OccurredAt</c> is Unix seconds.</summary>
    public sealed record PdvApprovalProof(
        Guid ApprovalId,
        string TerminalId,
        Guid SupervisorId,
        Guid SaleId,
        string Action,
        decimal Amount,
        decimal ApprovedGross,
        long OccurredAt,
        string Pin);

    /// <summary>
    /// The RSA key offline supervisor approvals are encrypted to. The private half comes from
    /// <c>Pdv:ApprovalPrivateKey</c>, a secret reference holding a base64 PKCS#8 key, and never leaves
    /// the server. Without it the tills get no public key and offline approvals stay unverified.
    /// </summary>
    public sealed class PdvApprovalKey : IDisposable
    {
        /// <summary>The smallest key whose OAEP-SHA256 block fits the largest proof.</summary>
        private const int MinKeySizeInBits = 4096;

        private static readonly JsonSerializerOptions ProofJson = new(JsonSerializerDefaults.Web);

        private readonly Lazy<RSA?> _key;

        public PdvApprovalKey(AWSKMSKeyProvider kmsProvider, IConfiguration configuration)
        {
            _key = new Lazy<RSA?>(
                () => Load(kmsProvider.GetKMSKey(configuration["Pdv:ApprovalPrivateKey"] ?? string.Empty)),
                LazyThreadSafetyMode.PublicationOnly);
        }

        /// <summary>Base64 SubjectPublicKeyInfo, or null when no key is configured.</summary>
        public string? PublicKey => _key.Value is { } key ? Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()) : null;

        /// <summary>Null when the proof was not encrypted to this key or does not parse.</summary>
        public PdvApprovalProof? Open(string? proof)
        {
            if (string.IsNullOrWhiteSpace(proof) || _key.Value is not { } key)
                return null;

            if (proof.Length > MaxProofLength(key))
            {
                Log.Logger.Warning("PDV approval proof is longer than the approval key allows. Length={Length}", proof.Length);
                return null;
            }

            try
            {
                var plain = key.Decrypt(Convert.FromBase64String(proof), RSAEncryptionPadding.OaepSHA256);
                return JsonSerializer.Deserialize<PdvApprovalProof>(plain, ProofJson);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
            {
                Log.Logger.Warning("PDV approval proof could not be read. ErrorType={ErrorType}", ex.GetType().Name);
                return null;
            }
        }

        private static int MaxProofLength(RSA key) => (key.KeySize / 8 + 2) / 3 * 4;

        private static RSA? Load(string pkcs8)
        {
            if (string.IsNullOrWhiteSpace(pkcs8))
                return null;

            var key = RSA.Create();
            key.ImportPkcs8PrivateKey(Convert.FromBase64String(pkcs8), out _);

            if (key.KeySize < MinKeySizeInBits)
            {
                Log.Logger.Error(
                    "Configuration error: Pdv:ApprovalPrivateKey is a {KeySize}-bit RSA key but at least {MinKeySize} bits are required. "
                    + "Offline approvals stay unverified until it is replaced.",
                    key.KeySize, MinKeySizeInBits);
                key.Dispose();
                return null;
            }

            return key;
        }

        public void Dispose()
        {
            if (_key.IsValueCreated)
                _key.Value?.Dispose();
        }
    }
}
