using OmniToolbox.Config;

namespace OmniToolbox.UI.Theme;

public sealed class ComicStyleScope : IDisposable
{
    private OmniStyleScope scope = new();

    public void Dispose() => scope.Dispose();
}

internal struct OmniStyleScope : IDisposable
{
    private static readonly ImGuiCol[] ColorTargets =
    [
        ImGuiCol.Text,
        ImGuiCol.TextDisabled,
        ImGuiCol.WindowBg,
        ImGuiCol.ChildBg,
        ImGuiCol.PopupBg,
        ImGuiCol.Border,
        ImGuiCol.BorderShadow,
        ImGuiCol.Button,
        ImGuiCol.ButtonHovered,
        ImGuiCol.ButtonActive,
        ImGuiCol.FrameBg,
        ImGuiCol.FrameBgHovered,
        ImGuiCol.FrameBgActive,
        ImGuiCol.CheckMark,
        ImGuiCol.Header,
        ImGuiCol.HeaderHovered,
        ImGuiCol.HeaderActive,
        ImGuiCol.TableHeaderBg,
        ImGuiCol.TableBorderStrong,
        ImGuiCol.TableBorderLight,
        ImGuiCol.TableRowBg,
        ImGuiCol.TableRowBgAlt,
        ImGuiCol.ScrollbarBg,
        ImGuiCol.ScrollbarGrab,
        ImGuiCol.ScrollbarGrabHovered,
        ImGuiCol.ScrollbarGrabActive,
        ImGuiCol.SliderGrab,
        ImGuiCol.SliderGrabActive,
        ImGuiCol.Separator,
        ImGuiCol.SeparatorHovered,
        ImGuiCol.SeparatorActive,
        ImGuiCol.ResizeGrip,
        ImGuiCol.ResizeGripHovered,
        ImGuiCol.ResizeGripActive,
        ImGuiCol.Tab,
        ImGuiCol.TabHovered,
        ImGuiCol.TabActive,
        ImGuiCol.TabUnfocused,
        ImGuiCol.TabUnfocusedActive,
        ImGuiCol.TextSelectedBg,
        ImGuiCol.DragDropTarget,
        ImGuiCol.NavHighlight,
        ImGuiCol.TitleBg,
        ImGuiCol.TitleBgActive,
        ImGuiCol.TitleBgCollapsed,
        ImGuiCol.MenuBarBg
    ];

    private static readonly uint[] CachedColors = new uint[46];
    private static (UITheme Theme, ThemeTokens Tokens, Vector4 ControlAccent, float Scale)? CachedKey;
    private static Vector2 CachedWindowPadding;
    private static Vector2 CachedFramePadding;
    private static Vector2 CachedItemSpacing;
    private static float CachedBorderRadius;
    private static float CachedChildRadius;
    private static float CachedButtonRadius;
    private static float CachedBorderThickness;

    private readonly OmniTheme.ScaleScope scale;
    private bool                          disposed;

