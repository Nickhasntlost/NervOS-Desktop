using System.Text.RegularExpressions;

namespace NervOS.Core.Agents;

public static partial class FolderSecretFilter
{
    private static readonly HashSet<string> SecretExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pem", ".key", ".pfx", ".p12", ".crt", ".cer", ".der",
        ".jks", ".keystore", ".kdbx", ".ppk", ".tfvars", ".token", ".secret"
    };

    private static readonly HashSet<string> SecretNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".env", "credentials.json", "secrets.json", ".npmrc", ".pypirc", ".netrc",
        ".git-credentials", ".htpasswd", "id_rsa", "id_ed25519", "id_ecdsa", "id_dsa"
    };

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git"
    };

    public static bool IsIgnoredDirectory(string directoryName) => IgnoredDirectories.Contains(directoryName);

    public static bool IsSecretFile(string relativeOrFileName)
    {
        var name = Path.GetFileName(relativeOrFileName);
        if (string.IsNullOrEmpty(name)) return false;
        if (SecretNames.Contains(name)) return true;
        if (name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".tfvars.json", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase) &&
            name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.StartsWith("client_secret", StringComparison.OrdinalIgnoreCase) &&
            name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.StartsWith("service-account", StringComparison.OrdinalIgnoreCase) &&
            name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.Contains(".credentials", StringComparison.OrdinalIgnoreCase)) return true;
        var extension = Path.GetExtension(name);
        return extension.Length > 0 && SecretExtensions.Contains(extension);
    }

    public static string Redact(string text, out int count)
    {
        count = 0;
        if (string.IsNullOrEmpty(text)) return text;
        var localCount = 0;
        string Replace(Regex regex, string input, string replacement)
        {
            return regex.Replace(input, match =>
            {
                localCount++;
                return replacement;
            });
        }

        var result = Replace(PrivateKeyBlockRegex(), text, "[REDACTED_PRIVATE_KEY]");
        result = Replace(KnownApiKeyRegex(), result, "[REDACTED_API_KEY]");
        result = Replace(KnownTokenRegex(), result, "[REDACTED_TOKEN]");
        result = Replace(AwsAccessKeyRegex(), result, "[REDACTED_KEY]");
        result = BearerTokenRegex().Replace(result, match =>
        {
            localCount++;
            return "Bearer [REDACTED_TOKEN]";
        });
        result = SecretAssignmentRegex().Replace(result, match =>
        {
            var value = match.Groups["val"].Value;
            if (value.StartsWith("[REDACTED", StringComparison.OrdinalIgnoreCase)) return match.Value;
            localCount++;
            return $"{match.Groups["prefix"].Value}{match.Groups["sep"].Value}{match.Groups["quote"].Value}[REDACTED]{match.Groups["quote"].Value}";
        });
        count = localCount;
        return result;
    }

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----", RegexOptions.Compiled, 200)]
    private static partial Regex PrivateKeyBlockRegex();

    [GeneratedRegex(@"\b(?:sk-[A-Za-z0-9_-]{16,}|AIza[0-9A-Za-z_-]{20,}|numes_[A-Za-z0-9_-]{12,})\b", RegexOptions.Compiled, 200)]
    private static partial Regex KnownApiKeyRegex();

    [GeneratedRegex(@"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|xox[baprs]-[A-Za-z0-9-]{16,})\b", RegexOptions.Compiled, 200)]
    private static partial Regex KnownTokenRegex();

    [GeneratedRegex(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.Compiled, 200)]
    private static partial Regex AwsAccessKeyRegex();

    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9._-]{20,}", RegexOptions.Compiled | RegexOptions.IgnoreCase, 200)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"(?<prefix>(?:password|passwd|pwd|api[_-]?key|secret|access[_-]?token|auth[_-]?token|client[_-]?secret|connection[_-]?string))(?<sep>\s*[:=]\s*)(?<quote>[""']?)(?<val>[^\s""',;}\r\n]{6,})\k<quote>", RegexOptions.Compiled | RegexOptions.IgnoreCase, 200)]
    private static partial Regex SecretAssignmentRegex();
}
