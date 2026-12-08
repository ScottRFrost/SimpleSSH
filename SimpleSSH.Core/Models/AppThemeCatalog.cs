namespace SimpleSSH.Core.Models;

/// <summary>
/// Built-in color themes inspired by Google Stitch's SimpleSSH Fluent spec and popular editor/terminal palettes.
/// </summary>
public static class AppThemeCatalog
{
    public const string DefaultThemeId = "fluent-dark";

    public static AppThemeDefinition FluentDark { get; } = new(
        Id: "fluent-dark",
        Name: "Fluent Dark",
        Description: "Windows 11 Terminal dark neutral surfaces & Fluent blue accent",
        IsLight: false,
        Surface: "#131313",
        SurfaceContainerLowest: "#0E0E0E",
        SurfaceContainerLow: "#1B1C1C",
        SurfaceContainer: "#202020",
        SurfaceContainerHigh: "#2A2A2A",
        SurfaceContainerHighest: "#353535",
        OnSurface: "#E5E2E1",
        OnSurfaceVariant: "#C0C7D4",
        Outline: "#8A919E",
        OutlineVariant: "#404752",
        Primary: "#A3C9FF",
        OnPrimary: "#00315C",
        PrimaryContainer: "#0078D4",
        OnPrimaryContainer: "#FFFFFF",
        Success: "#6CCB5F",
        SuccessContainer: "#182C1B",
        Warning: "#FCE100",
        Error: "#FFB4AB",
        OnError: "#690005",
        ErrorContainer: "#93000A",
        OnErrorContainer: "#FFDAD6",
        TerminalBackground: 0x000E0E0E,
        TerminalForeground: 0x00CCCCCC,
        TerminalBoldForeground: 0x00F2F2F2,
        TerminalCursor: 0x00A3C9FF,
        TerminalSelectionArgb: 0x580078D4,
        Ansi16:
        [
            0x000C0C0C, 0x00C50F1F, 0x0013A10E, 0x00C19C00,
            0x000037DA, 0x00881798, 0x003A96DD, 0x00CCCCCC,
            0x00767676, 0x00E74856, 0x0016C60C, 0x00F9F1A5,
            0x003B78FF, 0x00B4009E, 0x0061D6D6, 0x00F2F2F2
        ]);

    public static AppThemeDefinition FluentLight { get; } = new(
        Id: "fluent-light",
        Name: "Fluent Light",
        Description: "Warm alabaster WinUI surfaces with high-contrast Fluent blue",
        IsLight: true,
        Surface: "#FCF9F8",
        SurfaceContainerLowest: "#FFFFFF",
        SurfaceContainerLow: "#F6F3F2",
        SurfaceContainer: "#F0EDED",
        SurfaceContainerHigh: "#EAE7E7",
        SurfaceContainerHighest: "#E5E2E1",
        OnSurface: "#1B1C1C",
        OnSurfaceVariant: "#404752",
        Outline: "#6E737F",
        OutlineVariant: "#C0C7D4",
        Primary: "#005FAA",
        OnPrimary: "#FFFFFF",
        PrimaryContainer: "#0078D4",
        OnPrimaryContainer: "#FFFFFF",
        Success: "#44813C",
        SuccessContainer: "#DFF2DC",
        Warning: "#974700",
        Error: "#BA1A1A",
        OnError: "#FFFFFF",
        ErrorContainer: "#FFDAD6",
        OnErrorContainer: "#93000A",
        TerminalBackground: 0x00FFFFFF,
        TerminalForeground: 0x001B1C1C,
        TerminalBoldForeground: 0x00000000,
        TerminalCursor: 0x000078D4,
        TerminalSelectionArgb: 0x440078D4,
        Ansi16:
        [
            0x001B1C1C, 0x00BA1A1A, 0x002E7D32, 0x009E6A03,
            0x00005FAA, 0x008E24AA, 0x00007C91, 0x006E737F,
            0x00404752, 0x00D32F2F, 0x0044813C, 0x00BC5B00,
            0x000078D4, 0x00AB47BC, 0x000097A7, 0x001B1C1C
        ]);

