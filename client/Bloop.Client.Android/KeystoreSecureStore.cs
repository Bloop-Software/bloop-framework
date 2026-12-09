using System.Text;
using Android.Content;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;

namespace Bloop.Client.Android;

// Small secrets encrypted with an AES key that never leaves the Android Keystore. The
// ciphertext sits in the app's private preferences and is useless on any other device.
public sealed class KeystoreSecureStore(Context context, string name) : ISecureStore
{
    private const string Provider = "AndroidKeyStore";
    private const string Transformation = "AES/GCM/NoPadding";
    private const int IvLength = 12;
    private const int TagBits = 128;

    private readonly ISharedPreferences _preferences =
        context.GetSharedPreferences($"{name}.secure", FileCreationMode.Private)
        ?? throw new InvalidOperationException("The app's private preferences are not available");

    private readonly string _keyAlias = $"{name}.secure-store";
    private readonly Lock _lock = new();

    public Task<string?> GetAsync(string key)
    {
        lock (_lock)
        {
            if (_preferences.GetString(key, null) is not { } stored)
                return Task.FromResult<string?>(null);

            try
            {
                var bytes = Convert.FromBase64String(stored);
                var cipher = Cipher.GetInstance(Transformation)!;
                cipher.Init(CipherMode.DecryptMode, Key(), new GCMParameterSpec(TagBits, bytes, 0, IvLength));
                var plain = cipher.DoFinal(bytes, IvLength, bytes.Length - IvLength)!;

                return Task.FromResult<string?>(Encoding.UTF8.GetString(plain));
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException or Java.Lang.Exception)
            {
                // A value the key can no longer open, such as one restored from a backup
                // onto another device, counts as not set.
                return Task.FromResult<string?>(null);
            }
        }
    }

    public Task SetAsync(string key, string value)
    {
        lock (_lock)
        {
            // Keystore keys choose their own IV, which is kept in front of the ciphertext.
            var cipher = Cipher.GetInstance(Transformation)!;
            cipher.Init(CipherMode.EncryptMode, Key());
            var iv = cipher.GetIV()!;
            var encrypted = cipher.DoFinal(Encoding.UTF8.GetBytes(value))!;

            Save(editor => editor.PutString(key, Convert.ToBase64String([.. iv, .. encrypted])));
            return Task.CompletedTask;
        }
    }

    public Task RemoveAsync(string key)
    {
        lock (_lock)
        {
            Save(editor => editor.Remove(key));
            return Task.CompletedTask;
        }
    }

    private void Save(Action<ISharedPreferencesEditor> change)
    {
        var editor = _preferences.Edit()!;
        change(editor);
        if (!editor.Commit())
            throw new IOException("The secure store could not be written");
    }

    private IKey Key()
    {
        var keyStore = KeyStore.GetInstance(Provider)!;
        keyStore.Load(null);
        if (keyStore.GetKey(_keyAlias, null) is { } existing)
            return existing;

        var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, Provider)!;
        generator.Init(new KeyGenParameterSpec.Builder(_keyAlias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
            .SetKeySize(256)
            .Build());

        return generator.GenerateKey()!;
    }
}
