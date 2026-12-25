namespace KeyShield.Contracts;

internal static class ContractGuard
{
    public const int MaxIdentifierLength = 64;

    public static bool IsValidRequestId(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64)
        {
            return false;
        }

        foreach (char c in value)
        {
            if (!IsAsciiLetterOrDigit(c) && c != '-' && c != '_')
            {
                return false;
            }
        }

        return true;
    }

    public static void ValidateRequestId(string? requestId)
    {
        if (!IsValidRequestId(requestId))
        {
            throw new ContractValidationException(
                "Request ID must be 1-64 ASCII letters, digits, '-' or '_'.");
        }
    }

    public static bool IsValidIdentifier(string? value, int maxLength = MaxIdentifierLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length > maxLength)
        {
            return false;
        }

        if (!IsAsciiLetterOrDigit(value[0]))
        {
            return false;
        }

        foreach (char c in value)
        {
            if (!IsAsciiLetterOrDigit(c) && c != '.' && c != '_' && c != ':' && c != '-')
            {
                return false;
            }
        }

        return !value.Contains("..", StringComparison.Ordinal);
    }

    public static void ValidateIdentifier(string? value, string fieldName, int maxLength = MaxIdentifierLength)
    {
        if (!IsValidIdentifier(value, maxLength))
        {
            throw new ContractValidationException(
                $"Field '{fieldName}' must be a 1-{maxLength} character identifier containing only ASCII letters, digits, '.', '_', ':', or '-' and must not contain '..'.");
        }
    }

    public static bool IsValidDetailCode(string? value)
    {
        return IsValidIdentifier(value, MaxIdentifierLength);
    }

    public static void ValidateDetailCode(string? value)
    {
        if (!IsValidDetailCode(value))
        {
            throw new ContractValidationException("Detail codes must be valid identifiers.");
        }
    }

    public static void ValidateDefinedEnum<TEnum>(TEnum value, string fieldName) where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            throw new ContractValidationException($"Field '{fieldName}' has an undefined value.");
        }
    }

    private static bool IsAsciiLetterOrDigit(char c)
    {
        return char.IsAsciiLetterOrDigit(c);
    }
}
