using Bayubai.Identity.Accounts;

namespace Bayubai.Identity.Tests;

public class DisplayNamesTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("  Anna  ", "Anna")]
    [InlineData("An\0na\u0007", "Anna")]
    public void Normalizes_provider_names(string? name, string expected) => DisplayNames.Normalize(name).ShouldBe(expected);

    [Fact]
    public void Long_name_is_cut_to_the_column_length() =>
        DisplayNames.Normalize(new string('a', 150)).ShouldBe(new string('a', DisplayNames.MaxLength));

    [Fact]
    public void Emoji_on_the_boundary_is_dropped_whole() =>
        DisplayNames.Normalize(new string('a', DisplayNames.MaxLength - 1) + "\U0001F600").ShouldBe(new string('a', DisplayNames.MaxLength - 1));
}
