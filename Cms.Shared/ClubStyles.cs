namespace Cms.Shared;

/// <summary>
/// Club styles (styles phase 1): the club setting club.theme holds a style id. A style is a named bundle of the admin
/// UI: design tokens (admin-ui/app/themes.css), the hall view and small signature parts. The four club themes of
/// <see cref="ClubThemes"/> are styles too and keep their two modes. The six new styles have one mode each:
/// plan (A, light floor plan), board (B, dark departure board), notebook (C, light squared paper), onair (D, dark
/// esports broadcast), keycaps (E, light keycap hall), lan2004 (F, olive LAN club of the 2000s, a dark mode) and
/// lanshift (quiet graphite with one Signal Blue accent and an editable hall map, a dark mode).
/// The lock screens of the club PCs know only the four themes: the server sends them <see cref="LauncherTheme"/>,
/// the nearest theme. An older agent that still gets an unknown name reads it as cyber (ClubThemes.Normalize).
/// </summary>
public static class ClubStyles
{
    public const string Plan = "plan";
    public const string Board = "board";
    public const string Notebook = "notebook";
    public const string OnAir = "onair";
    public const string Keycaps = "keycaps";
    public const string Lan2004 = "lan2004";
    public const string Lanshift = "lanshift";

    /// <summary>The new styles, in the order of the style picker.</summary>
    public static readonly IReadOnlyList<string> New = new[] { Plan, Board, Notebook, OnAir, Keycaps, Lan2004, Lanshift };

    /// <summary>Every style id: the four club themes, then the new styles.</summary>
    public static readonly IReadOnlyList<string> All = ClubThemes.All.Concat(New).ToArray();

    /// <summary>The one mode of a new style, and its panel surface (--bg-panel of its block in themes.css).</summary>
    private static readonly IReadOnlyDictionary<string, (string Mode, string Surface, string Launcher)> NewStyles =
        new Dictionary<string, (string, string, string)>
        {
            [Plan] = (ClubThemes.LightMode, "#FFFFFF", ClubThemes.Light),
            [Board] = (ClubThemes.DarkMode, "#101C2F", ClubThemes.ProDark),
            [Notebook] = (ClubThemes.LightMode, "#FFFFFF", ClubThemes.Light),
            [OnAir] = (ClubThemes.DarkMode, "#121925", ClubThemes.ProDark),
            [Keycaps] = (ClubThemes.LightMode, "#FBFBFB", ClubThemes.Light),
            [Lan2004] = (ClubThemes.DarkMode, "#434A3A", ClubThemes.ProDark),
            [Lanshift] = (ClubThemes.DarkMode, "#17191C", ClubThemes.ProDark),
        };

    /// <summary>The style id (any case, spaces around it are ignored); null for an unknown style.</summary>
    public static string? Find(string? style)
    {
        var id = style?.Trim().ToLowerInvariant();
        return id != null && All.Contains(id) ? id : null;
    }

    /// <summary>The style, or cyber when it is missing or unknown (a newer server, a manual database edit).</summary>
    public static string Normalize(string? style) => Find(style) ?? ClubThemes.Cyber;

    /// <summary>True for the new styles (one mode, their own hall view).</summary>
    public static bool IsNew(string? style) => NewStyles.ContainsKey(Normalize(style));

    /// <summary>The modes of the style: both for a club theme, the one mode of a new style.</summary>
    public static IReadOnlyList<string> Modes(string? style)
    {
        var id = Normalize(style);
        return NewStyles.TryGetValue(id, out var s) ? new[] { s.Mode } : ClubThemes.Modes;
    }

    /// <summary>The mode a style starts in (the only mode of a new style).</summary>
    public static string DefaultMode(string? style)
    {
        var id = Normalize(style);
        return NewStyles.TryGetValue(id, out var s) ? s.Mode : ClubThemes.DefaultMode(id);
    }

    /// <summary>The panel surface (#RRGGBB) of the style in the mode; a mode that the style does not have means its default mode.</summary>
    public static string SurfaceHex(string? style, string? mode)
    {
        var id = Normalize(style);
        return NewStyles.TryGetValue(id, out var s) ? s.Surface : ClubThemes.SurfaceHex(id, mode);
    }

    /// <summary>
    /// The club theme for the lock screens of the PCs: the style itself for a club theme, else the nearest theme
    /// (light for the light styles, pro-dark for the dark ones). The launcher of this version knows only the four themes.
    /// </summary>
    public static string LauncherTheme(string? style)
    {
        var id = Normalize(style);
        return NewStyles.TryGetValue(id, out var s) ? s.Launcher : id;
    }

    /// <summary>
    /// The surfaces that an owner accent must suit: the surface of every mode of the style, and for a new style also
    /// the surface of the lock screen theme that the PCs show (the default mode of <see cref="LauncherTheme"/>).
    /// </summary>
    public static IReadOnlyList<(string Mode, string Surface)> AccentSurfaces(string? style)
    {
        var id = Normalize(style);
        var list = Modes(id).Select(m => (m, SurfaceHex(id, m))).ToList();
        if (IsNew(id))
        {
            var launcher = LauncherTheme(id);
            var mode = ClubThemes.DefaultMode(launcher);
            list.Add((mode, ClubThemes.SurfaceHex(launcher, mode)));
        }
        return list;
    }

    /// <summary>The surface with the lowest contrast to the accent, and that contrast ratio.</summary>
    public static (string Mode, double Ratio) WorstAccentContrast(string? style, string accentHex) =>
        AccentSurfaces(style).Select(s => (s.Mode, Ratio: ColorContrast.Ratio(accentHex, s.Surface))).MinBy(x => x.Ratio);

    /// <summary>True when the accent is readable as a UI colour (3:1) on every surface of the style.</summary>
    public static bool AccentFits(string? style, string accentHex) => WorstAccentContrast(style, accentHex).Ratio >= ClubThemes.MinAccentContrast;
}
