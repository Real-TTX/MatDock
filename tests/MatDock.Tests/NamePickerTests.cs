using MatDock.Web.Support;
using Xunit;

namespace MatDock.Tests;

public sealed class NamePickerTests
{
    [Fact]
    public void What_is_there_is_listed_and_a_chosen_name_that_is_gone_stays_ticked()
    {
        var choices = NamePicker.From(["web", "Db"], ["web", " old ", ""]);

        Assert.Equal([new("Db", false, true), new("old", true, false), new("web", true, true)], choices);
    }

    [Fact]
    public void Without_a_list_nothing_is_said_to_be_missing()
        => Assert.Equal([new("web", true, true)], NamePicker.From(null, ["web"]));
}
