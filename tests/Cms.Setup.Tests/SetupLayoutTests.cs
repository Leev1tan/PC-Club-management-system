using System.Xml.Linq;
using Xunit;

namespace Cms.Setup.Tests;

/// <summary>
/// The layout of the setup window (Cms.Setup/MainWindow.xaml). WPF does not run on Linux, so the layout rules are checked in
/// the source, like tests/Cms.Client.Tests/LockScreenLayoutTests.cs.
/// </summary>
public sealed class SetupLayoutTests
{
    private static readonly XNamespace Wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static string RepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ClubManagementSystem.sln")))
                return Path.Combine(dir.FullName, relative);
        }
        throw new InvalidOperationException("Repository root (ClubManagementSystem.sln) not found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void The_footer_buttons_keep_their_height_next_to_a_long_red_text()
    {
        // Windows test 2026-12-03, defect 3: the 4-line local-address text next to Update stretched Cancel and Update to about
        // 76 px instead of 38 px (a DockPanel stretches its children to its height)
        var doc = XDocument.Load(RepoFile("Cms.Setup/MainWindow.xaml"));
        var formError = doc.Descendants(Wpf + "TextBlock").Single(e => (string?)e.Attribute(X + "Name") == "FormError");
        var footer = formError.Parent!;
        Assert.Equal(Wpf + "DockPanel", footer.Name);
        var buttons = footer.Elements(Wpf + "Button").ToList();
        Assert.Contains(buttons, b => (string?)b.Attribute(X + "Name") == "PrimaryButton");
        Assert.Contains(buttons, b => (string?)b.Attribute(X + "Name") == "CloseButton");
        Assert.All(buttons, b => Assert.Equal("Center", (string?)b.Attribute("VerticalAlignment")));

        // The full text stays readable: it wraps, and nothing cuts it
        Assert.Equal("Wrap", (string?)formError.Attribute("TextWrapping"));
        Assert.Null(formError.Attribute("TextTrimming"));
        Assert.Null(formError.Attribute("Height"));
        Assert.Null(formError.Attribute("MaxHeight"));
    }
}
