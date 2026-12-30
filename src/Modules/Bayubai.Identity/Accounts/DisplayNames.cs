namespace Bayubai.Identity.Accounts;

internal static class DisplayNames
{
    public const int MaxLength = 100;

    public static string Normalize(string? name)
    {
        var trimmed = string.Concat((name ?? string.Empty).Where(character => !char.IsControl(character))).Trim();
        if (trimmed.Length <= MaxLength)
        {
            return trimmed;
        }

        // PostgreSQL refuses half of a surrogate pair, so an emoji on the boundary is dropped whole.
        return trimmed[..(char.IsHighSurrogate(trimmed[MaxLength - 1]) ? MaxLength - 1 : MaxLength)];
    }
}