    public OmniStyleScope()
    {
        var scaleValue = ImGui.GetFontSize() / OmniTheme.REFERENCE_FONT_SIZE;
        scale = new(scaleValue);
        var theme = OmniTheme.CurrentTheme;
        var tokens = OmniTheme.Tokens;
        var controlAccent = OmniTheme.ControlAccent;
        var key = (theme, tokens, controlAccent, scaleValue);
        if (CachedKey != key)
        {
            CachedKey = key;
            RebuildCache(tokens, controlAccent);
        }

        for (var index = 0; index < ColorTargets.Length; index++)
            ImGui.PushStyleColor(ColorTargets[index], CachedColors[index]);

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, CachedWindowPadding);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, CachedFramePadding);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, CachedItemSpacing);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, CachedBorderRadius);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, CachedChildRadius);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, CachedButtonRadius);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, CachedBorderThickness);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildBorderSize, CachedBorderThickness);
    }

    private static void RebuildCache(ThemeTokens tokens, Vector4 controlAccent)
    {
        var usesMaterial = OmniTheme.UsesMaterial;
        var usesDarkPalette = OmniTheme.UsesDarkPalette;
        var isGlass = OmniTheme.IsGlass;
        var hoverBg = usesMaterial || usesDarkPalette ? OmniTheme.HoverBackground : Lighten(tokens.Surface, 0.08f);
        var activeBg = usesMaterial || usesDarkPalette ? OmniTheme.ActiveBackground : Darken(tokens.Secondary, 0.06f);
        var i = 0;
        CachedColors[i++] = Pack(tokens.Text);
        CachedColors[i++] = Pack(tokens.Text with { W = 0.58f });
        CachedColors[i++] = Pack(tokens.Background);
        CachedColors[i++] = Pack(tokens.Surface with { W = usesDarkPalette ? 0.28f : 0.18f });
        CachedColors[i++] = Pack(isGlass ? OmniTheme.TooltipBackground :
            usesMaterial ? OmniTheme.TooltipBackground with { W = 0.98f } :
            tokens.Primary with { W = 1f });
        CachedColors[i++] = Pack(tokens.Border);
        CachedColors[i++] = Pack(usesMaterial ? Vector4.Zero : tokens.Shadow);
        CachedColors[i++] = Pack(OmniTheme.ControlSurface);
        CachedColors[i++] = Pack(hoverBg);
        CachedColors[i++] = Pack(activeBg);
        CachedColors[i++] = Pack(OmniTheme.InputBackground);
        CachedColors[i++] = Pack(hoverBg);
        CachedColors[i++] = Pack(activeBg);
        CachedColors[i++] = Pack(tokens.Text);
        CachedColors[i++] = Pack(usesMaterial ? tokens.Accent :
            usesDarkPalette ? OmniTheme.ActiveBackground : tokens.Primary);
        CachedColors[i++] = Pack(usesMaterial || usesDarkPalette ? OmniTheme.HoverBackground : tokens.Primary with { W = 0.88f });
        CachedColors[i++] = Pack(tokens.Secondary);
        CachedColors[i++] = Pack(isGlass ? tokens.Surface :
            usesDarkPalette ? tokens.Primary with { W = 0.70f } : tokens.Surface);
        CachedColors[i++] = Pack(tokens.Border);
        CachedColors[i++] = Pack(tokens.Border with { W = MathF.Min(tokens.Border.W, usesDarkPalette ? 0.10f : 0.24f) });
        CachedColors[i++] = 0u;
        CachedColors[i++] = Pack(usesMaterial ? tokens.Surface with { W = 0.04f } :
            usesDarkPalette ? tokens.Secondary with { W = 0.10f } : tokens.Surface with { W = 0.10f });
        CachedColors[i++] = Pack(tokens.Primary with { W = 0.16f });
        CachedColors[i++] = Pack(controlAccent with { W = 0.72f });
        CachedColors[i++] = Pack(controlAccent with { W = 0.84f });
        CachedColors[i++] = Pack(controlAccent);
        CachedColors[i++] = Pack(controlAccent);
        CachedColors[i++] = Pack(controlAccent);
        CachedColors[i++] = Pack(tokens.Primary with { W = 0.48f });
        CachedColors[i++] = Pack(tokens.Primary with { W = 0.70f });
        CachedColors[i++] = Pack(tokens.Primary);
        CachedColors[i++] = Pack(tokens.Secondary with { W = 0.30f });
        CachedColors[i++] = Pack(tokens.Secondary with { W = 0.50f });
        CachedColors[i++] = Pack(tokens.Secondary with { W = 0.70f });
        CachedColors[i++] = Pack(tokens.Surface);
        CachedColors[i++] = Pack(tokens.Secondary);
        CachedColors[i++] = Pack(tokens.Secondary);
        CachedColors[i++] = Pack(tokens.Surface with { W = 0.70f });
        CachedColors[i++] = Pack(tokens.Secondary with { W = 0.70f });
        CachedColors[i++] = Pack(controlAccent with { W = 0.50f });
        CachedColors[i++] = Pack(tokens.Accent);
        CachedColors[i++] = Pack(usesMaterial ? controlAccent : tokens.Accent);
        CachedColors[i++] = Pack(tokens.Primary);
        CachedColors[i++] = Pack(tokens.Primary);
        CachedColors[i++] = Pack(tokens.Primary with { W = 0.54f });
        CachedColors[i++] = Pack(tokens.Surface);

        var windowPadding = OmniTheme.Scale(tokens.WindowPadding);
        CachedWindowPadding   = new Vector2(MathF.Ceiling(windowPadding.X), MathF.Ceiling(windowPadding.Y));
        CachedFramePadding    = OmniTheme.Scale(tokens.FramePadding);
        CachedItemSpacing     = OmniTheme.Scale(tokens.ItemSpacing);
        CachedBorderRadius    = OmniTheme.Scale(tokens.BorderRadius);
        CachedChildRadius     = OmniTheme.Scale(MathF.Max(4f, tokens.BorderRadius - 2f));
        CachedButtonRadius    = OmniTheme.Scale(tokens.ButtonRadius);
        CachedBorderThickness = OmniTheme.Scale(tokens.BorderThickness);
    }

    private static uint Pack(Vector4 color) => OmniTheme.Color(color, 1f);

    private static Vector4 Lighten
    (
        Vector4 color,
        float   amount
    ) => new(
        Math.Clamp(color.X + amount, 0f, 1f),
        Math.Clamp(color.Y + amount, 0f, 1f),
        Math.Clamp(color.Z + amount, 0f, 1f),
        color.W);

    private static Vector4 Darken
    (
        Vector4 color,
        float   amount
    ) => new(
        Math.Clamp(color.X - amount, 0f, 1f),
        Math.Clamp(color.Y - amount, 0f, 1f),
        Math.Clamp(color.Z - amount, 0f, 1f),
        color.W);

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        ImGui.PopStyleVar(VAR_COUNT);
        ImGui.PopStyleColor(ColorTargets.Length);
        scale.Dispose();
    }

    #region 常量

    private const int VAR_COUNT = 9;

    #endregion
}
