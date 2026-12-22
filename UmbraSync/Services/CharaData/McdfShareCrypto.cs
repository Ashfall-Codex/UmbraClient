using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Chaos.NaCl;
using UmbraSync.API.Dto.McdfShare;

namespace UmbraSync.Services.CharaData;

public sealed record EncryptedMcdf(byte[] Cipher, byte[] Nonce, byte[] Tag);

// Étiquettes et format des enveloppes figés : les modifier rend illisibles les partages déjà envoyés.
public static class McdfShareCrypto
{
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;

    private static readonly byte[] IdentityLabel = Encoding.UTF8.GetBytes("umbrasync/share-identity/v1");
    private static readonly byte[] WrapLabel = Encoding.UTF8.GetBytes("umbrasync/mcdf-wrap/v2");
    private static readonly byte[] ContentLabel = Encoding.UTF8.GetBytes("umbrasync/mcdf-content/v2");

    private static readonly byte[] WeakSharedSecret = Convert.FromHexString("351F86FAA3B988468A850122B65B0ACECE9C4826806AEEE63DE9C0DA2BD7F91E");

    public static byte[] DeriveIdentity(string secretKey)
        => HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secretKey), KeyLength, info: IdentityLabel);

    public static byte[] GetPublicKey(byte[] identity) => MontgomeryCurve25519.GetPublicKey(identity);

    public static byte[] GetKeyId(byte[] publicKey) => SHA256.HashData(publicKey)[..McdfShareFormats.KeyIdLength];

    public static byte[] CreateContentKey() => RandomNumberGenerator.GetBytes(KeyLength);

    public static byte[] DeriveLegacyKey(Guid shareId, byte[] salt) => SHA256.HashData([.. shareId.ToByteArray(), .. salt]);

    public static EncryptedMcdf Encrypt(byte[] plaintext, byte[] key, byte[]? associatedData)
    {
        var cipher = new byte[plaintext.Length];
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var tag = new byte[TagLength];
        using var aes = new AesGcm(key, TagLength);
        aes.Encrypt(nonce, plaintext, cipher, tag, associatedData);
        return new EncryptedMcdf(cipher, nonce, tag);
    }

    public static byte[] Decrypt(byte[] cipher, byte[] nonce, byte[] tag, byte[] key, byte[]? associatedData)
    {
        var plaintext = new byte[cipher.Length];
        using var aes = new AesGcm(key, TagLength);
        aes.Decrypt(nonce, cipher, tag, plaintext, associatedData);
        return plaintext;
    }

    public static byte[] ContentAssociatedData(Guid shareId, string ownerUid)
        => [.. ContentLabel, .. shareId.ToByteArray(), .. NormalizedUid(ownerUid)];

    public static McdfShareEnvelopeDto? Wrap(byte[] contentKey, byte[] recipientPublicKey, Guid shareId, string recipientUid)
    {
        if (contentKey.Length != KeyLength || recipientPublicKey.Length != McdfShareFormats.PublicKeyLength) return null;

        var ephemeral = RandomNumberGenerator.GetBytes(KeyLength);
        var ephemeralPublic = GetPublicKey(ephemeral);
        var wrappingKey = DeriveWrappingKey(ephemeral, recipientPublicKey, ephemeralPublic, recipientPublicKey, shareId, recipientUid);
        if (wrappingKey == null) return null;

        var data = new byte[McdfShareFormats.EnvelopeLength];
        ephemeralPublic.CopyTo(data, 0);
        using var aes = new AesGcm(wrappingKey, TagLength);
        aes.Encrypt(new byte[NonceLength], contentKey, data.AsSpan(KeyLength, KeyLength), data.AsSpan(2 * KeyLength, TagLength));

        return new McdfShareEnvelopeDto { RecipientUid = recipientUid.Trim().ToUpperInvariant(), KeyId = GetKeyId(recipientPublicKey), Data = data };
    }

    public static byte[]? Unwrap(McdfShareEnvelopeDto envelope, byte[] identity, Guid shareId, string recipientUid)
    {
        if (envelope.Data is not { Length: McdfShareFormats.EnvelopeLength }) return null;

        var ephemeralPublic = envelope.Data[..KeyLength];
        var wrappingKey = DeriveWrappingKey(identity, ephemeralPublic, ephemeralPublic, GetPublicKey(identity), shareId, recipientUid);
        if (wrappingKey == null) return null;

        var contentKey = new byte[KeyLength];
        try
        {
            using var aes = new AesGcm(wrappingKey, TagLength);
            aes.Decrypt(new byte[NonceLength], envelope.Data.AsSpan(KeyLength, KeyLength), envelope.Data.AsSpan(2 * KeyLength, TagLength), contentKey);
            return contentKey;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static byte[]? DeriveWrappingKey(byte[] privateKey, byte[] peerPublicKey, byte[] ephemeralPublic, byte[] recipientPublic, Guid shareId, string recipientUid)
    {
        var shared = MontgomeryCurve25519.KeyExchange(peerPublicKey, privateKey);
        if (CryptographicOperations.FixedTimeEquals(shared, WeakSharedSecret)) return null;

        byte[] info = [.. WrapLabel, .. shareId.ToByteArray(), .. NormalizedUid(recipientUid)];
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, KeyLength, [.. ephemeralPublic, .. recipientPublic], info);
    }

    private static byte[] NormalizedUid(string uid)
    {
        var bytes = Encoding.UTF8.GetBytes(uid.Trim().ToUpperInvariant());
        var result = new byte[sizeof(int) + bytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(result, bytes.Length);
        bytes.CopyTo(result, sizeof(int));
        return result;
    }
}
