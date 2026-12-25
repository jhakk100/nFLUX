namespace Flux.Core;

/// <summary>Stable visible role label; the session UUID remains the identity.</summary>
public static class SessionRoleTag
{
    public const int MaxLength = 24;

    public static bool IsStored(string? tag) => tag is null || (
        tag.Length is > 0 and <= MaxLength && tag[0] is >= 'A' and <= 'Z' &&
        tag[^1] != '-' && !tag.Contains("--", StringComparison.Ordinal) &&
        tag.All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '-'));

    public static string? Normalize(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        // Reject confusable Unicode before canonicalizing ASCII case.
        string trimmed = tag.Trim();
        if (trimmed.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new ArgumentException("이름표는 영문, 숫자, 하이픈으로 입력하세요.");
        string normalized = trimmed.ToUpperInvariant();
        if (!IsStored(normalized))
            throw new ArgumentException("이름표는 영문으로 시작하는 1~24자의 영문/숫자/하이픈입니다.");
        return normalized;
    }

    public static string Display(string? tag, string title) => tag is null ? title : tag + " - " + title;
}
