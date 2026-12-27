using OmniToolbox.Config;
using OmenTools;
using static OmniToolbox.UI.Theme.LiquidGlassRenderer;

namespace OmniToolbox.UI.Theme;

internal sealed class LiquidGlassTheme : IDisposable
{
    private static readonly ThemeTokens Tokens = OmniTheme.LineGreenTokens with
    {
        Primary = new Vector4(0.16f, 0.16f, 0.16f, 0.52f),
        Secondary = new Vector4(1f, 0.95f, 0.97f, 0.22f),
        Accent = new Vector4(1f, 0.91f, 0.95f, 0.05f),
        Background = new Vector4(0.08f, 0.08f, 0.08f, UIConfig.DEFAULT_GLASS_MASK_OPACITY),
        Surface = new Vector4(0.16f, 0.16f, 0.16f, 0.10f),
        Text = new Vector4(0.96f, 0.96f, 0.96f, 1f),
        Success = new Vector4(0.36f, 0.80f, 0.57f, 1f),
        Warning = new Vector4(0.95f, 0.74f, 0.32f, 1f),
        Error = new Vector4(1f, 0.42f, 0.38f, 1f),
        Border = new Vector4(1f, 1f, 1f, 0.18f),
        Shadow = new Vector4(0f, 0f, 0f, 0.24f),
        ButtonRadius = 6f,
        BorderThickness = 1.1f,
        HighlightStrength = 0.38f
    };

    private readonly UIConfig            config;
    private readonly LiquidGlassRenderer renderer;
    private readonly Dalamud.Interface.IUiBuilder uiBuilder;
    private UITheme                      lastTheme;
    private bool                         lastGlassEnabled;
    private float                        lastMaskOpacity = float.NaN;
    private bool                         lastGlassBorderEnabled;
    private long                         nextReducedMotionCheckTick;

    internal LiquidGlassTheme(UIConfig config)
    {
        this.config = config;
        renderer    = new LiquidGlassRenderer(DService.Instance().PI);
        if (config.LiquidGlassEnabled && config.Theme == UITheme.LiquidGlass)
        {
            renderer.Prewarm();
        }

        lastTheme                   = config.Theme;
        lastGlassEnabled            = config.LiquidGlassEnabled;
        OmniTheme.LiquidGlassTokens = Tokens;
        OmniTheme.GlassPainter      = DrawSurface;
        uiBuilder                   = DService.Instance().UIBuilder;
        uiBuilder.Draw += BeginFrame;
        uiBuilder.HideUi += Reset;
    }

    public void Dispose()
    {
        uiBuilder.Draw -= BeginFrame;
        uiBuilder.HideUi -= Reset;
        OmniTheme.GlassPainter      = null;
        OmniTheme.LiquidGlassTokens = null;
        OmniTheme.ResetMaterialState();
        renderer.Dispose();
    }

    private void BeginFrame()
    {
        if (config.Theme != UITheme.LiquidGlass && lastTheme != UITheme.LiquidGlass && !GlassMotion.HasStates)
            return;

        var maskOpacity = Math.Clamp(config.GlassMaskOpacity, 0f, 1f);
        var glassBorderEnabled = config.GlassBorderEnabled;
        if (!lastMaskOpacity.Equals(maskOpacity) || lastGlassBorderEnabled != glassBorderEnabled)
        {
            lastMaskOpacity        = maskOpacity;
            lastGlassBorderEnabled = glassBorderEnabled;
            OmniTheme.LiquidGlassTokens = Tokens with
            {
                Primary = Tokens.Primary with
                {
                    W = MathF.Max(Tokens.Primary.W, maskOpacity)
                },
                Background = Tokens.Background with
                {
                    W = maskOpacity
                },
                Border = glassBorderEnabled ? Tokens.Border : Vector4.Zero
            };
        }

        var now = Environment.TickCount64;
        if (now >= nextReducedMotionCheckTick)
        {
            nextReducedMotionCheckTick = now + 500;
            GlassMotion.Mode = uiBuilder.ShouldUseReducedMotion
                ? UIMotionMode.Reduced
                : UIMotionMode.Full;
        }
        renderer.TrimIdleCapture();
        if (GlassMotion.HasStates)
        {
            GlassMotion.Prune();
        }
        if (lastTheme == config.Theme && lastGlassEnabled == config.LiquidGlassEnabled)
            return;

        Reset();
        lastTheme        = config.Theme;
        lastGlassEnabled = config.LiquidGlassEnabled;
    }

    private void Reset()
    {
        renderer.Reset();
        OmniTheme.ResetMaterialState();
    }

    private bool DrawSurface
    (
        ImDrawListPtr drawList,
        Vector2       pos,
        Vector2       size,
        Vector4       fill,
        float         radius,
        float         opacity,
        bool          sampleBackground,
        ImDrawFlags   corners,
        uint          interactionID,
        bool          selected
    )
    {
        var isAccent = !sampleBackground && selected;
        var canSampleBackground = ImGui.GetWindowViewport().ID == ImGui.GetMainViewport().ID;
        if (!OmniWindowAppearance.IsActive && canSampleBackground && sampleBackground &&
            config.GlassBlurStrength > 0f &&
            (corners == ImDrawFlags.None || (corners & ImDrawFlags.RoundCornersAll) == ImDrawFlags.RoundCornersAll))
        {
            ImGuiHelpers.AddBlurBehind(drawList, pos, pos + size,
                Math.Clamp(config.GlassBlurStrength, 0f, 2.5f), radius, Vector4.Zero, Vector4.Zero, 0f);
        }

        if (canSampleBackground && config.LiquidGlassEnabled)
        {
            var hovered = !GlassMotion.IsDisabled && ImGui.IsWindowHovered() &&
                          ImGui.IsMouseHoveringRect(pos, pos + size, true);
            var hoverAmount = interactionID == 0
                ? hovered ? 1f : 0f
                : GlassMotion.Value(interactionID, 14, hovered ? 1f : 0f, 0.14f);
            var material = sampleBackground
                ? LiquidGlassMaterial.Clear
                : isAccent ? LiquidGlassMaterial.Accent : LiquidGlassMaterial.Control;
            var opticalScale = OmniTheme.ScaleValue * (sampleBackground ? 1f : 0.65f);
            renderer.DrawPanel(drawList, pos, pos + size, radius, opacity, corners, material,
                15f * opticalScale, 0.22f, ImGui.GetIO().DeltaTime,
                GlassMotion.Mode, hoverAmount);
        }

        if (isAccent)
            fill = OmniTheme.Tokens.Accent;
        if (sampleBackground && !OmniTheme.HasCustomBackground)
            fill.W = Math.Clamp(config.GlassMaskOpacity, 0f, 1f);
        var tint = fill with
        {
            W = fill.W * opacity
        };
        drawList.AddRectFilled(pos, pos + size, OmniTheme.Color(tint), radius, corners);
        if (config.GlassBorderEnabled)
        {
            var border = isAccent
                ? Vector4.Lerp(OmniTheme.Tokens.Border, fill with
                {
                    W = 0.30f
                }, 0.55f)
                : OmniTheme.Tokens.Border;
            drawList.AddRect(pos, pos + size,
                OmniTheme.Color(border with
                {
                    W = border.W * opacity
                }),
                radius, corners, OmniTheme.BorderThickness());
        }
        return true;
    }
}