    public static AppThemeDefinition Dracula { get; } = new(
        Id: "dracula",
        Name: "Dracula",
        Description: "Iconic dark vampire theme with vibrant purple, pink & green",
        IsLight: false,
        Surface: "#282A36",
        SurfaceContainerLowest: "#1E1F29",
        SurfaceContainerLow: "#21222C",
        SurfaceContainer: "#2C2E3B",
        SurfaceContainerHigh: "#343746",
        SurfaceContainerHighest: "#44475A",
        OnSurface: "#F8F8F2",
        OnSurfaceVariant: "#C7CCDF",
        Outline: "#7A82A6",
        OutlineVariant: "#44475A",
        Primary: "#BD93F9",
        OnPrimary: "#1E1F29",
        PrimaryContainer: "#9B6DF7",
        OnPrimaryContainer: "#FFFFFF",
        Success: "#50FA7B",
        SuccessContainer: "#1B3827",
        Warning: "#F1FA8C",
        Error: "#FF5555",
        OnError: "#210002",
        ErrorContainer: "#691E24",
        OnErrorContainer: "#FFDAD6",
        TerminalBackground: 0x001E1F29,
        TerminalForeground: 0x00F8F8F2,
        TerminalBoldForeground: 0x00FFFFFF,
        TerminalCursor: 0x00FF79C6,
        TerminalSelectionArgb: 0x6644475A,
        Ansi16:
        [
            0x0021222C, 0x00FF5555, 0x0050FA7B, 0x00F1FA8C,
            0x00BD93F9, 0x00FF79C6, 0x008BE9FD, 0x00F8F8F2,
            0x006272A4, 0x00FF6E6E, 0x0069FF94, 0x00FFFFA5,
            0x00D6ACFF, 0x00FF92DF, 0x00A4FFFF, 0x00FFFFFF
        ]);

    public static AppThemeDefinition Nord { get; } = new(
        Id: "nord",
        Name: "Nord",
        Description: "Arctic, north-bluish clean & calm dark palette",
        IsLight: false,
        Surface: "#2E3440",
        SurfaceContainerLowest: "#242933",
        SurfaceContainerLow: "#292E39",
        SurfaceContainer: "#3B4252",
        SurfaceContainerHigh: "#434C5E",
        SurfaceContainerHighest: "#4C566A",
        OnSurface: "#ECEFF4",
        OnSurfaceVariant: "#D8DEE9",
        Outline: "#7E8BA3",
        OutlineVariant: "#4C566A",
        Primary: "#88C0D0",
        OnPrimary: "#1E2530",
        PrimaryContainer: "#5E81AC",
        OnPrimaryContainer: "#FFFFFF",
        Success: "#A3BE8C",
        SuccessContainer: "#28382B",
        Warning: "#EBCB8B",
        Error: "#BF616A",
        OnError: "#2A1215",
        ErrorContainer: "#682930",
        OnErrorContainer: "#FDE7E9",
        TerminalBackground: 0x00242933,
        TerminalForeground: 0x00D8DEE9,
        TerminalBoldForeground: 0x00ECEFF4,
        TerminalCursor: 0x0088C0D0,
        TerminalSelectionArgb: 0x664C566A,
        Ansi16:
        [
            0x003B4252, 0x00BF616A, 0x00A3BE8C, 0x00EBCB8B,
            0x0081A1C1, 0x00B48EAD, 0x0088C0D0, 0x00E5E9F0,
            0x004C566A, 0x00D06F79, 0x00B1D196, 0x00F0D399,
            0x0088C0D0, 0x00C89EC0, 0x008FBCBB, 0x00ECEFF4
        ]);

    public static AppThemeDefinition OneDarkPro { get; } = new(
        Id: "one-dark-pro",
        Name: "One Dark Pro",
        Description: "Atom & VS Code classic balanced slate with crisp sky accents",
        IsLight: false,
        Surface: "#282C34",
        SurfaceContainerLowest: "#21252B",
        SurfaceContainerLow: "#242830",
        SurfaceContainer: "#2C313C",
        SurfaceContainerHigh: "#333844",
        SurfaceContainerHighest: "#3E4451",
        OnSurface: "#ABB2BF",
        OnSurfaceVariant: "#9DA5B4",
        Outline: "#6B7280",
        OutlineVariant: "#3E4451",
        Primary: "#61AFEF",
        OnPrimary: "#0F2233",
        PrimaryContainer: "#3B82C4",
        OnPrimaryContainer: "#FFFFFF",
        Success: "#98C379",
        SuccessContainer: "#243422",
        Warning: "#E5C07B",
        Error: "#E06C75",
        OnError: "#331215",
        ErrorContainer: "#6E2930",
        OnErrorContainer: "#FFDAD6",
        TerminalBackground: 0x0021252B,
        TerminalForeground: 0x00ABB2BF,
        TerminalBoldForeground: 0x00E6E9EF,
        TerminalCursor: 0x0061AFEF,
        TerminalSelectionArgb: 0x663E4451,
        Ansi16:
        [
            0x00282C34, 0x00E06C75, 0x0098C379, 0x00E5C07B,
            0x0061AFEF, 0x00C678DD, 0x0056B6C2, 0x00ABB2BF,
            0x005C6370, 0x00E06C75, 0x0098C379, 0x00E5C07B,
            0x0061AFEF, 0x00C678DD, 0x0056B6C2, 0x00FFFFFF
        ]);

