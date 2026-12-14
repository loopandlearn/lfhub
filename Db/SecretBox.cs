using System.Security.Cryptography;
using System.Text;

namespace LFHub.Db;

/// <summary>
/// AES-256-GCM for secrets at rest (Nightscout tokens, APNs keys). The stored
/// form is base64 of nonce(12) || tag(16) || ciphertext.
/// </summary>
public sealed class SecretBox
{
    private readonly byte[] _key;

    public SecretBox(string base64Key)
    {
        _key = Convert.FromBase64String(base64Key);
        if (_key.Length != 32)
            throw new InvalidOperationException("LFHUB_MASTER_KEY must be 32 bytes, base64-encoded");
    }

    public string Seal(string plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(nonce, plain, cipher, tag);
        return Convert.ToBase64String([.. nonce, .. tag, .. cipher]);
    }

    /// <summary>
    /// Whether <paramref name="sealedText"/> opens under the key: its tag is checked by decrypting
    /// into a buffer that is zeroed before returning, and no string of the secret is made.
    /// </summary>
    public bool Opens(string sealedText)
    {
        byte[] all;
        try
        {
            all = Convert.FromBase64String(sealedText);
        }
        catch (FormatException)
        {
            return false;
        }
        if (all.Length < 28) return false;
        var plain = new byte[all.Length - 28];
        try
        {
            using var aes = new AesGcm(_key, 16);
            aes.Decrypt(all.AsSpan(0, 12), all.AsSpan(28), all.AsSpan(12, 16), plain);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(all);
        }
    }

    public string Open(string sealedText)
    {
        var all = Convert.FromBase64String(sealedText);
        var nonce = all.AsSpan(0, 12);
        var tag = all.AsSpan(12, 16);
        var cipher = all.AsSpan(28);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(_key, 16);
        aes.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }
}
