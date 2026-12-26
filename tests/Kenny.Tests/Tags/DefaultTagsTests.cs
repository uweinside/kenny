using Kenny.Core.Tags;

namespace Kenny.Tests.Tags;

public sealed class DefaultTagsTests
{
    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void Every_default_tag_can_be_saved_and_a_proposed_one_says_when_it_does_not_apply(string language)
    {
        var tags = DefaultTags.For(language);

        Assert.All(tags, tag =>
        {
            // Saving a default unchanged in the settings must not alter it.
            Assert.Equivalent(TagStore.Normalize(tag), tag, strict: true);
            Assert.InRange(tag.Name.Length, 1, TagStore.MaxNameLength);
            Assert.InRange(tag.Rule.Length, 1, TagStore.MaxRuleLength);
            Assert.InRange(tag.Exclusion.Length, tag.Mode == TagMode.Manual ? 0 : 1, TagStore.MaxRuleLength);
        });
        Assert.Equal(tags.Count, tags.Select(tag => tag.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(2, tags.Count(tag => tag.Mode == TagMode.Manual && TagDefinition.StatusTags.Contains(tag.Name)));
    }
}