    public static AppThemeDefinition CatppuccinMocha { get; } = new(
        Id: "catppuccin-mocha",
        Name: "Catppuccin Mocha",
        Description: "Soothing warm dark pastel theme with lavender & sapphire",
        IsLight: false,
        Surface: "#1E1E2E",
        SurfaceContainerLowest: "#11111B",
        SurfaceContainerLow: "#181825",
        SurfaceContainer: "#24273A",
        SurfaceContainerHigh: "#313244",
        SurfaceContainerHighest: "#45475A",
        OnSurface: "#CDD6F4",
        OnSurfaceVariant: "#BAC2DE",
        Outline: "#7F849C",
        OutlineVariant: "#45475A",
        Primary: "#89B4FA",
        OnPrimary: "#11111B",
        PrimaryContainer: "#5B88E0",
        OnPrimaryContainer: "#FFFFFF",
        Success: "#A6E3A1",
        SuccessContainer: "#1F3524",
        Warning: "#F9E2AF",
        Error: "#F38BA8",
        OnError: "#2B1119",
        ErrorContainer: "#6D2337",
        OnErrorContainer: "#FFDAD6",
        TerminalBackground: 0x0011111B,
        TerminalForeground: 0x00CDD6F4,
        TerminalBoldForeground: 0x00F5E0DC,
        TerminalCursor: 0x00F5E0DC,
        TerminalSelectionArgb: 0x6645475A,
        Ansi16:
        [
            0x0045475A, 0x00F38BA8, 0x00A6E3A1, 0x00F9E2AF,
            0x0089B4FA, 0x00F5C2E7, 0x0094E2D5, 0x00BAC2DE,
            0x00585B70, 0x00F38BA8, 0x00A6E3A1, 0x00F9E2AF,
            0x0089B4FA, 0x00F5C2E7, 0x0094E2D5, 0x00A6ADC8
        ]);

    public static AppThemeDefinition TokyoNight { get; } = new(
        Id: "tokyo-night",
        Name: "Tokyo Night",
        Description: "Clean midnight indigo inspired by Tokyo city lights",
        IsLight: false,
        Surface: "#1A1B26",
        SurfaceContainerLowest: "#16161E",
        SurfaceContainerLow: "#1F2335",
        SurfaceContainer: "#24283B",
        SurfaceContainerHigh: "#292E42",
        SurfaceContainerHighest: "#3B4261",
        OnSurface: "#C0CAF5",
        OnSurfaceVariant: "#A9B1D6",
        Outline: "#6E779A",
        OutlineVariant: "#3B4261",
        Primary: "#7AA2F7",
        OnPrimary: "#16161E",
        PrimaryContainer: "#3D59A1",
        OnPrimaryContainer: "#FFFFFF",
        Success: "#9ECE6A",
        SuccessContainer: "#20321E",
        Warning: "#E0AF68",
        Error: "#F7768E",
        OnError: "#2D1117",
        ErrorContainer: "#6E2332",
        OnErrorContainer: "#FFDAD6",
        TerminalBackground: 0x0016161E,
        TerminalForeground: 0x00C0CAF5,
        TerminalBoldForeground: 0x00E4E8FA,
        TerminalCursor: 0x007AA2F7,
        TerminalSelectionArgb: 0x663B4261,
        Ansi16:
        [
            0x0015161E, 0x00F7768E, 0x009ECE6A, 0x00E0AF68,
            0x007AA2F7, 0x00BB9AF7, 0x007DCFFF, 0x00A9B1D6,
            0x00414868, 0x00F7768E, 0x009ECE6A, 0x00E0AF68,
            0x007AA2F7, 0x00BB9AF7, 0x007DCFFF, 0x00C0CAF5
        ]);

