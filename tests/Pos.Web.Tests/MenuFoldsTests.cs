using FluentAssertions;
using Pos.SharedUI;

namespace Pos.Web.Tests;

/// <summary>The main menu remembers what was folded without hiding the page on screen.</summary>
public sealed class MenuFoldsTests
{
    [Fact]
    public void AChoice_IsKept_AndSurvivesStorage()
    {
        MenuFolds folds = new();
        folds.Toggle("Inventory", openByDefault: true);
        folds.Toggle("Stores", openByDefault: false);

        MenuFolds reopened = new();
        reopened.Load(folds.Save());

        reopened.IsOpen("Inventory", openByDefault: true).Should().BeFalse();
        reopened.IsOpen("Stores", openByDefault: false).Should().BeTrue();
        reopened.IsOpen("Products", openByDefault: false).Should().BeFalse("nobody chose anything for it");
    }

    [Fact]
    public void ArrivingInAFoldedSection_ShowsIt_UntilThePersonFoldsIt()
    {
        MenuFolds folds = new();
        folds.Arrive("Stores");
        folds.IsOpen("Stores", openByDefault: false).Should().BeTrue();

        folds.Toggle("Stores", openByDefault: false);
        folds.IsOpen("Stores", openByDefault: false).Should().BeFalse();

        folds.Arrive("Stores");
        folds.IsOpen("Stores", openByDefault: false).Should().BeFalse("another page of the same section is not a new arrival");

        folds.Arrive("Products");
        folds.Arrive("Stores");
        folds.IsOpen("Stores", openByDefault: false).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Stores\n=1\nStores=maybe")]
    public void UnreadableStorage_IsIgnored(string? saved)
    {
        MenuFolds folds = new();
        folds.Load(saved);
        folds.IsOpen("Stores", openByDefault: false).Should().BeFalse();
        folds.Save().Should().BeEmpty();
    }
}
