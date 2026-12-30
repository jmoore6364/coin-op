using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CoinOp.Documents.Vault;

/// <summary>One 256-bit key for Inventory files. <see cref="Id"/> is stored with every file it encrypts.</summary>
public sealed class VaultKey
{
    public const int Bytes = 32;

    private readonly byte[] _key;

    private VaultKey(byte[] key)
    {
        _key = key;
        // A short name for the key, not the key: what a file records so the right key can be found after a rotation.
        Id = "k" + Convert.ToHexStringLower(SHA256.HashData(key))[..12];
    }

    public string Id { get; }

    internal ReadOnlySpan<byte> Material => _key;

    /// <summary>A key from its base64 text. Throws with a message that never repeats the text.</summary>
    public static VaultKey FromBase64(string base64, string source)
    {
        byte[] key;
        try
        {
            key = Convert.FromBase64String(base64.Trim());
        }
        catch (FormatException)
        {
            throw new InvalidOperationException($"{source} is not base64. It must be {Bytes} random bytes in base64 (docs/inventory.md).");
        }
        if (key.Length != Bytes)
            throw new InvalidOperationException($"{source} is {key.Length} bytes; it must be {Bytes} random bytes in base64 (docs/inventory.md).");
        return new VaultKey(key);
    }

    /// <summary>A fresh random key, as base64.</summary>
    public static string NewBase64() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(Bytes));
}

/// <summary>
/// The keys Inventory files are encrypted with (#25). New files use <see cref="Current"/>; older files name the key they were
/// written with, so a rotated-out key stays here (Documents:PreviousKeys) until nothing uses it. Keys come from configuration
/// (user secrets or the environment), never from appsettings files. In Development only, when none is set, one is made once and
/// kept outside the repo (Documents:KeyFolder, by default %LOCALAPPDATA%\CoinOp\keys). See docs/inventory.md.
/// </summary>
public sealed class VaultKeyRing
{
    public const string Section = "Documents";
    public const string KeySetting = "Documents:EncryptionKey";
    public const string PreviousKeysSetting = "Documents:PreviousKeys";
    public const string KeyFolderSetting = "Documents:KeyFolder";
    public const string KeyFileName = "documents.key";

    private readonly Dictionary<string, VaultKey> _byId;

    public VaultKeyRing(VaultKey current, IEnumerable<VaultKey> previous)
    {
        Current = current;
        _byId = new Dictionary<string, VaultKey>(StringComparer.Ordinal) { [current.Id] = current };
        foreach (var key in previous) _byId.TryAdd(key.Id, key);
    }

    public VaultKey Current { get; }

    /// <summary>The key a file was written with, or null when it is not configured (any more).</summary>
    public VaultKey? Find(string keyId) => _byId.GetValueOrDefault(keyId);

    /// <summary>The default folder for the Development key: in the user's profile, outside the repo.</summary>
    public static string DefaultKeyFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CoinOp", "keys");

    public static VaultKeyRing FromConfiguration(IConfiguration configuration, IHostEnvironment environment, ILogger logger)
    {
        var folder = configuration[KeyFolderSetting] is { Length: > 0 } f ? f : DefaultKeyFolder;
        var keyFile = Path.Combine(folder, KeyFileName);

        // A list setting: Documents:PreviousKeys:0, :1, ...
        var previous = configuration.GetSection(PreviousKeysSetting).GetChildren()
            .Select(c => c.Value).OfType<string>().Where(v => v.Trim().Length > 0)
            .Select((text, i) => VaultKey.FromBase64(text, $"{PreviousKeysSetting}:{i}"))
            .ToList();

        if (configuration[KeySetting] is { Length: > 0 } configured)
        {
            var current = VaultKey.FromBase64(configured, KeySetting);
            // Files written with the Development key before a key was configured stay readable.
            if (environment.IsDevelopment() && File.Exists(keyFile)) previous.Add(VaultKey.FromBase64(File.ReadAllText(keyFile), keyFile));
            return new VaultKeyRing(current, previous);
        }

        if (!environment.IsDevelopment())
            throw new InvalidOperationException(
                $"{KeySetting} is not set. Inventory files are encrypted with it: set it in the environment (Documents__EncryptionKey) or user secrets (docs/inventory.md).");

        var (key, made) = DevelopmentKey(keyFile);
        logger.LogWarning(
            made
                ? "{Setting} is not set: made a Development key for Inventory files in {KeyFile}. Back it up with the data (docs/inventory.md)."
                : "{Setting} is not set: using the Development key for Inventory files in {KeyFile}. Back it up with the data (docs/inventory.md).",
            KeySetting, keyFile);
        return new VaultKeyRing(key, previous);
    }

    /// <summary>The key in <paramref name="keyFile"/>, made the first time. Two processes starting together agree on one key.</summary>
    public static (VaultKey Key, bool Made) DevelopmentKey(string keyFile)
    {
        if (File.Exists(keyFile)) return (VaultKey.FromBase64(File.ReadAllText(keyFile), keyFile), false);

        Directory.CreateDirectory(Path.GetDirectoryName(keyFile)!);
        var text = VaultKey.NewBase64();
        try
        {
            // In the user's own profile; elsewhere than Windows, readable by the user only.
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var stream = new FileStream(keyFile, options);
            stream.Write(Encoding.ASCII.GetBytes(text));
        }
        catch (IOException) when (File.Exists(keyFile))
        {
            // Another process made it first: use theirs.
            return (VaultKey.FromBase64(File.ReadAllText(keyFile), keyFile), false);
        }
        return (VaultKey.FromBase64(text, keyFile), true);
    }
}

/// <summary>
/// AES-256-GCM for Inventory files. A blob is "COV1", a random 12-byte nonce, the 16-byte tag, then the ciphertext.
/// The associated data names the tenant, document and version, so a blob copied onto another document does not open.
/// </summary>
public static class VaultCipher
{
    private static ReadOnlySpan<byte> Magic => "COV1"u8;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int HeaderBytes = 4 + NonceBytes + TagBytes;

    public static byte[] AssociatedData(string tenant, Guid documentId, int version) =>
        Encoding.UTF8.GetBytes($"coinop-vault/{tenant}/{documentId:N}/{version}");

    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, VaultKey key, ReadOnlySpan<byte> associatedData)
    {
        var blob = new byte[HeaderBytes + plaintext.Length];
        Magic.CopyTo(blob);
        var nonce = blob.AsSpan(4, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key.Material, TagBytes);
        aes.Encrypt(nonce, plaintext, blob.AsSpan(HeaderBytes), blob.AsSpan(4 + NonceBytes, TagBytes), associatedData);
        return blob;
    }

    /// <summary>The plaintext. Throws <see cref="CryptographicException"/> for a wrong key, other associated data or a changed blob.</summary>
    public static byte[] Decrypt(ReadOnlySpan<byte> blob, VaultKey key, ReadOnlySpan<byte> associatedData)
    {
        if (blob.Length < HeaderBytes || !blob.StartsWith(Magic)) throw new CryptographicException("Not an Inventory file.");
        var plaintext = new byte[blob.Length - HeaderBytes];
        using var aes = new AesGcm(key.Material, TagBytes);
        aes.Decrypt(blob.Slice(4, NonceBytes), blob[HeaderBytes..], blob.Slice(4 + NonceBytes, TagBytes), plaintext, associatedData);
        return plaintext;
    }
}