    public static AppThemeDefinition SolarizedDark { get; } = new(
        Id: "solarized-dark",
        Name: "Solarized Dark",
        Description: "Precision teal-slate engineered for low eye strain",
        IsLight: false,
        Surface: "#002B36",
        SurfaceContainerLowest: "#001E26",
        SurfaceContainerLow: "#04252E",
        SurfaceContainer: "#073642",
        SurfaceContainerHigh: "#0D424F",
        SurfaceContainerHighest: "#175260",
        OnSurface: "#93A1A1",
        OnSurfaceVariant: "#839496",
        Outline: "#586E75",
        OutlineVariant: "#26525E",
        Primary: "#268BD2",
        OnPrimary: "#FFFFFF",
        PrimaryContainer: "#268BD2",
        OnPrimaryContainer: "#FFFFFF",
        Success: "#859900",
        SuccessContainer: "#1B3314",
        Warning: "#B58900",
        Error: "#DC322F",
        OnError: "#FFFFFF",
        ErrorContainer: "#611A18",
        OnErrorContainer: "#FFDAD6",
        TerminalBackground: 0x00001E26,
        TerminalForeground: 0x00839496,
        TerminalBoldForeground: 0x0093A1A1,
        TerminalCursor: 0x00268BD2,
        TerminalSelectionArgb: 0x66073642,
        Ansi16:
        [
            0x00073642, 0x00DC322F, 0x00859900, 0x00B58900,
            0x00268BD2, 0x00D33682, 0x002AA198, 0x00EEE8D5,
            0x00002B36, 0x00CB4B16, 0x00586E75, 0x00657B83,
            0x00839496, 0x006C71C4, 0x0093A1A1, 0x00FDF6E3
        ]);

    public static AppThemeDefinition SolarizedLight { get; } = new(
        Id: "solarized-light",
        Name: "Solarized Light",
        Description: "Classic warm cream daylight palette with crisp contrast",
        IsLight: true,
        Surface: "#FDF6E3",
        SurfaceContainerLowest: "#FFFDF7",
        SurfaceContainerLow: "#F7F0DC",
        SurfaceContainer: "#EEE8D5",
        SurfaceContainerHigh: "#E6DFCB",
        SurfaceContainerHighest: "#DCD5BF",
        OnSurface: "#586E75",
        OnSurfaceVariant: "#657B83",
        Outline: "#93A1A1",
        OutlineVariant: "#D3CBB8",
        Primary: "#268BD2",
        OnPrimary: "#FFFFFF",
        PrimaryContainer: "#268BD2",
        OnPrimaryContainer: "#FFFFFF",
        Success: "#718C00",
        SuccessContainer: "#E4EED2",
        Warning: "#B58900",
        Error: "#DC322F",
        OnError: "#FFFFFF",
        ErrorContainer: "#FADAD8",
        OnErrorContainer: "#8C1513",
        TerminalBackground: 0x00FDF6E3,
        TerminalForeground: 0x00586E75,
        TerminalBoldForeground: 0x00073642,
        TerminalCursor: 0x00268BD2,
        TerminalSelectionArgb: 0x66EEE8D5,
        Ansi16:
        [
            0x00073642, 0x00DC322F, 0x00859900, 0x00B58900,
            0x00268BD2, 0x00D33682, 0x002AA198, 0x00EEE8D5,
            0x00002B36, 0x00CB4B16, 0x00586E75, 0x00657B83,
            0x00839496, 0x006C71C4, 0x0093A1A1, 0x00FDF6E3
        ]);

    public static AppThemeDefinition Andromeda { get; } = new(
        Id: "andromeda",
        Name: "Andromeda",
        Description: "Deep midnight slate with neon cyan, lime & coral accents",
        IsLight: false,
        Surface: "#23262E",
        SurfaceContainerLowest: "#1B1E25",
        SurfaceContainerLow: "#1F222A",
        SurfaceContainer: "#282C36",
        SurfaceContainerHigh: "#2F3440",
        SurfaceContainerHighest: "#3A404F",
        OnSurface: "#D5CED9",
        OnSurfaceVariant: "#A0A1A7",
        Outline: "#747B8C",
        OutlineVariant: "#3A404F",
        Primary: "#00E8C6",
        OnPrimary: "#002B25",
        PrimaryContainer: "#008B7A",
        OnPrimaryContainer: "#FFFFFF",
        Success: "#96E072",
        SuccessContainer: "#1E331A",
        Warning: "#FFE66D",
        Error: "#EE5D43",
        OnError: "#FFFFFF",
        ErrorContainer: "#6E2519",
        OnErrorContainer: "#FFDAD6",
        TerminalBackground: 0x001B1E25,
        TerminalForeground: 0x00D5CED9,
        TerminalBoldForeground: 0x00FFFFFF,
        TerminalCursor: 0x0000E8C6,
        TerminalSelectionArgb: 0x663A404F,
        Ansi16:
        [
            0x0023262E, 0x00EE5D43, 0x0096E072, 0x00FFE66D,
            0x007CB7FF, 0x00C74DED, 0x0000E8C6, 0x00D5CED9,
            0x005C6370, 0x00FF7B63, 0x00A9EC86, 0x00FFED8A,
            0x0099C7FF, 0x00D975F5, 0x004DF3DA, 0x00FFFFFF
        ]);

