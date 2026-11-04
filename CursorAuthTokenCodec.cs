using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CursorUsageTray;

/// <summary>
/// Decodes Cursor <c>cursorAuth/accessToken</c> values. Modern Cursor builds encrypt at rest
/// (<c>cursor-safe-storage:v1:</c> + Electron safeStorage), which is still a JWT once decrypted.
/// </summary>
internal static class CursorAuthTokenCodec
{
    internal const string EncryptedPrefix = "cursor-safe-storage:v1:";

    private static readonly byte[] V20Prefix = Encoding.ASCII.GetBytes("v20");

    internal static bool IsEncryptedAtRest(string value) =>
        value.StartsWith(EncryptedPrefix, StringComparison.Ordinal);

    internal static bool TryDecryptStoredToken(string stored, out string? plaintext, out string? userError)
    {
        plaintext = null;
        userError = null;

        if (!IsEncryptedAtRest(stored))
        {
            plaintext = stored;
            return true;
        }

        var payloadB64 = stored.Substring(EncryptedPrefix.Length);
        if (string.IsNullOrWhiteSpace(payloadB64))
        {
            userError = "Cursor auth token is empty after encryption header.";
            return false;
        }

        byte[] blob;
        try
        {
            blob = Convert.FromBase64String(payloadB64.Trim());
        }
        catch (FormatException ex)
        {
            Debug.WriteLine($"[CursorAuthTokenCodec] Invalid base64 ciphertext: {ex.Message}");
            userError = "Cursor auth token could not be decoded (invalid encryption envelope). Sign in to Cursor again.";
            return false;
        }

        if (CursorAuthTokenCodecHelpers.StartsWith(blob, V20Prefix))
        {
            userError =
                "Cursor auth token uses app-bound encryption (v20), which this app cannot decrypt yet. " +
                "Use a Cursor build with encryption at rest disabled, or wait for an app update.";
            return false;
        }

        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                plaintext = CursorAuthTokenCodecWindows.DecryptSafeStorageBlob(blob);
                return true;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                userError =
                    "Cursor encrypts auth tokens on macOS Keychain; decrypting them here is not supported yet.";
                return false;
            }

            userError =
                "Cursor encrypts auth tokens on this platform; decrypting them here is not supported yet.";
            return false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CursorAuthTokenCodec] Decrypt failed: {ex}");
            userError =
                "Could not decrypt Cursor auth token for this Windows user. Sign out and sign in again in Cursor, " +
                "and run this app as the same user (not as administrator).";
            return false;
        }
    }
}

internal static class CursorAuthTokenCodecWindows
{
    private static readonly byte[] V10Prefix = Encoding.ASCII.GetBytes("v10");
    private static readonly byte[] DpapiKeyPrefix = Encoding.ASCII.GetBytes("DPAPI");

    internal static string DecryptSafeStorageBlob(byte[] blob)
    {
        const int nonceLen = 12;
        const int tagLen = 16;
        if (blob.Length < V10Prefix.Length + nonceLen + tagLen ||
            !CursorAuthTokenCodecHelpers.StartsWith(blob, V10Prefix))
        {
            throw new InvalidOperationException("Expected Chromium v10 safeStorage blob.");
        }

        var localStatePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Cursor",
            "Local State");

        if (!File.Exists(localStatePath))
        {
            throw new FileNotFoundException("Cursor Local State not found.", localStatePath);
        }

        var key = LoadWindowsOscryptKey(localStatePath);
        var nonceOffset = V10Prefix.Length;
        var sealedOffset = nonceOffset + nonceLen;
        var sealedLen = blob.Length - sealedOffset;
        var nonce = new byte[nonceLen];
        Buffer.BlockCopy(blob, nonceOffset, nonce, 0, nonceLen);
        var tag = new byte[tagLen];
        Buffer.BlockCopy(blob, blob.Length - tagLen, tag, 0, tagLen);
        var ciphertext = new byte[sealedLen - tagLen];
        Buffer.BlockCopy(blob, sealedOffset, ciphertext, 0, ciphertext.Length);

        var plain = DecryptAes256Gcm(key, nonce, ciphertext, tag);
        return Encoding.UTF8.GetString(plain);
    }

    private static byte[] DecryptAes256Gcm(byte[] key, byte[] nonce, byte[] ciphertext, byte[] tag)
    {
#if NET10_0_OR_GREATER
        var plainBytes = new byte[ciphertext.Length];
        using (var gcm = new AesGcm(key, tag.Length))
        {
            gcm.Decrypt(nonce, ciphertext, tag, plainBytes);
        }

        return plainBytes;
#else
        var cipher = new Org.BouncyCastle.Crypto.Modes.GcmBlockCipher(new Org.BouncyCastle.Crypto.Engines.AesEngine());
        var parameters = new Org.BouncyCastle.Crypto.Parameters.AeadParameters(
            new Org.BouncyCastle.Crypto.Parameters.KeyParameter(key),
            tag.Length * 8,
            nonce,
            associatedText: null);
        cipher.Init(false, parameters);

        var input = new byte[ciphertext.Length + tag.Length];
        Buffer.BlockCopy(ciphertext, 0, input, 0, ciphertext.Length);
        Buffer.BlockCopy(tag, 0, input, ciphertext.Length, tag.Length);

        var output = new byte[cipher.GetOutputSize(input.Length)];
        var len = cipher.ProcessBytes(input, 0, input.Length, output, 0);
        len += cipher.DoFinal(output, len);
        if (len == output.Length)
        {
            return output;
        }

        var trimmed = new byte[len];
        Buffer.BlockCopy(output, 0, trimmed, 0, len);
        return trimmed;
#endif
    }

    private static byte[] LoadWindowsOscryptKey(string localStatePath)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(localStatePath));
        if (!doc.RootElement.TryGetProperty("os_crypt", out var osCrypt) ||
            !osCrypt.TryGetProperty("encrypted_key", out var encEl))
        {
            throw new InvalidOperationException("Local State missing os_crypt.encrypted_key.");
        }

        var encoded = encEl.GetString();
        if (string.IsNullOrEmpty(encoded))
        {
            throw new InvalidOperationException("os_crypt.encrypted_key is empty.");
        }

        var protectedBlob = Convert.FromBase64String(encoded);
        if (protectedBlob.Length <= DpapiKeyPrefix.Length ||
            !CursorAuthTokenCodecHelpers.StartsWith(protectedBlob, DpapiKeyPrefix))
        {
            throw new InvalidOperationException("os_crypt.encrypted_key is not DPAPI-wrapped.");
        }

        var dpapiBlob = new byte[protectedBlob.Length - DpapiKeyPrefix.Length];
        Buffer.BlockCopy(protectedBlob, DpapiKeyPrefix.Length, dpapiBlob, 0, dpapiBlob.Length);
        var key = ProtectedData.Unprotect(dpapiBlob, optionalEntropy: null, DataProtectionScope.CurrentUser);
        if (key.Length != 32)
        {
            throw new InvalidOperationException($"Unexpected OSCrypt key length {key.Length} (expected 32).");
        }

        return key;
    }
}

internal static class CursorAuthTokenCodecHelpers
{
    internal static bool StartsWith(byte[] data, byte[] prefix)
    {
        if (data.Length < prefix.Length)
        {
            return false;
        }

        for (var i = 0; i < prefix.Length; i++)
        {
            if (data[i] != prefix[i])
            {
                return false;
            }
        }

        return true;
    }
}
