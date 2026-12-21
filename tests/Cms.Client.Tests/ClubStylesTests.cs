using Cms.Shared;
using Xunit;

namespace Cms.Client.Tests;

/// <summary>
/// Club styles (styles phase 1, and lanshift): the eleven ids, the one mode of a new style, the nearest lock screen theme of a new style,
/// and the safe fallback of an agent of this version that gets a style name it does not know.
/// </summary>
public sealed class ClubStylesTests
{
    [Theory]
    [InlineData("plan", "plan")]
    [InlineData(" BOARD ", "board")]
    [InlineData("notebook", "notebook")]
    [InlineData("OnAir", "onair")]
    [InlineData("keycaps", "keycaps")]
    [InlineData("lan2004", "lan2004")]
    [InlineData(" Lanshift", "lanshift")]
    [InlineData("pro-dark", "pro-dark")]
    [InlineData("neon", "cyber")]
    [InlineData("", "cyber")]
    [InlineData(null, "cyber")]
    public void Normalize_knows_the_eleven_styles(string? input, string expected) => Assert.Equal(expected, ClubStyles.Normalize(input));

    [Fact]
    public void All_is_the_four_themes_then_the_seven_new_styles()
    {
        Assert.Equal(new[] { "cyber", "pro-dark", "light", "arcade", "plan", "board", "notebook", "onair", "keycaps", "lan2004", "lanshift" }, ClubStyles.All);
        Assert.All(ClubThemes.All, theme => Assert.False(ClubStyles.IsNew(theme)));
        Assert.All(ClubStyles.New, style => Assert.True(ClubStyles.IsNew(style)));
        Assert.Null(ClubStyles.Find("neon"));
    }

    [Theory]
    [InlineData("plan", "light", "light")]
    [InlineData("board", "dark", "pro-dark")]
    [InlineData("notebook", "light", "light")]
    [InlineData("onair", "dark", "pro-dark")]
    [InlineData("keycaps", "light", "light")]
    [InlineData("lan2004", "dark", "pro-dark")]
    [InlineData("lanshift", "dark", "pro-dark")]
    public void A_new_style_has_one_mode_and_a_lock_screen_theme_of_that_mode(string style, string mode, string launcher)
    {
        Assert.Equal(new[] { mode }, ClubStyles.Modes(style));
        Assert.Equal(mode, ClubStyles.DefaultMode(style));
        Assert.Equal(launcher, ClubStyles.LauncherTheme(style));
        // The lock screen theme is a theme that the launcher knows, and it starts in the mode of the style
        Assert.Contains(launcher, ClubThemes.All);
        Assert.Equal(mode, ClubThemes.DefaultMode(launcher));
        // A mode that the style does not have means its one mode
        Assert.Equal(ClubStyles.SurfaceHex(style, mode), ClubStyles.SurfaceHex(style, mode == "dark" ? "light" : "dark"));
    }

    [Fact]
    public void A_club_theme_keeps_its_two_modes_its_surfaces_and_its_lock_screen()
    {
        foreach (var theme in ClubThemes.All)
        {
            Assert.Equal(ClubThemes.Modes, ClubStyles.Modes(theme));
            Assert.Equal(theme, ClubStyles.LauncherTheme(theme));
            foreach (var mode in ClubThemes.Modes)
                Assert.Equal(ClubThemes.SurfaceHex(theme, mode), ClubStyles.SurfaceHex(theme, mode));
            Assert.Equal(ClubThemes.Modes.Select(m => (m, ClubThemes.SurfaceHex(theme, m))), ClubStyles.AccentSurfaces(theme));
        }
    }

    [Fact]
    public void An_unknown_style_means_cyber_everywhere()
    {
        Assert.Equal("cyber", ClubStyles.LauncherTheme("neon"));
        Assert.Equal(ClubThemes.SurfaceHex("cyber", "dark"), ClubStyles.SurfaceHex("neon", null));
        Assert.Equal(ClubThemes.Modes, ClubStyles.Modes("neon"));
    }

    [Fact]
    public void The_accent_of_a_new_style_must_suit_its_surface_and_the_lock_screen()
    {
        // Ink on the white sheet of plan and on the warm paper of the Light lock screen
        Assert.True(ClubStyles.AccentFits("plan", "#1D232B"));
        // Amber on the navy board, and on the graphite of the Pro Dark lock screen
        Assert.True(ClubStyles.AccentFits("board", "#F2B63E"));
        // Amber on the white sheet is too pale
        Assert.False(ClubStyles.AccentFits("plan", "#F2B63E"));
        var worst = ClubStyles.WorstAccentContrast("plan", "#F2B63E");
        Assert.Equal("light", worst.Mode);
        Assert.True(worst.Ratio < ClubThemes.MinAccentContrast);
        // Two surfaces for a new style: its own and the lock screen theme (the light mode of Light)
        Assert.Equal(2, ClubStyles.AccentSurfaces("plan").Count);
        Assert.Contains(("light", ClubThemes.SurfaceHex("light", "light")), ClubStyles.AccentSurfaces("plan"));
        // Lanshift: Signal Blue suits the night graphite and the Pro Dark lock screen
        Assert.True(ClubStyles.AccentFits("lanshift", "#4C97F5"));
        Assert.Equal("#17191C", ClubStyles.SurfaceHex("lanshift", "dark"));
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("lan2004")]
    [InlineData("lanshift")]
    public void An_agent_that_gets_a_new_style_name_falls_back_to_cyber(string style)
    {
        // The server sends the nearest theme, but an agent of this version must also survive a raw style name
        // (an older server build, a manual edit): Normalized() reads an unknown theme as cyber, never as an error.
        var settings = ClientSettings.Parse($"{{\"language\":\"uk\",\"currency\":\"UAH\",\"theme\":\"{style}\"}}")!;
        Assert.Equal("cyber", settings.Normalized().Theme);
        Assert.Equal("Cyber", LockScreenTheme.DictionaryName(style));
    }
}