    public static AppThemeDefinition Gruvbox { get; } = new(
        Id: "gruvbox",
        Name: "Gruvbox",
        Description: "Warm retro groove with earthy amber, olive & terracotta tones",
        IsLight: false,
        Surface: "#282828",
        SurfaceContainerLowest: "#1D2021",
        SurfaceContainerLow: "#242424",
        SurfaceContainer: "#32302F",
        SurfaceContainerHigh: "#3C3836",
        SurfaceContainerHighest: "#504945",
        OnSurface: "#EBDBB2",
        OnSurfaceVariant: "#D5C4A1",
        Outline: "#928374",
        OutlineVariant: "#504945",
        Primary: "#FABD2F",
        OnPrimary: "#282828",
        PrimaryContainer: "#D65D0E",
        OnPrimaryContainer: "#FBF1C7",
        Success: "#B8BB26",
        SuccessContainer: "#2D3117",
        Warning: "#FABD2F",
        Error: "#FB4934",
        OnError: "#FFFFFF",
        ErrorContainer: "#781E14",
        OnErrorContainer: "#FBF1C7",
        TerminalBackground: 0x001D2021,
        TerminalForeground: 0x00EBDBB2,
        TerminalBoldForeground: 0x00FBF1C7,
        TerminalCursor: 0x00FABD2F,
        TerminalSelectionArgb: 0x66504945,
        Ansi16:
        [
            0x00282828, 0x00CC241D, 0x0098971A, 0x00D79921,
            0x00458588, 0x00B16286, 0x00689D6A, 0x00A89984,
            0x00928374, 0x00FB4934, 0x00B8BB26, 0x00FABD2F,
            0x0083A598, 0x00D3869B, 0x008EC07C, 0x00EBDBB2
        ]);

    public static AppThemeDefinition MonokaiNoob { get; } = new(
        Id: "monokai-noob",
        Name: "Monokai Noob",
        Description: "Rich charcoal studio palette with vivid gold, magenta & mint highlights",
        IsLight: false,
        Surface: "#2D2A2E",
        SurfaceContainerLowest: "#221F22",
        SurfaceContainerLow: "#272428",
        SurfaceContainer: "#353236",
        SurfaceContainerHigh: "#403E41",
        SurfaceContainerHighest: "#4E4B4F",
        OnSurface: "#FCFCFA",
        OnSurfaceVariant: "#C1C0C0",
        Outline: "#727072",
        OutlineVariant: "#4E4B4F",
        Primary: "#FFD866",
        OnPrimary: "#221F22",
        PrimaryContainer: "#FFD866",
        OnPrimaryContainer: "#221F22",
        Success: "#A9DC76",
        SuccessContainer: "#28361E",
        Warning: "#FC9867",
        Error: "#FF6188",
        OnError: "#221F22",
        ErrorContainer: "#7A1F36",
        OnErrorContainer: "#FFDAD6",
        TerminalBackground: 0x00221F22,
        TerminalForeground: 0x00FCFCFA,
        TerminalBoldForeground: 0x00FFFFFF,
        TerminalCursor: 0x00FFD866,
        TerminalSelectionArgb: 0x664E4B4F,
        Ansi16:
        [
            0x00403E41, 0x00FF6188, 0x00A9DC76, 0x00FFD866,
            0x00FC9867, 0x00AB9DF2, 0x0078DCE8, 0x00FCFCFA,
            0x00727072, 0x00FF6188, 0x00A9DC76, 0x00FFD866,
            0x00FC9867, 0x00AB9DF2, 0x0078DCE8, 0x00FCFCFA
        ]);

    public static AppThemeDefinition Default => FluentDark;

    public static IReadOnlyList<AppThemeDefinition> All { get; } =
    [
        Andromeda,
        CatppuccinMocha,
        Dracula,
        FluentDark,
        FluentLight,
        Gruvbox,
        MonokaiNoob,
        Nord,
        OneDarkPro,
        SolarizedDark,
        SolarizedLight,
        TokyoNight
    ];

    public static AppThemeDefinition Resolve(string? themeId)
    {
        if (!string.IsNullOrWhiteSpace(themeId))
        {
            foreach (var theme in All)
            {
                if (theme.Id.Equals(themeId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return theme;
                }
            }
        }

        return Default;
    }
}
