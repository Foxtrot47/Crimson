using System;
using System.Text.RegularExpressions;

namespace Crimson.Core;

public static partial class SensitiveDataRedactor
{
    public const string Redacted = "[REDACTED]";

    public static string UriWithoutQuery(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return Redacted;

        return uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
    }

    public static string Fields(string value) => SensitiveFieldPattern().Replace(
        value,
        match =>
        {
            var quote = match.Groups[3].Success ? "\"" : match.Groups[4].Success ? "'" : "";
            return $"{match.Groups[1].Value}{match.Groups[2].Value}{quote}{Redacted}{quote}";
        });

    [GeneratedRegex(
        "(?i)(?<![A-Za-z0-9_-])(access_token|refresh_token|id_token|exchange_code|authorization|password|code|code_verifier|client_secret|clientSecret|pc_sign|requestToken|licenseKey|ticket|rememberMeTicket|twoFactorAuthenticationTicket|sessionId|ubi-sessionid|ubi-2fa-code|ubi-2facode)([\"']?\\s*[:=]\\s*)(?:(\")(?:\\\\.|[^\"\\\\])*\"|(')(?:\\\\.|[^'\\\\])*'|(?:Bearer|Basic|Ubi_v1|ubi_2fa_v1)\\s+(?:t=)?[^&\\s\"',}\\r\\n]+|[^&\\s\"',}\\r\\n]+)",
        RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveFieldPattern();
}
