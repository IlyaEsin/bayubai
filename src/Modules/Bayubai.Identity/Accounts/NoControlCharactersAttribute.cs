using System.ComponentModel.DataAnnotations;

namespace Bayubai.Identity.Accounts;

// PostgreSQL text cannot hold U+0000, and no other control character belongs in a name.
[AttributeUsage(AttributeTargets.Property)]
internal sealed class NoControlCharactersAttribute : ValidationAttribute
{
    public override bool IsValid(object? value) => value is null || (value is string text && !text.Any(char.IsControl));
}
