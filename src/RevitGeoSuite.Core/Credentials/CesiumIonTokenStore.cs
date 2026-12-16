using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using RevitGeoSuite.Core.Updates;

namespace RevitGeoSuite.Core.Credentials;

/// <summary>Encrypts a secret so that only the same Windows user can read it back.</summary>
public interface ISecretProtector
{
    /// <summary>Written beside the protected bytes; a file protected another way is not read.</summary>
    string Scheme { get; }

    byte[] Protect(byte[] plaintext);

    /// <exception cref="CryptographicException">The bytes were protected for another user or were changed.</exception>
    byte[] Unprotect(byte[] protectedData);
}

/// <summary>
/// The user's Cesium ion access token, kept by the host under <c>%LOCALAPPDATA%\KanizuRevit</c> and protected for
/// the Windows user. The web page never holds it: it can only ask whether one is saved, save a new one or remove it.
/// </summary>
public sealed class CesiumIonTokenStore
{
    public const int MaxTokenLength = 4096;

    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    private readonly string _path;
    private readonly ISecretProtector _protector;

    public CesiumIonTokenStore()
        : this(DefaultPath, new WindowsUserSecretProtector())
    {
    }

    public CesiumIonTokenStore(string path, ISecretProtector protector)
    {
        _path = path ?? throw new ArgumentNullException(nameof(path));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    }

    public static string DefaultPath => Path.Combine(UpdateFolder.KanizuLocalAppData, "cesium-ion-token.json");

    /// <summary>The saved token, or null when none is saved or it cannot be read back by this user.</summary>
    public string? Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }

            Document? document = JsonConvert.DeserializeObject<Document>(File.ReadAllText(_path));
            if (document?.ProtectedToken is null || !string.Equals(document.Scheme, _protector.Scheme, StringComparison.Ordinal))
            {
                return null;
            }

            byte[] plaintext = _protector.Unprotect(Convert.FromBase64String(document.ProtectedToken));
            try
            {
                return Normalize(Encoding.UTF8.GetString(plaintext));
            }
            finally
            {
                Array.Clear(plaintext, 0, plaintext.Length);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException
            or CryptographicException or ArgumentException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Saves the token in place of any saved one.</summary>
    /// <exception cref="ArgumentException">The token is empty, too long or has spaces or control characters.</exception>
    /// <exception cref="IOException">The file could not be written, or another Revit held it too long.</exception>
    public void Save(string token)
    {
        string normalized = Validate(token);
        using (Lock())
        {
            Write(normalized);
        }
    }

    /// <summary>
    /// Saves the token only when none is saved, in one step that no other save can come between, so a token an
    /// older build left in the page never replaces one the user saved since.
    /// </summary>
    /// <returns>True when this token was saved; false when a token was already saved and was kept.</returns>
    /// <exception cref="ArgumentException">The token is empty, too long or has spaces or control characters.</exception>
    /// <exception cref="IOException">
    /// A saved token could not be read back this time and was kept, the file could not be written, or another Revit
    /// held it too long.
    /// </exception>
    public bool SaveIfAbsent(string token)
    {
        string normalized = Validate(token);
        using (Lock())
        {
            if (File.Exists(_path))
            {
                // A token this user cannot read back this time is still saved: keep it rather than replace it.
                if (Load() is null)
                {
                    throw new IOException("The saved Cesium ion access token could not be read back, so it was kept.");
                }

                return false;
            }

            Write(normalized);
            return true;
        }
    }

    public void Clear()
    {
        using (Lock())
        {
            foreach (string file in new[] { _path, _path + ".tmp" })
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
        }
    }

    private static string Validate(string token) =>
        Normalize(token)
        ?? throw new ArgumentException("A Cesium ion access token is one line of text with no spaces, at most " + MaxTokenLength + " characters.", nameof(token));

    /// <summary>Every Revit on this account shares the file, so each change holds a lock file open with no sharing.</summary>
    private FileStream Lock()
    {
        string? directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        DateTime giveUp = DateTime.UtcNow + LockTimeout;
        while (true)
        {
            try
            {
                return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < giveUp)
            {
                Thread.Sleep(20);
            }
        }
    }

    private void Write(string normalized)
    {
        byte[] plaintext = Encoding.UTF8.GetBytes(normalized);
        byte[] protectedToken;
        try
        {
            protectedToken = _protector.Protect(plaintext);
        }
        finally
        {
            Array.Clear(plaintext, 0, plaintext.Length);
        }

        var document = new Document
        {
            Scheme = _protector.Scheme,
            ProtectedToken = Convert.ToBase64String(protectedToken),
        };

        string temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonConvert.SerializeObject(document, Formatting.Indented));
        if (File.Exists(_path))
        {
            File.Replace(temporary, _path, null);
        }
        else
        {
            File.Move(temporary, _path);
        }
    }

    private static string? Normalize(string? token)
    {
        string trimmed = token?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > MaxTokenLength)
        {
            return null;
        }

        foreach (char c in trimmed)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                return null;
            }
        }

        return trimmed;
    }

    private sealed class Document
    {
        public string? Scheme { get; set; }

        public string? ProtectedToken { get; set; }
    }
}
