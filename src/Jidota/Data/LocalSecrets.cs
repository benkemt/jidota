using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jidota.Data;

/// <summary>
/// The local secrets of jidota (ARCHITECTURE.md §2.2 Secret at rest, §9.1, §9.3): the PostgreSQL
/// password in <c>secrets.json</c>, written by <c>jidota init</c>, and the API token in
/// <c>api.token</c>, written at each <c>jidota start</c> (ticket 31). Neither value is ever logged,
/// put in <c>config.json</c> or in an error message (Invariant 11).
/// </summary>
internal sealed class LocalSecrets(JidotaPaths paths)
{
    private sealed record SecretsDocument(string PostgresPassword);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public void WritePostgresPassword(string password) =>
        OwnerOnlyFile.Write(paths.SecretsFile, JsonSerializer.SerializeToUtf8Bytes(new SecretsDocument(password), JsonOptions));

    /// <summary>The password, or <c>null</c> when <c>jidota init</c> has not stored one yet.</summary>
    public string? ReadPostgresPassword()
    {
        if (!File.Exists(paths.SecretsFile))
            return null;
        return JsonSerializer.Deserialize<SecretsDocument>(OwnerOnlyFile.Read(paths.SecretsFile), JsonOptions)?.PostgresPassword;
    }

    /// <summary>
    /// Writes a new random token to <c>api.token</c> and returns it: 32 bytes from the system's
    /// cryptographic generator, base64url so it can go in a header and in the dashboard URL as is.
    /// </summary>
    public string WriteNewApiToken()
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        OwnerOnlyFile.Write(paths.ApiTokenFile, Encoding.UTF8.GetBytes(token));
        return token;
    }

    /// <summary>The token, or <c>null</c> when no instance was started yet.</summary>
    public string? ReadApiToken() =>
        File.Exists(paths.ApiTokenFile) ? Encoding.UTF8.GetString(OwnerOnlyFile.Read(paths.ApiTokenFile)) : null;
}

/// <summary>
/// A file only the current user can read. The one place that checks the OS (§2.2):
/// <list type="bullet">
/// <item>Windows: the whole content is encrypted with DPAPI for the current user
/// (<see cref="ProtectedData"/>), so the file on disk is the DPAPI blob, not the clear text.</item>
/// <item>Linux (and any other OS): the clear text in a file of mode 0600, the protection <c>gh</c>
/// and <c>claude</c> give their own tokens. The mode is set when the file is created, so the content
/// is never readable by others, even for an instant.</item>
/// </list>
/// </summary>
internal static class OwnerOnlyFile
{
    private const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static void Write(string path, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllBytes(path, ProtectedData.Protect(content, optionalEntropy: null, DataProtectionScope.CurrentUser));
            return;
        }

        // An existing file keeps its mode on overwrite: set it before writing the new content.
        if (File.Exists(path))
            File.SetUnixFileMode(path, OwnerReadWrite);
        using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            UnixCreateMode = OwnerReadWrite,
        });
        stream.Write(content);
    }

    public static byte[] Read(string path)
    {
        var content = File.ReadAllBytes(path);
        return OperatingSystem.IsWindows()
            ? ProtectedData.Unprotect(content, optionalEntropy: null, DataProtectionScope.CurrentUser)
            : content;
    }
}
