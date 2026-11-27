namespace MuseRAM.App;

/// <summary>Colour families the user can pick. Each family has a light and a dark variant.</summary>
public enum ThemeFamily
{
    Mono,
    Blue,
    Orange
}

/// <summary>
/// The colour tokens behind every DynamicResource brush. Styles only reference token names,
/// so adding a family means adding one more pair of tables here.
/// </summary>
public static class ThemePalette
{
    private static readonly Dictionary<(ThemeFamily, bool), IReadOnlyDictionary<string, string>> Cache = new();

    /// <summary>Reads a stored family name; anything unknown falls back to blue.</summary>
    public static ThemeFamily Parse(string? value) =>
        Enum.TryParse<ThemeFamily>(value, ignoreCase: true, out var family) && Enum.IsDefined(family)
            ? family
            : ThemeFamily.Blue;

    public static IReadOnlyDictionary<string, string> For(ThemeFamily family, bool light)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue((family, light), out var cached)) return cached;
            var baseline = light ? BlueLight : BlueDark;
            var overrides = (family, light) switch
            {
                (ThemeFamily.Mono, true) => MonoLight,
                (ThemeFamily.Mono, false) => MonoDark,
                (ThemeFamily.Orange, true) => OrangeLight,
                (ThemeFamily.Orange, false) => OrangeDark,
                (ThemeFamily.Blue, true) => BlueLightNeutrals,
                (ThemeFamily.Blue, false) => BlueDarkNeutrals,
                _ => null
            };
            IReadOnlyDictionary<string, string> result = baseline;
            if (overrides is not null)
            {
                var merged = new Dictionary<string, string>(baseline);
                foreach (var (key, color) in overrides) merged[key] = color;
                result = merged;
            }
            Cache[(family, light)] = result;
            return result;
        }
    }

    // Blue sits on slate neutrals (cool greys); the zinc base stays for monochrome.
    private static readonly IReadOnlyDictionary<string, string> BlueLightNeutrals = new Dictionary<string, string>
    {
        ["WindowBrush"] = "#F8FAFC",
        ["SurfaceRaisedBrush"] = "#F1F5F9",
        ["BorderBrush"] = "#E2E8F0",
        ["TextBrush"] = "#0F172A",
        ["MutedBrush"] = "#64748B",
        ["NavigationBrush"] = "#F8FAFC",
        ["NavigationHoverBrush"] = "#EEF2F7",
        ["NavigationPressedBrush"] = "#E2E8F0",
        ["SidebarAccentBrush"] = "#E3EBFA",
        ["SecondaryHoverBrush"] = "#E5EAF1",
        ["AlternateRowBrush"] = "#F1F5F9",
        ["ScrollTrackBrush"] = "#E2E8F0",
        ["ScrollThumbBrush"] = "#94A3B8",
        ["BrandLogoBrush"] = "#0F172A",
        ["BrandLogoTextBrush"] = "#F8FAFC",
        ["BrandLogoBorderBrush"] = "#0F172A",
    };

    // Blue sits on slate neutrals (cool greys); the zinc base stays for monochrome.
    private static readonly IReadOnlyDictionary<string, string> BlueDarkNeutrals = new Dictionary<string, string>
    {
        ["WindowBrush"] = "#0A0F18",
        ["SurfaceBrush"] = "#0F1521",
        ["SurfaceRaisedBrush"] = "#172031",
        ["BorderBrush"] = "#233046",
        ["TextBrush"] = "#F1F5F9",
        ["MutedBrush"] = "#94A3B8",
        ["NavigationBrush"] = "#0A0F18",
        ["NavigationHoverBrush"] = "#162033",
        ["NavigationPressedBrush"] = "#22304A",
        ["SidebarAccentBrush"] = "#1B2A46",
        ["SecondaryHoverBrush"] = "#1E2A3F",
        ["AlternateRowBrush"] = "#111a28",
        ["ScrollTrackBrush"] = "#233046",
        ["ScrollThumbBrush"] = "#64748B",
        ["ToastBrush"] = "#172031",
        ["BrandLogoBrush"] = "#F1F5F9",
        ["BrandLogoTextBrush"] = "#0A0F18",
        ["BrandLogoBorderBrush"] = "#F1F5F9",
    };

    // Each family pairs its accent with its own neutral tint (zinc, slate or stone).
    private static readonly IReadOnlyDictionary<string, string> MonoLight = new Dictionary<string, string>
    {
        ["AccentSoftBrush"] = "#E9E9EC",
        ["AccentBrush"] = "#18181B",
        ["AccentHoverBrush"] = "#27272A",
        ["AccentPressedBrush"] = "#3F3F46",
        ["PrimaryActionBrush"] = "#18181B",
        ["PrimaryActionHoverBrush"] = "#27272A",
        ["PrimaryActionPressedBrush"] = "#3F3F46",
        ["PrimaryActionTextBrush"] = "#FAFAFA",
        ["ScrollThumbHoverBrush"] = "#52525B",
        ["ChartSecondaryBrush"] = "#D4D4D8"
    };

    private static readonly IReadOnlyDictionary<string, string> MonoDark = new Dictionary<string, string>
    {
        ["AccentSoftBrush"] = "#2A2A2F",
        ["AccentBrush"] = "#FAFAFA",
        ["AccentHoverBrush"] = "#E4E4E7",
        ["AccentPressedBrush"] = "#D4D4D8",
        ["PrimaryActionBrush"] = "#FAFAFA",
        ["PrimaryActionHoverBrush"] = "#E4E4E7",
        ["PrimaryActionPressedBrush"] = "#D4D4D8",
        ["PrimaryActionTextBrush"] = "#18181B",
        ["ScrollThumbHoverBrush"] = "#D4D4D8",
        ["ChartSecondaryBrush"] = "#52525B"
    };

    private static readonly IReadOnlyDictionary<string, string> OrangeLight = new Dictionary<string, string>
    {
        ["AccentSoftBrush"] = "#FFF0E3",
        ["AccentBrush"] = "#EA580C",
        ["AccentHoverBrush"] = "#C2410C",
        ["AccentPressedBrush"] = "#9A3412",
        ["PrimaryActionBrush"] = "#EA580C",
        ["PrimaryActionHoverBrush"] = "#C2410C",
        ["PrimaryActionPressedBrush"] = "#9A3412",
        ["PrimaryActionTextBrush"] = "#FFFFFF",
        ["ScrollThumbHoverBrush"] = "#F97316",
        ["ChartSecondaryBrush"] = "#FDC9A4",
        ["WindowBrush"] = "#FAFAF9",
        ["SurfaceRaisedBrush"] = "#F5F5F4",
        ["BorderBrush"] = "#E7E5E4",
        ["TextBrush"] = "#1C1917",
        ["MutedBrush"] = "#78716C",
        ["NavigationBrush"] = "#FAFAF9",
        ["NavigationHoverBrush"] = "#F2EFEC",
        ["NavigationPressedBrush"] = "#E7E5E4",
        ["SidebarAccentBrush"] = "#FBE9DD",
        ["SecondaryHoverBrush"] = "#EBE7E3",
        ["AlternateRowBrush"] = "#F5F5F4",
        ["ScrollTrackBrush"] = "#E7E5E4",
        ["ScrollThumbBrush"] = "#A8A29E",
        ["BrandLogoBrush"] = "#1C1917",
        ["BrandLogoTextBrush"] = "#FAFAF9",
        ["BrandLogoBorderBrush"] = "#1C1917"
    };

    private static readonly IReadOnlyDictionary<string, string> OrangeDark = new Dictionary<string, string>
    {
        ["AccentSoftBrush"] = "#36210F",
        ["AccentBrush"] = "#FB923C",
        ["AccentHoverBrush"] = "#FDBA74",
        ["AccentPressedBrush"] = "#EA580C",
        ["PrimaryActionBrush"] = "#FB923C",
        ["PrimaryActionHoverBrush"] = "#FDBA74",
        ["PrimaryActionPressedBrush"] = "#EA580C",
        ["PrimaryActionTextBrush"] = "#1A0E05",
        ["ScrollThumbHoverBrush"] = "#FDBA74",
        ["ChartSecondaryBrush"] = "#7A3D18",
        ["WindowBrush"] = "#0D0A09",
        ["SurfaceBrush"] = "#15110F",
        ["SurfaceRaisedBrush"] = "#1F1A17",
        ["BorderBrush"] = "#2F2925",
        ["TextBrush"] = "#FAFAF9",
        ["MutedBrush"] = "#A8A29E",
        ["NavigationBrush"] = "#0D0A09",
        ["NavigationHoverBrush"] = "#201A16",
        ["NavigationPressedBrush"] = "#2E2621",
        ["SidebarAccentBrush"] = "#33221A",
        ["SecondaryHoverBrush"] = "#29221E",
        ["AlternateRowBrush"] = "#181310",
        ["ScrollTrackBrush"] = "#2F2925",
        ["ScrollThumbBrush"] = "#78716C",
        ["ToastBrush"] = "#1F1A17",
        ["BrandLogoBrush"] = "#FAFAF9",
        ["BrandLogoTextBrush"] = "#0D0A09",
        ["BrandLogoBorderBrush"] = "#FAFAF9"
    };

    // Neutral surfaces follow shadcn's zinc scale; the accent is the existing MuseRAM blue.
    private static readonly IReadOnlyDictionary<string, string> BlueLight = new Dictionary<string, string>
    {
        ["WindowBrush"] = "#FAFAFA",
        ["SurfaceBrush"] = "#FFFFFF",
        ["SurfaceRaisedBrush"] = "#F4F4F5",
        ["BorderBrush"] = "#E4E4E7",
        ["TextBrush"] = "#18181B",
        ["MutedBrush"] = "#71717A",
        ["NavigationBrush"] = "#FAFAFA",
        ["NavigationHoverBrush"] = "#F0F0F2",
        ["NavigationPressedBrush"] = "#E4E4E7",
        ["SidebarAccentBrush"] = "#EBEBEE",
        ["SecondaryHoverBrush"] = "#E8E8EB",
        ["DangerBrush"] = "#DC2626",
        ["DangerHoverBrush"] = "#B91C1C",
        ["AlternateRowBrush"] = "#F4F4F5",
        ["ScrollTrackBrush"] = "#E4E4E7",
        ["ScrollThumbBrush"] = "#A1A1AA",
        ["ScrollThumbHoverBrush"] = "#6384D6",
        ["AccentSoftBrush"] = "#E8EEFC",
        ["AccentBrush"] = "#4169B1",
        ["AccentHoverBrush"] = "#31589B",
        ["AccentPressedBrush"] = "#27477E",
        ["PrimaryActionBrush"] = "#4169B1",
        ["PrimaryActionHoverBrush"] = "#31589B",
        ["PrimaryActionPressedBrush"] = "#27477E",
        ["PrimaryActionTextBrush"] = "#FFFFFF",
        ["SuccessBrush"] = "#15803D",
        ["SuccessSoftBrush"] = "#E7F6EC",
        ["WarningBrush"] = "#B45309",
        ["WarningSoftBrush"] = "#FDF1E3",
        ["WarningHoverBrush"] = "#92400E",
        ["WarningPressedBrush"] = "#78350F",
        ["DangerSoftBrush"] = "#FDECEC",
        ["ActionTextBrush"] = "#FFFFFF",
        ["BrandLogoBrush"] = "#18181B",
        ["BrandLogoTextBrush"] = "#FAFAFA",
        ["BrandLogoBorderBrush"] = "#18181B",
        ["LiteBrush"] = "#15803D",
        ["TurboBrush"] = "#B45309",
        ["UltimateBrush"] = "#B91C1C",
        ["ToastBrush"] = "#FFFFFF",
        ["ChartSecondaryBrush"] = "#AFC4EE",
        ["TierLiteBrush"] = "#16A34A",
        ["TierTurboBrush"] = "#EA580C",
        ["TierUltimateBrush"] = "#DC2626",
        ["ShadowBrush"] = "#18181B",
        // Categorical chart series, fixed order (validated: adjacent CVD ΔE ≥ 9.1, normal ≥ 19.6).
        ["ChartSeries1Brush"] = "#2A78D6",
        ["ChartSeries2Brush"] = "#EB6834",
        ["ChartSeries3Brush"] = "#1BAF7A",
        ["ChartSeries4Brush"] = "#EDA100",
        ["ChartSeries5Brush"] = "#E87BA4",
        ["ChartSeries6Brush"] = "#008300",
        ["ChartSeries7Brush"] = "#6250D6",
        ["ChartOtherBrush"] = "#A1A1AA",
        // Memory composition parts that are not processes: structural, quieter than the series.
        ["CompositionKernelBrush"] = "#52525B",
        ["CompositionCompressionBrush"] = "#6250D6",
        ["CompositionSharedBrush"] = "#D4D4D8",
        ["CompositionModifiedBrush"] = "#B07D62",
        ["CompositionStandbyBrush"] = "#B9D3F5",
        ["CompositionFreeBrush"] = "#E4E4E7"
    };

    private static readonly IReadOnlyDictionary<string, string> BlueDark = new Dictionary<string, string>
    {
        ["WindowBrush"] = "#0B0B0C",
        ["SurfaceBrush"] = "#111113",
        ["SurfaceRaisedBrush"] = "#1B1B1F",
        ["BorderBrush"] = "#27272A",
        ["TextBrush"] = "#FAFAFA",
        ["MutedBrush"] = "#A1A1AA",
        ["NavigationBrush"] = "#0B0B0C",
        ["NavigationHoverBrush"] = "#1C1C20",
        ["NavigationPressedBrush"] = "#2A2A30",
        ["SidebarAccentBrush"] = "#222227",
        ["SecondaryHoverBrush"] = "#26262B",
        ["DangerBrush"] = "#B91C1C",
        ["DangerHoverBrush"] = "#991B1B",
        ["AlternateRowBrush"] = "#151518",
        ["ScrollTrackBrush"] = "#27272A",
        ["ScrollThumbBrush"] = "#71717A",
        ["ScrollThumbHoverBrush"] = "#A8C0FF",
        ["AccentSoftBrush"] = "#1C2540",
        ["AccentBrush"] = "#7C9CEB",
        ["AccentHoverBrush"] = "#A8C0FF",
        ["AccentPressedBrush"] = "#6384D6",
        ["PrimaryActionBrush"] = "#7C9CEB",
        ["PrimaryActionHoverBrush"] = "#A8C0FF",
        ["PrimaryActionPressedBrush"] = "#6384D6",
        ["PrimaryActionTextBrush"] = "#111318",
        ["SuccessBrush"] = "#4ADE80",
        ["SuccessSoftBrush"] = "#13261A",
        ["WarningBrush"] = "#D6A13A",
        ["WarningSoftBrush"] = "#2A2112",
        ["WarningHoverBrush"] = "#E0B85C",
        ["WarningPressedBrush"] = "#B98224",
        ["DangerSoftBrush"] = "#2C1616",
        ["ActionTextBrush"] = "#FFFFFF",
        ["BrandLogoBrush"] = "#FAFAFA",
        ["BrandLogoTextBrush"] = "#09090B",
        ["BrandLogoBorderBrush"] = "#FAFAFA",
        ["LiteBrush"] = "#4ADE80",
        ["TurboBrush"] = "#D6A13A",
        ["UltimateBrush"] = "#F87171",
        ["ToastBrush"] = "#18181B",
        ["ChartSecondaryBrush"] = "#3B4C78",
        ["TierLiteBrush"] = "#16A34A",
        ["TierTurboBrush"] = "#EA580C",
        ["TierUltimateBrush"] = "#DC2626",
        ["ShadowBrush"] = "#000000",
        // Same hues stepped for dark surfaces (validated: adjacent CVD ΔE ≥ 8.4, all ≥ 3:1).
        ["ChartSeries1Brush"] = "#3987E5",
        ["ChartSeries2Brush"] = "#D95926",
        ["ChartSeries3Brush"] = "#199E70",
        ["ChartSeries4Brush"] = "#C98500",
        ["ChartSeries5Brush"] = "#D55181",
        ["ChartSeries6Brush"] = "#0CA30C",
        ["ChartSeries7Brush"] = "#9085E9",
        ["ChartOtherBrush"] = "#52525B",
        ["CompositionKernelBrush"] = "#A1A1AA",
        ["CompositionCompressionBrush"] = "#9085E9",
        ["CompositionSharedBrush"] = "#3F3F46",
        ["CompositionModifiedBrush"] = "#A87B63",
        ["CompositionStandbyBrush"] = "#2B4A73",
        ["CompositionFreeBrush"] = "#27272A"
    };
}
