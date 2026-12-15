using OmniToolbox.UI.Theme;

namespace OmniToolbox.Config;

public sealed class UIConfig
{
    private UITheme theme = UITheme.LineMidnightIris;

    public static readonly Vector2 DefaultMainWindowSize            = new(1120f, 720f);
    public static readonly Vector2 DefaultItemInformationWindowSize = new(860f, 500f);

    public Vector2 MainWindowSize { get; set; } = DefaultMainWindowSize;

    public Vector2 ItemInformationWindowSize { get; set; } = DefaultItemInformationWindowSize;

    public Dictionary<string, Vector2> ExpandedWindowSizes { get; set; } = new(StringComparer.Ordinal);

    public int ActiveTab { get; set; } = 3;

    public HashSet<string> ExpandedSettingsSections { get; set; } = [];

    public string LastReadChangelogVersion { get; set; } = string.Empty;

    public string LastReadChangelogSignature { get; set; } = string.Empty;

    public HashSet<string> ReadChangelogVersions { get; set; } = new(StringComparer.Ordinal);

    public bool GuideCompleted { get; set; }

    public int GuideCompletedVersion { get; set; }

    public bool ShowLauncherIcon { get; set; } = true;

    public bool ShowOTPrefix = true;

    public bool MultiMonitorEnabled { get; set; }

    public bool WindowsPinned;

    public bool WindowsClickThrough;

    public float WindowOpacity = 1f;

    public float WindowBackgroundBlur;

    public bool DiscordLinkRead { get; set; }

    public bool GitHubLinkRead { get; set; }

    public bool VerificationChannelRead { get; set; }

    public float LauncherIconSize { get; set; } = DefaultLauncherIconSize;

    public float LauncherIconOpacity { get; set; } = DefaultLauncherIconOpacity;

    public Vector2 LauncherIconPosition { get; set; } = new(26f, 260f);

    public UILanguage Language { get; set; } = UILanguage.SimplifiedChinese;

    public CommandDisplayMode CommandDisplayMode { get; set; } = CommandDisplayMode.Chinese;

    public UITheme Theme
    {
        get => theme;
        set => theme = OmniTheme.NormalizeTheme(value);
    }

    public bool LiquidGlassEnabled = true;

    // 保留旧配置与模块接口；模糊效果由滑块数值控制。
    public bool GlassBlurEnabled = true;

    public bool GlassBorderEnabled = true;

    public float GlassMaskOpacity = DEFAULT_GLASS_MASK_OPACITY;

    public float GlassBlurStrength = DEFAULT_GLASS_BLUR_STRENGTH;

    public NumberDisplayMode NumberDisplayMode { get; set; } = NumberDisplayMode.Chinese;

    #region 常量

    public const float DefaultLauncherIconSize = 55f;

    public const float DefaultLauncherIconOpacity = 1f;

    public const float DEFAULT_GLASS_MASK_OPACITY = 0.20f;

    public const float DEFAULT_GLASS_BLUR_STRENGTH = 1.00f;

    #endregion
}
