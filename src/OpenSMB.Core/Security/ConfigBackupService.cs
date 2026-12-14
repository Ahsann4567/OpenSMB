using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenSMB.Core.Models;

namespace OpenSMB.Core.Security;

/// <summary>
/// Exports and imports portable password-protected configuration backups using PBKDF2 + AES-256-GCM.
/// </summary>
public static class ConfigBackupService
{
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Iterations = 100_000;

    private sealed class BackupEnvelope
    {
        public int FormatVersion { get; set; } = 1;
        public string Algorithm { get; set; } = "AES-256-GCM";
        public string Salt { get; set; } = string.Empty;
        public string Nonce { get; set; } = string.Empty;
        public string Tag { get; set; } = string.Empty;
        public string Ciphertext { get; set; } = string.Empty;
    }

    public static string ExportToJson(AppConfig decryptedConfig, string passphrase)
    {
        if (string.IsNullOrWhiteSpace(passphrase) || passphrase.Length < 4)
        {
            throw new ArgumentException("Backup passphrase must be at least 4 characters long.", nameof(passphrase));
        }

        // Strip DPAPI machine-bound strings; keep portable plaintext Password inside AES-GCM payload
        var portable = new AppConfig
        {
            Server = decryptedConfig.Server,
            Groups = decryptedConfig.Groups ?? new List<GroupConfig>(),
            Shares = decryptedConfig.Shares,
            Users = decryptedConfig.Users.Select(u => new UserConfig
            {
                Username = u.Username,
                FullName = u.FullName,
                Password = u.UseWindowsAuth ? string.Empty : u.Password,
                ProtectedPassword = string.Empty,
                HasPassword = !u.UseWindowsAuth && !string.IsNullOrEmpty(u.Password),
                UseWindowsAuth = u.UseWindowsAuth,
                IsEnabled = u.IsEnabled
            }).ToList()
        };

        var plainBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(portable));
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Iterations, HashAlgorithmName.SHA256, KeySize);

        var cipher = new byte[plainBytes.Length];
        var tag = new byte[TagSize];

        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plainBytes, cipher, tag);
        }

        var envelope = new BackupEnvelope
        {
            Salt = Convert.ToBase64String(salt),
            Nonce = Convert.ToBase64String(nonce),
            Tag = Convert.ToBase64String(tag),
            Ciphertext = Convert.ToBase64String(cipher)
        };

        return JsonSerializer.Serialize(envelope, new JsonSerializerOptions { WriteIndented = true });
    }

    public static AppConfig ImportFromJson(string backupJson, string passphrase)
    {
        if (string.IsNullOrWhiteSpace(backupJson))
        {
            throw new InvalidDataException("Backup file is empty.");
        }

        if (string.IsNullOrWhiteSpace(passphrase))
        {
            throw new ArgumentException("Passphrase is required to decrypt backup.", nameof(passphrase));
        }

        var envelope = JsonSerializer.Deserialize<BackupEnvelope>(backupJson)
            ?? throw new InvalidDataException("Invalid OpenSMB backup format.");

        if (string.IsNullOrEmpty(envelope.Salt) ||
            string.IsNullOrEmpty(envelope.Nonce) ||
            string.IsNullOrEmpty(envelope.Tag) ||
            string.IsNullOrEmpty(envelope.Ciphertext))
        {
            throw new InvalidDataException("Corrupted OpenSMB backup envelope.");
        }

        try
        {
            var salt = Convert.FromBase64String(envelope.Salt);
            var nonce = Convert.FromBase64String(envelope.Nonce);
            var tag = Convert.FromBase64String(envelope.Tag);
            var cipher = Convert.FromBase64String(envelope.Ciphertext);
            var key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Iterations, HashAlgorithmName.SHA256, KeySize);

            var plainBytes = new byte[cipher.Length];
            using (var aes = new AesGcm(key, TagSize))
            {
                aes.Decrypt(nonce, cipher, tag, plainBytes);
            }

            var json = Encoding.UTF8.GetString(plainBytes);
            var config = JsonSerializer.Deserialize<AppConfig>(json)
                ?? throw new InvalidDataException("Backup payload could not be parsed.");
            return config;
        }
        catch (CryptographicException)
        {
            throw new UnauthorizedAccessException("Incorrect passphrase or modified backup file.");
        }
    }
}
