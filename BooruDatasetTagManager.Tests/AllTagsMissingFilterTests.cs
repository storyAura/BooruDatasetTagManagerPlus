using System.Collections.Generic;
using Xunit;

namespace BooruDatasetTagManager.Tests;

/// <summary>
/// Covers the "only tags missing in the current image" filter of
/// <see cref="AllTagsList"/>: the visible list must expose exactly the tags the
/// selected image(s) do NOT already have, and must re-evaluate whenever the
/// selection or the image's tag list changes.
/// </summary>
public sealed class AllTagsMissingFilterTests
{
    private static AllTagsList CreateList(params string[] tags)
    {
        var list = new AllTagsList();
        foreach (string tag in tags)
            list.AddTag(tag);
        return list;
    }

    private static List<string> CurrentImage(params string[] tags) => new List<string>(tags);

    [Fact]
    public void MissingOnlyHidesTagsTheImageAlreadyHas()
    {
        AllTagsList list = CreateList("1girl", "solo", "long hair", "blue eyes", "smile", "sky");

        list.SetFilterMissingOnly(true, () => CurrentImage("1girl", "solo", "long hair"));

        Assert.Equal(3, list.Count);
        Assert.Equal(new[] { "blue eyes", "sky", "smile" }, new[] { list[0].Tag, list[1].Tag, list[2].Tag });
    }

    [Fact]
    public void MissingOnlyRestoresEveryTagWhenDisabled()
    {
        AllTagsList list = CreateList("1girl", "solo", "long hair", "blue eyes");
        list.SetFilterMissingOnly(true, () => CurrentImage("1girl", "solo"));
        Assert.Equal(2, list.Count);

        list.SetFilterMissingOnly(false, null);

        Assert.Equal(4, list.Count);
    }

    [Fact]
    public void ProviderIsReReadOnEveryRefresh()
    {
        AllTagsList list = CreateList("1girl", "solo", "long hair", "blue eyes");
        List<string> image = CurrentImage("1girl");
        list.SetFilterMissingOnly(true, () => image);
        Assert.Equal(3, list.Count);

        // Selecting another image re-evaluates without toggling the mode.
        image = CurrentImage("1girl", "solo", "long hair");
        list.SetFilterMissingOnly(true, () => image);

        Assert.Equal(1, list.Count);
        Assert.Equal("blue eyes", list[0].Tag);
    }

    [Fact]
    public void InvalidateThenUpdatePicksUpNewTagsOnTheImage()
    {
        AllTagsList list = CreateList("1girl", "solo", "long hair", "blue eyes");
        List<string> image = CurrentImage("1girl");
        list.SetFilterMissingOnly(true, () => image);

        // The user added "solo" to the image: the tag must vanish from the
        // missing-only view on the next refresh.
        image.Add("solo");
        list.UpdateFilter();

        Assert.Equal(2, list.Count);
        Assert.Equal("blue eyes", list[0].Tag);
        Assert.Equal("long hair", list[1].Tag);
    }

    [Fact]
    public void MissingOnlyCombinesWithTextFilter()
    {
        AllTagsList list = CreateList("1girl", "solo", "long hair", "short hair", "blue eyes");
        list.SetFilterMissingOnly(true, () => CurrentImage("1girl"));
        list.Filter = "hair";

        Assert.Equal(2, list.Count);
        Assert.Equal("long hair", list[0].Tag);
        Assert.Equal("short hair", list[1].Tag);
    }

    [Fact]
    public void MissingOnlyCombinesWithCategoryFilter()
    {
        AllTagsList list = CreateList("1girl", "solo", "long hair", "blue eyes");
        list.SetFilterMissingOnly(true, () => CurrentImage("1girl"));
        list.SetCategoryFilter(tag => tag.EndsWith("hair"));

        Assert.Equal(1, list.Count);
        Assert.Equal("long hair", list[0].Tag);
    }

    [Fact]
    public void RemoveFilterClearsMissingOnlyMode()
    {
        AllTagsList list = CreateList("1girl", "solo", "long hair");
        list.SetFilterMissingOnly(true, () => CurrentImage("1girl"));
        Assert.Equal(2, list.Count);

        ((System.ComponentModel.IBindingListView)list).RemoveFilter();

        Assert.Equal(3, list.Count);
        Assert.False(list.IsFilterMissingOnly());
    }

    [Fact]
    public void SetFilterByCountTurnsMissingOnlyOff()
    {
        AllTagsList list = CreateList("1girl", "solo", "long hair");
        list.SetFilterMissingOnly(true, () => CurrentImage("1girl"));
        Assert.True(list.IsFilterMissingOnly());

        list.SetFilterByCount(1);

        Assert.False(list.IsFilterMissingOnly());
        Assert.True(list.IsFilterByCount());
    }

    [Fact]
    public void NullProviderDisablesTheMode()
    {
        AllTagsList list = CreateList("1girl", "solo");

        list.SetFilterMissingOnly(true, null);

        Assert.False(list.IsFilterMissingOnly());
        Assert.Equal(2, list.Count);
    }

    [Fact]
    public void ThrowingProviderLeavesTheListIntact()
    {
        AllTagsList list = CreateList("1girl", "solo");

        list.SetFilterMissingOnly(true, () => throw new InvalidOperationException("selection gone"));

        // Degrades to "nothing excluded" instead of propagating/recreating rows
        // that would desync the grid.
        Assert.Equal(2, list.Count);
    }

    [Fact]
    public void MissingOnlySurvivesTagAddedToTheDataset()
    {
        AllTagsList list = CreateList("1girl", "solo");
        list.SetFilterMissingOnly(true, () => CurrentImage("1girl"));

        list.AddTag("smile");

        Assert.Equal(2, list.Count);
        Assert.Equal("smile", list[0].Tag);
        Assert.Equal("solo", list[1].Tag);
    }

    [Fact]
    public void ComparingIsOrdinalAndTrimInsensitive()
    {
        AllTagsList list = CreateList("1girl", "solo");
        list.SetFilterMissingOnly(true, () => CurrentImage(" 1girl "));

        Assert.Equal(1, list.Count);
        Assert.Equal("solo", list[0].Tag);
    }
}
