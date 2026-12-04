using System.Globalization;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiSeStringRenderer;
using Lumina.Text.ReadOnly;
using OmenTools.ImGuiOm;
using OmenTools.OmenService;
using OmniToolbox.Collections;
using OmniToolbox.UI.Theme;
using OmniToolbox.UI.Widgets;
using TreeToolKit;

namespace OmniToolbox.UI.Controls;

public static partial class OmniControls
{
    private static readonly List<FavoriteParticle> FavoriteParticles         = [];
    private static double                          FavoriteEffectsDrawnAt    = -1d;
    private static uint                            HelpTooltipSourceID;
    private static Vector2                         HelpTooltipSourcePosition;
    private static int                             HelpTooltipFrame          = -1;
    private static int                             HelpTooltipIndex;
    private static readonly Dictionary<FontAwesomeIcon, string> IconTexts = [];
    private static readonly Dictionary<(string ID, FontAwesomeIcon Icon), string> IconButtonIDs = [];
    private static readonly Dictionary<string, string> DisplayLabels = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, (string Label, string ID)> ControlLabels = new(StringComparer.Ordinal);
    private static readonly Dictionary<int, string> TooltipWindowNames = [];
    private static string SplitTooltipSource = string.Empty;
    private static string[] SplitTooltipLines = [];
    private static readonly Dictionary<(nint Font, float Size, string Text), float> TextVisualOffsets = [];
    private static long TextVisualFontRevision = -1;

    public static bool RoundedSelectable
    (
        string               label,
        bool                 selected = false,
        ImGuiSelectableFlags flags = ImGuiSelectableFlags.None,
        Vector2              size = default
    )
        => RoundedSelectable(label, selected, flags, size, true);

    public static bool RoundedSelectable
    (
        string               label,
        bool                 selected,
        ImGuiSelectableFlags flags,
        Vector2              size,
        bool                 wrapText
    )
        => DrawSelectable(label, selected, flags, size, wrapText, true);

    public static bool RoundedMenuItem
    (
        string label,
        bool   enabled = true
    )
        => RoundedMenuItem(label, default, enabled);

    public static bool RoundedMenuItem
    (
        string  label,
        Vector2 size,
        bool    enabled = true
    )
        => DrawSelectable(label, false, enabled ? ImGuiSelectableFlags.None : ImGuiSelectableFlags.Disabled, size, false, true);

    private static bool DrawSelectable
    (
        string               label,
        bool                 selected,
        ImGuiSelectableFlags flags,
        Vector2              size,
        bool                 wrapText,
        bool                 rounded
    )
    {
        using var disabled = (flags & ImGuiSelectableFlags.Disabled) != 0 ? ImRaii.Disabled() : null;
        var position = ImGui.GetCursorScreenPos();
        var text = DisplayLabel(label);
        var availableWidth = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
        var width = size.X > 0f ? MathF.Min(size.X, availableWidth) : availableWidth;
        var padding = text.Length > 0 ? ImGui.GetStyle().FramePadding : Vector2.Zero;
        if (!wrapText)
        {
            padding.Y = 0f;
            width     = MathF.Ceiling(MathF.Max(1f, MathF.Max(size.X, OmniTextMeasurements.Measure(text).X + padding.X * 2f)));
        }
        padding.X = MathF.Min(padding.X, MathF.Max(0f, (width - 1f) * 0.5f));
        var wrapWidth = wrapText ? MathF.Max(1f, width - padding.X * 2f) : 0f;
        var textSize = OmniTextMeasurements.Measure(text, false, wrapWidth);
        var rowSize = new Vector2(width,
            MathF.Ceiling(MathF.Max(size.Y, MathF.Max(textSize.Y, ImGui.GetTextLineHeight()) + padding.Y * 2f)));
        var textColor = ImGui.GetColorU32(ImGuiCol.Text);
        var selectedColor = ImGui.GetColorU32(ImGuiCol.Header);
        var hoveredColor = ImGui.GetColorU32(ImGuiCol.HeaderHovered);
        var activeColor = ImGui.GetColorU32(ImGuiCol.HeaderActive);
        bool clicked;
        using (ControlScope.PushColor(ImGuiCol.Text, Vector4.Zero))
        {
            using var headers = rounded ? ControlScope.PushColor(ImGuiCol.Header, Vector4.Zero)
                .Push(ImGuiCol.HeaderHovered, Vector4.Zero)
                .Push(ImGuiCol.HeaderActive, Vector4.Zero) : default;
            ImGuiP.GetCurrentWindow().DC.CurrLineTextBaseOffset = 0f;
            // 保留原生选择项的 ID、点击、弹层关闭和导航行为，仅替换绘制。
            clicked = ImGui.Selectable(label, selected, flags, rowSize);
        }
        var drawList = ImGui.GetWindowDrawList();
        if (rounded && (selected || ImGui.IsItemHovered() || ImGui.IsItemActive()))
        {
            drawList.AddRectFilled(position, position + rowSize,
                ImGui.IsItemActive() ? activeColor : ImGui.IsItemHovered() ? hoveredColor : selectedColor,
                MathF.Min(rowSize.Y * 0.5f, OmniTheme.Scale(OmniTheme.Tokens.ButtonRadius)));
        }
        var contentSize = Vector2.Max(Vector2.Zero, rowSize - padding * 2f);
        var textPosition = position + padding + Vector2.Max(Vector2.Zero, contentSize - textSize) *
            new Vector2(ImGui.GetStyle().SelectableTextAlign.X, 0.5f);
        drawList.PushClipRect(position + padding, position + rowSize - padding, true);
        drawList.AddText(ImGui.GetFont(), ImGui.GetFontSize(),
            textPosition, textColor, text, wrapWidth);
        drawList.PopClipRect();
        return clicked;
    }

    public static bool CheckedSelectable
    (
        string               id,
        string               label,
        bool                 selected,
        ImGuiSelectableFlags flags = ImGuiSelectableFlags.None
    )
        => CheckedSelectable(id, label, selected, flags, false);

    public static bool CheckedSelectable
    (
        string               id,
        string               label,
        bool                 selected,
        ImGuiSelectableFlags flags,
        bool                 rounded
    )
    {
        var checkTexture = OmenTools.DService.Instance().Texture
            .GetFromGame("ui/uld/ReadyCheck_hr1.tex").GetWrapOrDefault();
        var iconSize = ImGui.GetTextLineHeight();
        var style = ImGui.GetStyle();
        var width = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
        var stacked = width < iconSize + style.ItemInnerSpacing.X + style.FramePadding.X * 2f + ImGui.GetFontSize() * 2f;
        var textWidth = MathF.Max(1f, width - style.FramePadding.X * 2f - (stacked ? 0f : iconSize + style.ItemInnerSpacing.X));
        var textSize = OmniTextMeasurements.Measure(label);
        var wrapWidth = textSize.X > textWidth ? textWidth : 0f;
        if (wrapWidth > 0f)
            textSize = OmniTextMeasurements.Measure(label, false, wrapWidth);
        var height = stacked ? iconSize + style.ItemInnerSpacing.Y + textSize.Y : MathF.Max(iconSize, textSize.Y);
        bool clicked;
        using (ControlScope.PushColor(ImGuiCol.Text, Vector4.Zero))
        {
            var size = new Vector2(width, height);
            clicked = rounded ? RoundedSelectable(id, selected, flags, size) : ImGui.Selectable(id, selected, flags, size);
        }
        var position = ImGui.GetItemRectMin() + new Vector2(style.FramePadding.X,
            stacked ? 0f : MathF.Max(0f, (ImGui.GetItemRectSize().Y - iconSize) * 0.5f));
        var drawList = ImGui.GetWindowDrawList();
        if (selected && checkTexture is not null)
        {
            drawList.AddImage(checkTexture.Handle, position, position + new Vector2(iconSize),
                Vector2.Zero, new Vector2(0.5f, 1f));
        }
        var textPosition = ImGui.GetItemRectMin() + new Vector2(style.FramePadding.X + (stacked ? 0f : iconSize + style.ItemInnerSpacing.X),
            stacked ? iconSize + style.ItemInnerSpacing.Y : MathF.Max(0f, (height - textSize.Y) * 0.5f));
        drawList.AddText(ImGui.GetFont(), ImGui.GetFontSize(), textPosition,
            OmniTheme.Color(OmniTheme.Tokens.Text), label, wrapWidth);
        return clicked;
    }

    public static bool NavButton
    (
        string label,
        bool   active,
        float  minimumWidth = 0f
    )
    {
        var size = NavButtonSize(label);
        size.X = MathF.Max(size.X, minimumWidth);
        return NavButton(label, active, size);
    }

    public static bool NavButton
    (
        string  label,
        bool    active,
        Vector2 size,
        bool    alignLeft = false
    )
    {
        var tokens = OmniTheme.Tokens;
        return DrawOutlinedButton(label, size, active ? tokens.Accent : tokens.Surface,
            selected: active, navigation: true, alignLeft: alignLeft);
    }

    public static Vector2 NavButtonSize(string label) =>
        new(
            MathF.Ceiling(MathF.Max(
                OmniTheme.NavButtonSize().X,
                OmniTextMeasurements.Measure(DisplayLabel(label)).X + MathF.Max(OmniTheme.Scale(24f), ImGui.GetStyle().FramePadding.X * 2f))),
            MathF.Ceiling(MathF.Max(
                OmniTheme.NavButtonSize().Y,
                ImGui.GetTextLineHeightWithSpacing() + OmniTheme.Scale(8f))));

    public static bool SmallButton
    (
        string label,
        bool   active
    ) =>
        SmallButton(label, active, CompactButtonSize(label));

    public static bool SmallButton
    (
        string  label,
        bool    active,
        Vector2 size
    )
    {
        var tokens = OmniTheme.Tokens;
        return DrawOutlinedButton(label, size, active ? tokens.Accent : tokens.Surface, selected: active);
    }

    public static bool SmallButton
    (
        string  label,
        bool    active,
        Vector2 size,
        Vector4 textColor
    )
    {
        var tokens = OmniTheme.Tokens;
        return DrawOutlinedButton(label, size, active ? tokens.Accent : tokens.Surface, textColor, active);
    }

    public static bool IconButton
    (
        string          id,
        FontAwesomeIcon icon,
        bool            active,
        string          tooltip
    )
        => IconButton(id, icon, active, new Vector2(OmniTheme.CheckboxSize()), tooltip);

    public static bool IconButton
    (
        string          id,
        FontAwesomeIcon icon,
        bool            active,
        Vector2         size,
        string          tooltip,
        bool            iconVisible = true,
        bool            favoriteStyle = false
    )
    {
        WrapControl(size.X);
        var tokens = OmniTheme.Tokens;
        var isFavorite = icon == FontAwesomeIcon.Heart;
        var useFavoriteStyle = isFavorite || favoriteStyle;
        var pos = ImGui.GetCursorScreenPos();
        var radius = useFavoriteStyle ? OmniTheme.CheckboxRounding() : OmniTheme.Scale(tokens.ButtonRadius);
        var drawList = ImGui.GetWindowDrawList();
        var iconColor = isFavorite
            ? active ? OmniTheme.Favorite : Vector4.One
            : Vector4.One;
        if (OmniTheme.UsesMaterial)
        {
            using var glassColors = ControlScope.PushColor(ImGuiCol.Text, Vector4.Zero)
                .Push(ImGuiCol.Button, Vector4.Zero)
                .Push(ImGuiCol.ButtonHovered, Vector4.Zero)
                .Push(ImGuiCol.ButtonActive, Vector4.Zero)
                .Push(ImGuiCol.Border, Vector4.Zero);
            var clickedGlass = ImGui.Button(id, size);
            var glassPos = pos + new Vector2(0f, GlassMotion.ButtonOffset());
            DrawMaterialControl(drawList, glassPos, size, GlassMotion.ButtonFill(active ? tokens.Accent : tokens.Surface),
                radius, GlassMotion.CurrentItemID, active);
            if (iconVisible)
            {
                DrawScaledIcon(drawList, GetIconText(icon), pos + size * 0.5f,
                    isFavorite && active ? OmniTheme.Favorite : tokens.Text);
            }
            HelpTooltip(tooltip);
            return clickedGlass;
        }
        DrawControlShadow(drawList, pos, size, radius);
        using var textColor = ControlScope.PushColor(ImGuiCol.Text, Vector4.Zero);
        using var colors = ControlScope.PushColor(ImGuiCol.Button, active && !useFavoriteStyle ? tokens.Accent : tokens.Surface)
            .Push(ImGuiCol.ButtonHovered, OmniTheme.UsesDarkPalette ? OmniTheme.HoverBackground : tokens.Accent with
            {
                W = BUTTON_HOVER_ALPHA
            })
            .Push(ImGuiCol.ButtonActive, OmniTheme.UsesDarkPalette ? OmniTheme.ActiveBackground : tokens.Accent with
            {
                W = BUTTON_ACTIVE_ALPHA
            })
            .Push(ImGuiCol.Border, tokens.Border);
        using var border = ControlScope.PushStyle(ImGuiStyleVar.FrameBorderSize, 0f)
            .Push(ImGuiStyleVar.FrameRounding, radius);
        bool clicked;
        if (!IconButtonIDs.TryGetValue((id, icon), out var buttonID))
        {
            if (IconButtonIDs.Count >= 512)
                IconButtonIDs.Clear();
            buttonID = $"{id}_{icon}";
            IconButtonIDs.Add((id, icon), buttonID);
        }
        using (ControlScope.PushID(buttonID))
            clicked = ImGui.Button(string.Empty, size);

        DrawControlFrame(
            drawList,
            pos,
            size,
            radius,
            useFavoriteStyle ? OmniTheme.CheckboxBorderThickness(active) : OmniTheme.BorderThickness());
        DrawControlHighlight(drawList, pos, size, radius);
        if (iconVisible)
        {
            var iconText = GetIconText(icon);
            var glyphScale = ICON_GLYPH_SCALE;
            if (favoriteStyle && !isFavorite)
            {
                var iconSize = GetScaledIconSize(iconText, 1f);
                var favoriteSize = GetScaledIconSize(GetIconText(FontAwesomeIcon.Heart), 1f);
                glyphScale *= MathF.Min(
                    favoriteSize.X / MathF.Max(1f, iconSize.X),
                    favoriteSize.Y / MathF.Max(1f, iconSize.Y));
            }

            DrawScaledIcon(
                drawList,
                iconText,
                pos + size * 0.5f,
                iconColor,
                horizontalOffset: favoriteStyle && !isFavorite ? 1f : 0f,
                glyphScale: glyphScale);
        }

        HelpTooltip(tooltip);
        if (clicked && isFavorite && !active)
        {
            FavoriteBurst(pos + new Vector2(size.X * 0.5f, 0f));
        }

        DrawFavoriteEffects();

        return clicked;
    }

    public static bool CloseButton
    (
        string  id,
        Vector2 size
    )
    {
        var position = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton(id, size);
        DrawIconGlyph(
            FontAwesomeIcon.Times,
            position + size * 0.5f,
            MathF.Min(size.X, size.Y) * TITLE_GLYPH_SCALE);
        HelpTooltip(OmniLoc.Get("Common.Close"));
        return ImGui.IsItemClicked();
    }

    public static bool TitleTriangleButton
    (
        bool   collapsed,
        string id
    )
    {
        var size = OmniTheme.TitleIconSize();
        var position = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton(id, size);
        DrawIconGlyph(
            collapsed ? FontAwesomeIcon.CaretRight : FontAwesomeIcon.CaretDown,
            position + size * 0.5f,
            MathF.Min(size.X, size.Y) * TITLE_GLYPH_SCALE);
        HelpTooltip(OmniLoc.Get("Tooltip.ToggleCollapse"));
        return ImGui.IsItemClicked();
    }

    public static Vector2 FavoriteButtonSize() => new(OmniTheme.CheckboxSize());

    public static bool FavoriteButton
    (
        string id,
        bool   favorite,
        string tooltip
    ) =>
        IconButton(id, FontAwesomeIcon.Heart, favorite, FavoriteButtonSize(), tooltip);

    public static void FavoriteBurst(Vector2 origin)
    {
        var startedAt = ImGui.GetTime();
        for (var index = 0; index < 20; index++)
        {
            FavoriteParticles.Add(new(
                origin + OmniTheme.Scale(new Vector2((Random.Shared.NextSingle() - 0.5f) * 8f, -2f)),
                OmniTheme.Scale(new Vector2(
                    (Random.Shared.NextSingle() - 0.5f) * 130f,
                    -90f - Random.Shared.NextSingle() * 95f)),
                0.52f + Random.Shared.NextSingle() * 0.48f,
                1.10f + Random.Shared.NextSingle() * 0.45f,
                startedAt));
        }
    }

    public static void DrawFavoriteEffects()
    {
        if (FavoriteParticles.Count == 0)
        {
            return;
        }

        var now = ImGui.GetTime();
        if (FavoriteEffectsDrawnAt == now)
        {
            return;
        }

        FavoriteEffectsDrawnAt = now;
        var icon = GetIconText(FontAwesomeIcon.Heart);
        var drawList = ImGui.GetForegroundDrawList();
        for (var index = FavoriteParticles.Count - 1; index >= 0; index--)
        {
            var particle = FavoriteParticles[index];
            var elapsed = (float)(now - particle.StartedAt);
            if (elapsed >= particle.Lifetime)
            {
                FavoriteParticles.RemoveAt(index);
                continue;
            }

            var progress = elapsed / particle.Lifetime;
            var scale = particle.Scale * (1f - progress * 0.18f);
            var iconSize = GetScaledIconSize(icon) * scale;
            var position = particle.Origin + particle.Velocity * elapsed +
                           new Vector2(0f, OmniTheme.Scale(260f) * elapsed * elapsed * 0.5f);
            var fontSize = ImGui.GetFontSize() * ICON_GLYPH_SCALE * scale;
            using (ImRaii.PushFont(UiBuilder.IconFont))
                drawList.AddText(
                    ImGui.GetFont(),
                    fontSize,
                    position - iconSize * 0.5f,
                    OmniTheme.Color(OmniTheme.Favorite with
                    {
                        W = 1f - progress
                    }),
                    icon);
        }
    }

    public static bool Checkbox
    (
        string   label,
        ref bool value
    ) =>
        Checkbox(label, ref value, OmniTheme.CheckboxSize());

    public static bool Checkbox
    (
        string   label,
        ref bool value,
        float    controlSize
    )
    {
        WrapControl(MeasureCheckbox(label, controlSize).X);
        var text = DisplayLabel(label);
        if (text.Length > 0 && MeasureCheckbox(label, controlSize).X > GetControlAvailableWidth() + 1f)
        {
            using var group = ImRaii.Group();
            ImGuiP.PushOverrideID(ImGui.GetID(label));
            var wrappedChanged = Checkbox(string.Empty, ref value, controlSize);
            ImGui.PopID();
            SameLineOrWrap(ImGui.GetTextLineHeight(), ImGui.GetStyle().ItemInnerSpacing.X);
            using (ImRaii.TextWrapPos(0f))
                ImGui.TextUnformatted(text);
            if (ImGui.IsItemClicked())
            {
                value          = !value;
                wrappedChanged = true;
            }
            return wrappedChanged;
        }
        var tokens = OmniTheme.Tokens;
        var pos = ImGui.GetCursorScreenPos();
        var size = new Vector2(MathF.Max(ImGui.GetTextLineHeight(), controlSize));
        var radius = OmniTheme.CheckboxRounding();
        if (OmniTheme.UsesMaterial)
        {
            var id = ImGui.GetID(label);
            var hovered = ImGui.IsWindowHovered() && ImGui.IsMouseHoveringRect(pos, pos + size, true);
            DrawMaterialControl(ImGui.GetWindowDrawList(), pos, size,
                GlassMotion.ControlFill(id, value ? tokens.Accent : tokens.Surface, hovered, GlassMotion.ActiveItemID == id),
                OmniTheme.IsGlass ? radius : OmniTheme.Scale(tokens.ButtonRadius), id, value);
        }
        else
        {
            DrawControlShadow(ImGui.GetWindowDrawList(), pos, size, radius);
        }
        using var styles = ControlScope.PushStyle(ImGuiStyleVar.FrameRounding, radius)
            .Push(ImGuiStyleVar.FrameBorderSize, 0f)
            .Push(
                ImGuiStyleVar.FramePadding,
                new Vector2(ImGui.GetStyle().FramePadding.X, MathF.Max(0f, (size.Y - ImGui.GetTextLineHeight()) * 0.5f)));
        using var colors = ControlScope.PushColor(ImGuiCol.Text, tokens.Text)
            .Push(ImGuiCol.FrameBg, OmniTheme.UsesMaterial ? Vector4.Zero : tokens.Border with
            {
                W = 0.06f
            })
            .Push(ImGuiCol.FrameBgHovered, OmniTheme.UsesMaterial ? Vector4.Zero : tokens.Border with
            {
                W = 0.12f
            })
            .Push(ImGuiCol.FrameBgActive, OmniTheme.UsesMaterial ? Vector4.Zero : tokens.Border with
            {
                W = 0.16f
            })
            .Push(ImGuiCol.CheckMark, tokens.Text);
        var changed = ImGui.Checkbox(label, ref value);
        if (!OmniTheme.UsesMaterial)
        {
            DrawControlHighlight(ImGui.GetWindowDrawList(), pos, size, radius);
            DrawControlFrame(
                ImGui.GetWindowDrawList(),
                pos,
                size,
                radius,
                OmniTheme.CheckboxBorderThickness(value));
        }
        return changed;
    }

    public static bool RadioButton
    (
        string label,
        bool   active
    )
    {
        WrapControl(MeasureCheckbox(label).X);
        var text = DisplayLabel(label);
        if (text.Length > 0 && MeasureCheckbox(label).X > GetControlAvailableWidth() + 1f)
        {
            using var group = ImRaii.Group();
            ImGuiP.PushOverrideID(ImGui.GetID(label));
            var wrappedClicked = RadioButton(string.Empty, active);
            ImGui.PopID();
            SameLineOrWrap(ImGui.GetTextLineHeight(), ImGui.GetStyle().ItemInnerSpacing.X);
            using (ImRaii.TextWrapPos(0f))
                ImGui.TextUnformatted(text);
            return wrappedClicked || ImGui.IsItemClicked();
        }
        var tokens = OmniTheme.Tokens;
        var pos = ImGui.GetCursorScreenPos();
        var size = new Vector2(MathF.Max(ImGui.GetTextLineHeight(), OmniTheme.CheckboxSize()));
        var radius = size.X * 0.5f;
        var drawList = ImGui.GetWindowDrawList();
        if (OmniTheme.UsesMaterial)
        {
            var id = ImGui.GetID(label);
            var hovered = ImGui.IsWindowHovered() && ImGui.IsMouseHoveringRect(pos, pos + size, true);
            DrawMaterialControl(drawList, pos, size,
                GlassMotion.ControlFill(id, active ? tokens.Accent : tokens.Surface, hovered, GlassMotion.ActiveItemID == id),
                radius, id, active);
        }
        else
        {
            DrawControlShadow(drawList, pos, size, radius);
        }

        using var styles = ControlScope.PushStyle(ImGuiStyleVar.FrameBorderSize, 0f)
            .Push(ImGuiStyleVar.FramePadding,
                new Vector2(ImGui.GetStyle().FramePadding.X, MathF.Max(0f, (size.Y - ImGui.GetTextLineHeight()) * 0.5f)));
        using var colors = ControlScope.PushColor(ImGuiCol.Text, tokens.Text)
            .Push(ImGuiCol.FrameBg, OmniTheme.UsesMaterial ? Vector4.Zero : tokens.Border with
            {
                W = 0.06f
            })
            .Push(ImGuiCol.FrameBgHovered, OmniTheme.UsesMaterial ? Vector4.Zero : tokens.Border with
            {
                W = 0.12f
            })
            .Push(ImGuiCol.FrameBgActive, OmniTheme.UsesMaterial ? Vector4.Zero : tokens.Border with
            {
                W = 0.16f
            })
            .Push(ImGuiCol.CheckMark, tokens.Text);
        var clicked = ImGui.RadioButton(label, active);
        if (!OmniTheme.UsesMaterial)
        {
            DrawControlHighlight(drawList, pos, size, radius);
            DrawControlFrame(drawList, pos, size, radius, OmniTheme.CheckboxBorderThickness(active));
        }
        return clicked;
    }

    public static bool ColorEdit
    (
        string      id,
        ref Vector3 color
    )
        => ColorEdit(id, ref color, ImGuiColorEditFlags.None);

    public static bool ColorEdit
    (
        string              id,
        ref Vector3         color,
        ImGuiColorEditFlags displayFlags
    )
    {
        var width = OmniTheme.CheckboxSize();
        id = DrawLeadingControlLabel(id, ref width);
        ImGui.SetNextItemWidth(width);
        return ImGui.ColorEdit3(
            id,
            ref color,
            ImGuiColorEditFlags.NoInputs |
            ImGuiColorEditFlags.PickerHueBar |
            displayFlags);
    }

    public static bool ColorEdit
    (
        string      id,
        ref Vector4 color
    )
    {
        var width = OmniTheme.CheckboxSize();
        id = DrawLeadingControlLabel(id, ref width);
        ImGui.SetNextItemWidth(width);
        return ImGui.ColorEdit4(
            id,
            ref color,
            ImGuiColorEditFlags.NoInputs |
            ImGuiColorEditFlags.PickerHueBar |
            ImGuiColorEditFlags.AlphaBar |
            ImGuiColorEditFlags.AlphaPreviewHalf);
    }

    public static bool InputTextWithHint
    (
        string     id,
        string     hint,
        ref string value,
        int        maxLength
    ) =>
        InputTextWithHint(id, hint, ref value, maxLength, ImGui.CalcItemWidth());

    public static bool InputTextWithHint
    (
        string     id,
        string     hint,
        ref string value,
        int        maxLength,
        float      width
    )
    {
        var tokens = OmniTheme.Tokens;
        id = DrawLeadingControlLabel(id, ref width);
        var frame = BeginNativeControl(id, width, true);
        using var styles = ControlScope.PushStyle(ImGuiStyleVar.FrameRounding, frame.Radius)
            .Push(ImGuiStyleVar.FrameBorderSize, 0f)
            .Push(
                ImGuiStyleVar.FramePadding,
                new Vector2(ImGui.GetStyle().FramePadding.X, MathF.Max(0f, (frame.Size.Y - ImGui.GetTextLineHeight()) * 0.5f)));
        using var colors = ControlScope.PushColor(ImGuiCol.Text, tokens.Text)
            .Push(ImGuiCol.TextDisabled, tokens.Text with
            {
                W = 0.70f
            })
            .Push(ImGuiCol.FrameBg, Vector4.Zero)
            .Push(ImGuiCol.FrameBgHovered, Vector4.Zero)
            .Push(ImGuiCol.FrameBgActive, Vector4.Zero)
            .Push(ImGuiCol.Border, Vector4.Zero);
        var changed = ImGui.InputTextWithHint(id, hint, ref value, maxLength);
        EndNativeControl(frame);
        return changed;
    }

    public static bool InputText
    (
        string              id,
        ref string          value,
        int                 maxLength,
        ImGuiInputTextFlags flags = ImGuiInputTextFlags.None
    ) =>
        InputText(id, ref value, maxLength, ImGui.CalcItemWidth(), flags);

    public static bool InputText
    (
        string              id,
        ref string          value,
        int                 maxLength,
        float               width,
        ImGuiInputTextFlags flags = ImGuiInputTextFlags.None
    )
    {
        var tokens = OmniTheme.Tokens;
        id = DrawLeadingControlLabel(id, ref width);
        var frame = BeginNativeControl(id, width, true);
        using var styles = ControlScope.PushStyle(ImGuiStyleVar.FrameRounding, frame.Radius)
            .Push(ImGuiStyleVar.FrameBorderSize, 0f)
            .Push(
                ImGuiStyleVar.FramePadding,
                new Vector2(ImGui.GetStyle().FramePadding.X, MathF.Max(0f, (frame.Size.Y - ImGui.GetTextLineHeight()) * 0.5f)));
        using var colors = ControlScope.PushColor(ImGuiCol.Text, tokens.Text)
            .Push(ImGuiCol.FrameBg, Vector4.Zero)
            .Push(ImGuiCol.FrameBgHovered, Vector4.Zero)
            .Push(ImGuiCol.FrameBgActive, Vector4.Zero)
            .Push(ImGuiCol.Border, Vector4.Zero);
        var changed = ImGui.InputText(id, ref value, maxLength, flags);
        EndNativeControl(frame);
        return changed;
    }

    public static bool InputTextMultiline
    (
        string              id,
        ref string          value,
        int                 maxLength,
        Vector2             size,
        ImGuiInputTextFlags flags = ImGuiInputTextFlags.None
    )
    {
        var tokens = OmniTheme.Tokens;
        var width = size.X;
        id     = DrawLeadingControlLabel(id, ref width);
        size.X = width;
        var frame = BeginNativeControl(id, size, true);
        using var styles = ControlScope.PushStyle(ImGuiStyleVar.FrameRounding, frame.Radius)
            .Push(ImGuiStyleVar.FrameBorderSize, 0f);
        using var colors = ControlScope.PushColor(ImGuiCol.Text, tokens.Text)
            .Push(ImGuiCol.FrameBg, Vector4.Zero)
            .Push(ImGuiCol.FrameBgHovered, Vector4.Zero)
            .Push(ImGuiCol.FrameBgActive, Vector4.Zero)
            .Push(ImGuiCol.Border, Vector4.Zero);
        var changed = ImGui.InputTextMultiline(id, ref value, maxLength, frame.Size, flags);
        EndNativeControl(frame);
        return changed;
    }

    public static bool InputInt
    (
        string  id,
        ref int value,
        int     step = 0,
        int     stepFast = 0
    ) =>
        InputInt(id, ref value, ImGui.CalcItemWidth(), step, stepFast);

    public static bool InputInt
    (
        string  id,
        ref int value,
        float   width,
        int     step = 0,
        int     stepFast = 0,
        bool    groupThousands = false
    ) =>
        InputInt(id, ref value, width, false, step, stepFast, groupThousands);

    public static bool InputInt
    (
        string  id,
        ref int value,
        float   width,
        bool    centerText,
        int     step = 0,
        int     stepFast = 0,
        bool    groupThousands = false
    )
    {
        var tokens = OmniTheme.Tokens;
        width = MathF.Max(width, MeasureInput(value.ToString(groupThousands ? "N0" : "0", CultureInfo.InvariantCulture), step: step).X);
        id    = DrawLeadingControlLabel(id, ref width);
        var frame = BeginNativeControl(id, width, true);
        var drawFormattedText = (groupThousands || centerText) && step == 0 && GlassMotion.ActiveItemID != frame.ID;
        using var styles = ControlScope.PushStyle(ImGuiStyleVar.FrameRounding, frame.Radius)
            .Push(ImGuiStyleVar.FrameBorderSize, 0f)
            .Push(
                ImGuiStyleVar.FramePadding,
                new Vector2(ImGui.GetStyle().FramePadding.X, MathF.Max(0f, (frame.Size.Y - ImGui.GetTextLineHeight()) * 0.5f)));
        using var colors = ControlScope.PushColor(ImGuiCol.Text, drawFormattedText ? Vector4.Zero : tokens.Text)
            .Push(ImGuiCol.FrameBg, Vector4.Zero)
            .Push(ImGuiCol.FrameBgHovered, Vector4.Zero)
            .Push(ImGuiCol.FrameBgActive, Vector4.Zero)
            .Push(ImGuiCol.Border, Vector4.Zero);
        var changed = ImGui.InputInt(id, ref value, step, stepFast);
        if (drawFormattedText)
        {
            var displayText = value.ToString(groupThousands ? "N0" : "0", CultureInfo.InvariantCulture);
            var drawList = frame.DrawList;
            var inset = MathF.Max(1f, OmniTheme.BorderThickness());
            drawList.PushClipRect(frame.Pos + new Vector2(inset), frame.Pos + frame.Size - new Vector2(inset), true);
            drawList.AddText(
                frame.Pos + new Vector2(
                    centerText
                        ? MathF.Max(ImGui.GetStyle().FramePadding.X,
                            (frame.Size.X - ImGui.CalcTextSize(displayText).X) * 0.5f)
                        : ImGui.GetStyle().FramePadding.X,
                    MathF.Max(0f, (frame.Size.Y - ImGui.GetTextLineHeight()) * 0.5f)),
                OmniTheme.Color(tokens.Text),
                displayText);
            drawList.PopClipRect();
        }

        EndNativeControl(frame);
        return changed;
    }

    public static bool InputFloat
    (
        string    id,
        ref float value,
        float     step = 0f,
        float     stepFast = 0f,
        string    format = "%.3f"
    ) =>
        InputFloat(id, ref value, ImGui.CalcItemWidth(), step, stepFast, format);

    public static bool InputFloat
    (
        string    id,
        ref float value,
        float     width,
        float     step = 0f,
        float     stepFast = 0f,
        string    format = "%.3f"
    )
    {
        var tokens = OmniTheme.Tokens;
        width = MathF.Max(width, MeasureFloatInput(value, format, stepped: step != 0f).X);
        id    = DrawLeadingControlLabel(id, ref width);
        var frame = BeginNativeControl(id, width, true);
        using var styles = ControlScope.PushStyle(ImGuiStyleVar.FrameRounding, frame.Radius)
            .Push(ImGuiStyleVar.FrameBorderSize, 0f)
            .Push(
                ImGuiStyleVar.FramePadding,
                new Vector2(ImGui.GetStyle().FramePadding.X, MathF.Max(0f, (frame.Size.Y - ImGui.GetTextLineHeight()) * 0.5f)));
        using var colors = ControlScope.PushColor(ImGuiCol.Text, tokens.Text)
            .Push(ImGuiCol.FrameBg, Vector4.Zero)
            .Push(ImGuiCol.FrameBgHovered, Vector4.Zero)
            .Push(ImGuiCol.FrameBgActive, Vector4.Zero)
            .Push(ImGuiCol.Border, Vector4.Zero);
        var changed = ImGui.InputFloat(id, ref value, step, stepFast, format);
        EndNativeControl(frame);
        return changed;
    }

    public static bool SteppedInputInt
    (
        string  id,
        ref int value,
        float   inputWidth,
        int     minimum = 0,
        int     maximum = int.MaxValue,
        int     step = 1,
        int     stepFast = 0,
        bool    groupThousands = false
    )
    {
        var changed = InputInt(id, ref value, inputWidth, groupThousands: groupThousands);
        if (changed)
        {
            value = Math.Clamp(value, minimum, maximum);
        }

        changed |= ImGui.IsItemDeactivatedAfterEdit();
        var buttonSize = new Vector2(MathF.Max(OmniTheme.SmallButtonSize().Y, ImGui.GetFrameHeight()));
        var spacing = OmniTheme.Scale(6f);
        SameLineOrWrap(buttonSize.X, spacing);
        var amount = ImGui.GetIO().KeyCtrl && stepFast > 0 ? stepFast : Math.Max(1, step);
        if (StepButton($"{id}Decrease", false, buttonSize))
        {
            value   = (int)Math.Clamp((long)value - amount, minimum, maximum);
            changed = true;
        }

        SameLineOrWrap(buttonSize.X, spacing);
        if (StepButton($"{id}Increase", true, buttonSize))
        {
            value   = (int)Math.Clamp((long)value + amount, minimum, maximum);
            changed = true;
        }

        return changed;
    }

    public static bool InputIntRange
    (
        string  id,
        ref int minimum,
        ref int maximum,
        int     lowerBound,
        int     upperBound
    )
    {
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var separatorWidth = OmniTheme.Scale(24f);
        var inputWidth = MathF.Max(
            MathF.Max(
                MeasureInput(lowerBound.ToString(CultureInfo.InvariantCulture), OmniTheme.Scale(64f)).X,
                MeasureInput(upperBound.ToString(CultureInfo.InvariantCulture), OmniTheme.Scale(64f)).X),
            MathF.Floor((ImGui.GetContentRegionAvail().X - separatorWidth - spacing * 2f) * 0.5f));
        InputInt($"{id}Min", ref minimum, inputWidth);
        var changed = ImGui.IsItemDeactivatedAfterEdit();
        SameLineOrWrap(separatorWidth, spacing);
        var separatorPosition = ImGui.GetCursorScreenPos();
        var separatorSize = new Vector2(separatorWidth, MathF.Max(OmniTheme.SmallButtonSize().Y, ImGui.GetFrameHeight()));
        ImGui.InvisibleButton($"{id}Separator", separatorSize);
        ImGui.GetWindowDrawList().AddLine(
            separatorPosition + new Vector2(OmniTheme.Scale(5f), separatorSize.Y * 0.5f),
            separatorPosition + new Vector2(separatorSize.X - OmniTheme.Scale(5f), separatorSize.Y * 0.5f),
            OmniTheme.Color(OmniTheme.Tokens.Text),
            OmniTheme.BorderThickness());
        SameLineOrWrap(MeasureInput(maximum.ToString(CultureInfo.InvariantCulture), inputWidth).X, spacing);
        InputInt($"{id}Max", ref maximum, inputWidth);
        changed |= ImGui.IsItemDeactivatedAfterEdit();
        if (!changed)
        {
            return false;
        }

        minimum = Math.Clamp(minimum, lowerBound, upperBound);
        maximum = Math.Clamp(maximum, lowerBound, upperBound);
        if (minimum > maximum)
        {
            (minimum, maximum) = (maximum, minimum);
        }

        return true;
    }

    public static bool SliderFloat
    (
        string    id,
        ref float value,
        float     min,
        float     max,
        string    format,
        float     width
    )
    {
        var tokens = OmniTheme.Tokens;
        width = MathF.Max(width, MeasureFloatInput(value, format).X);
        id    = DrawLeadingControlLabel(id, ref width);
        var frame = BeginNativeControl(id, width, false);
        using var styles = ControlScope.PushStyle(ImGuiStyleVar.FrameRounding, frame.Radius)
            .Push(ImGuiStyleVar.GrabRounding, frame.Radius)
            .Push(ImGuiStyleVar.FrameBorderSize, 0f)
            .Push(
                ImGuiStyleVar.FramePadding,
                new Vector2(ImGui.GetStyle().FramePadding.X, MathF.Max(0f, (frame.Size.Y - ImGui.GetTextLineHeight()) * 0.5f)));
        using var colors = ControlScope.PushColor(ImGuiCol.FrameBg, OmniTheme.UsesMaterial ? Vector4.Zero : Vector4.One with
        {
            W = SLIDER_BG_ALPHA
        })
            .Push(ImGuiCol.FrameBgHovered, OmniTheme.UsesMaterial ? Vector4.Zero : Vector4.One with
            {
                W = SLIDER_HOVER_ALPHA
            })
            .Push(ImGuiCol.FrameBgActive, OmniTheme.UsesMaterial ? Vector4.Zero : Vector4.One with
            {
                W = SLIDER_ACTIVE_ALPHA
            })
            .Push(ImGuiCol.SliderGrab, OmniTheme.ControlAccent)
            .Push(ImGuiCol.SliderGrabActive, OmniTheme.UsesMaterial ? OmniTheme.ControlAccent : tokens.Secondary)
            .Push(ImGuiCol.Text, tokens.Text);
        var changed = ImGui.SliderFloat(id, ref value, min, max, format);
        EndNativeControl(frame);
        return changed;
    }

    public static bool SliderInt
    (
        string  id,
        ref int value,
        int     min,
        int     max,
        string  format,
        float   width
    )
    {
        var tokens = OmniTheme.Tokens;
        width = MathF.Max(width, MeasureIntInput(value, format).X);
        id    = DrawLeadingControlLabel(id, ref width);
        var frame = BeginNativeControl(id, width, false);
        using var styles = ControlScope.PushStyle(ImGuiStyleVar.FrameRounding, frame.Radius)
            .Push(ImGuiStyleVar.GrabRounding, frame.Radius)
            .Push(ImGuiStyleVar.FrameBorderSize, 0f)
            .Push(
                ImGuiStyleVar.FramePadding,
                new Vector2(ImGui.GetStyle().FramePadding.X, MathF.Max(0f, (frame.Size.Y - ImGui.GetTextLineHeight()) * 0.5f)));
        using var colors = ControlScope.PushColor(ImGuiCol.FrameBg, OmniTheme.UsesMaterial ? Vector4.Zero : Vector4.One with
        {
            W = SLIDER_BG_ALPHA
        })
            .Push(ImGuiCol.FrameBgHovered, OmniTheme.UsesMaterial ? Vector4.Zero : Vector4.One with
            {
                W = SLIDER_HOVER_ALPHA
            })
            .Push(ImGuiCol.FrameBgActive, OmniTheme.UsesMaterial ? Vector4.Zero : Vector4.One with
            {
                W = SLIDER_ACTIVE_ALPHA
            })
            .Push(ImGuiCol.SliderGrab, OmniTheme.ControlAccent)
            .Push(ImGuiCol.SliderGrabActive, OmniTheme.UsesMaterial ? OmniTheme.ControlAccent : tokens.Secondary)
            .Push(ImGuiCol.Text, tokens.Text);
        var changed = ImGui.SliderInt(id, ref value, min, max, format);
        EndNativeControl(frame);
        return changed;
    }

    public static bool DragFloat
    (
        string           id,
        ref float        value,
        float            speed,
        float            min,
        float            max,
        string           format,
        float            width,
        ImGuiSliderFlags flags = ImGuiSliderFlags.None
    )
    {
        var tokens = OmniTheme.Tokens;
        width = MathF.Max(width, MeasureFloatInput(value, format).X);
        id    = DrawLeadingControlLabel(id, ref width);
        var frame = BeginNativeControl(id, width, false);
        using var styles = ControlScope.PushStyle(ImGuiStyleVar.FrameRounding, frame.Radius)
            .Push(ImGuiStyleVar.FrameBorderSize, 0f)
            .Push(
                ImGuiStyleVar.FramePadding,
                new Vector2(ImGui.GetStyle().FramePadding.X, MathF.Max(0f, (frame.Size.Y - ImGui.GetTextLineHeight()) * 0.5f)));
        using var colors = ControlScope.PushColor(ImGuiCol.FrameBg, OmniTheme.UsesMaterial ? Vector4.Zero : Vector4.One with
        {
            W = SLIDER_BG_ALPHA
        })
            .Push(ImGuiCol.FrameBgHovered, OmniTheme.UsesMaterial ? Vector4.Zero : Vector4.One with
            {
                W = SLIDER_HOVER_ALPHA
            })
            .Push(ImGuiCol.FrameBgActive, OmniTheme.UsesMaterial ? Vector4.Zero : Vector4.One with
            {
                W = SLIDER_ACTIVE_ALPHA
            })
            .Push(ImGuiCol.Text, tokens.Text);
        var changed = ImGui.DragFloat(id, ref value, speed, min, max, format, flags);
        EndNativeControl(frame);
        return changed;
    }

    public static bool DragFloat2
    (
        string      id,
        ref Vector2 value,
        float       speed,
        float       min,
        float       max,
        string      format,
        float       width
    )
    {
        var tokens = OmniTheme.Tokens;
        width = MathF.Max(width, MeasureFloatInput(value.X, format).X +
            MeasureFloatInput(value.Y, format).X + ImGui.GetStyle().ItemInnerSpacing.X);
        id    = DrawLeadingControlLabel(id, ref width);
        var frame = BeginNativeControl(id, width, false);
        using var styles = ControlScope.PushStyle(ImGuiStyleVar.FrameRounding, frame.Radius)
            .Push(ImGuiStyleVar.FrameBorderSize, 0f)
            .Push(
                ImGuiStyleVar.FramePadding,
                new Vector2(ImGui.GetStyle().FramePadding.X, MathF.Max(0f, (frame.Size.Y - ImGui.GetTextLineHeight()) * 0.5f)));
        using var colors = ControlScope.PushColor(ImGuiCol.FrameBg, OmniTheme.UsesMaterial ? Vector4.Zero : Vector4.One with
        {
            W = SLIDER_BG_ALPHA
        })
            .Push(ImGuiCol.FrameBgHovered, OmniTheme.UsesMaterial ? Vector4.Zero : Vector4.One with
            {
                W = SLIDER_HOVER_ALPHA
            })
            .Push(ImGuiCol.FrameBgActive, OmniTheme.UsesMaterial ? Vector4.Zero : Vector4.One with
            {
                W = SLIDER_ACTIVE_ALPHA
            })
            .Push(ImGuiCol.Text, tokens.Text);
        var changed = ImGui.DragFloat2(id, ref value, speed, min, max, format);
        EndNativeControl(frame);
        return changed;
    }

    public static bool BeginCombo
    (
        string          id,
        string          preview,
        float           width,
        ImGuiComboFlags flags = ImGuiComboFlags.None
    ) =>
        Combo(id, preview, width, flags).Success;

    public static unsafe ImRaii.ComboDisposable Combo
    (
        string          id,
        string          preview,
        float           width,
        ImGuiComboFlags flags = ImGuiComboFlags.None
    )
    {
        const ImGuiComboFlags HEIGHT_MASK = ImGuiComboFlags.HeightSmall |
                                           ImGuiComboFlags.HeightRegular |
                                           ImGuiComboFlags.HeightLarge |
                                           ImGuiComboFlags.HeightLargest;
        flags &= ~HEIGHT_MASK;

        width = MathF.Max(width, MeasureCombo(preview).X);
        var tokens = OmniTheme.Tokens;
        id = DrawLeadingControlLabel(id, ref width);
        var frame = BeginNativeControl(id, width, true);
        var popupPadding = Vector2.Max(OmniTheme.Scale(tokens.WindowPadding),
            new Vector2(OmniTheme.BorderThickness()) + ImGui.GetStyle().ItemSpacing * 0.5f);
        using var styles = ControlScope.PushStyle(ImGuiStyleVar.FrameRounding, frame.Radius)
            .Push(ImGuiStyleVar.FrameBorderSize, 0f)
            .Push(ImGuiStyleVar.PopupRounding, frame.Radius)
            .Push(ImGuiStyleVar.PopupBorderSize, OmniTheme.BorderThickness())
            .Push(ImGuiStyleVar.WindowPadding,
                new Vector2(MathF.Ceiling(popupPadding.X), MathF.Ceiling(popupPadding.Y)))
            .Push(
                ImGuiStyleVar.FramePadding,
                new Vector2(ImGui.GetStyle().FramePadding.X, MathF.Max(0f, (frame.Size.Y - ImGui.GetTextLineHeight()) * 0.5f)));
        using var colors = ControlScope.PushColor(ImGuiCol.Text, tokens.Text)
            .Push(ImGuiCol.FrameBg, Vector4.Zero)
            .Push(ImGuiCol.FrameBgHovered, Vector4.Zero)
            .Push(ImGuiCol.FrameBgActive, Vector4.Zero)
            .Push(ImGuiCol.Button, Vector4.Zero)
            .Push(ImGuiCol.ButtonHovered, Vector4.Zero)
            .Push(ImGuiCol.ButtonActive, Vector4.Zero)
            .Push(ImGuiCol.PopupBg, Vector4.Lerp(tokens.Background, tokens.Surface, tokens.Surface.W) with { W = 1f })
            .Push(ImGuiCol.Border, tokens.Border)
            .Push(ImGuiCol.BorderShadow, Vector4.Zero);
        var maximumHeight = ImGui.GetTextLineHeightWithSpacing() * COMBO_VISIBLE_ITEMS - ImGui.GetStyle().ItemSpacing.Y +
                            MathF.Ceiling(popupPadding.Y) * 2f;
        var nextWindow = new ImGuiContextPtr(ImGui.GetCurrentContext()).NextWindowData;
        if ((nextWindow.Flags & ImGuiNextWindowDataFlags.HasSizeConstraint) != 0)
        {
            var constraints = nextWindow.SizeConstraintRect;
            constraints.Max.Y = MathF.Min(constraints.Max.Y, maximumHeight);
            constraints.Min.Y = MathF.Min(constraints.Min.Y, constraints.Max.Y);
            nextWindow.SizeConstraintRect = constraints;
        }
        else
            ImGui.SetNextWindowSizeConstraints(Vector2.Zero, new Vector2(float.MaxValue, maximumHeight));
        if ((nextWindow.Flags & ImGuiNextWindowDataFlags.HasSize) != 0 && nextWindow.SizeVal.Y > maximumHeight)
        {
            var size = nextWindow.SizeVal;
            size.Y = maximumHeight;
            nextWindow.SizeVal = size;
        }
        var combo = ImRaii.Combo(id, preview, flags);
        EndNativeControl(frame, combo.Success);
        return combo;
    }

    public static Vector2 CompactButtonSize
    (
        string label,
        float  minimumWidth = 64f,
        float  horizontalPadding = 16f
    ) =>
        new(
            MathF.Ceiling(MathF.Max(OmniTheme.Scale(minimumWidth), OmniTextMeasurements.Measure(DisplayLabel(label)).X +
                MathF.Max(OmniTheme.Scale(horizontalPadding), ImGui.GetStyle().FramePadding.X * 2f))),
            MathF.Ceiling(MathF.Max(OmniTheme.SmallButtonSize().Y, ImGui.GetFrameHeight())));

    public static bool StepButton
    (
        string  id,
        bool    plus,
        Vector2 size
    )
    {
        var clicked = SmallButton($"##{id}", false, size);
        var center = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * 0.5f;
        var half = OmniTheme.Scale(6.5f);
        var thickness = OmniTheme.Scale(2.4f);
        var color = OmniTheme.Color(OmniTheme.Tokens.Text);
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddLine(
            new Vector2(center.X - half, center.Y),
            new Vector2(center.X + half, center.Y),
            color,
            thickness);
        if (plus)
        {
            drawList.AddLine(
                new Vector2(center.X, center.Y - half),
                new Vector2(center.X, center.Y + half),
                color,
                thickness);
        }

        return clicked;
    }

    public static bool CollapsingHeader
    (
        string             label,
        ImGuiTreeNodeFlags flags = ImGuiTreeNodeFlags.None
    )
    {
        var tokens = OmniTheme.Tokens;
        var rightInset = OmniTheme.BorderThickness() + OmniTheme.Scale(MathF.Max(0f, tokens.ShadowOffset));
        var frame = BeginNativeControl(
            label,
            new Vector2(MathF.Max(1f, ImGui.GetContentRegionAvail().X - rightInset), ImGui.GetFrameHeight()),
            false);
        var hovered = ImGui.IsMouseHoveringRect(frame.Pos, frame.Pos + frame.Size, true);
        var fill = hovered && ImGui.IsMouseDown(ImGuiMouseButton.Left)
            ? tokens.Accent with
            {
                W = BUTTON_ACTIVE_ALPHA
            }
            : hovered
                ? tokens.Accent with
                {
                    W = BUTTON_HOVER_ALPHA
                }
                : tokens.Primary;
        if (!OmniTheme.UsesMaterial)
        {
            frame.DrawList.AddRectFilled(
                frame.Pos,
                frame.Pos + frame.Size,
                OmniTheme.Color(fill),
                frame.Radius,
                ImDrawFlags.RoundCornersAll);
        }
        using var styles = ControlScope.PushStyle(ImGuiStyleVar.FrameBorderSize, 0f)
            .Push(ImGuiStyleVar.FrameRounding, frame.Radius);
        using var colors = ControlScope.PushColor(ImGuiCol.Header, Vector4.Zero)
            .Push(ImGuiCol.HeaderHovered, Vector4.Zero)
            .Push(ImGuiCol.HeaderActive, Vector4.Zero);
        var open = ImGui.CollapsingHeader(label, flags | ImGuiTreeNodeFlags.SpanAvailWidth);
        EndNativeControl(frame);
        return open;
    }

    public static void SectionLabel(string label)
    {
        using var wrap = ImRaii.TextWrapPos(0f);
        ImGui.PushStyleColor(ImGuiCol.Text, OmniTheme.Tokens.Text);
        ImGui.TextUnformatted(label);
        ImGui.PopStyleColor();
    }

    public static void PreviewImageIcon(string url)
    {
        var lineTop = ImGui.GetItemRectMin().Y;
        var lineHeight = ImGui.GetItemRectSize().Y;
        ImGui.SameLine(0f, OmniTheme.Scale(5f));
        DrawInlineIcon(
            FontAwesomeIcon.Image,
            lineTop,
            lineHeight,
            OmniTheme.Tokens.Text with
            {
                W = 0.70f
            },
            OmniTheme.Scale(1.5f));
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            return;
        }

        using var tooltipScope = BeginHelpTooltip();
        if (!tooltipScope.IsVisible)
            return;
        if (!ImageHelper.Instance().TryGetImage(url, out var texture))
        {
            ImGui.TextDisabled($"{OmniLoc.Get("ItemSearch.Price.Loading")}...");
            return;
        }

        var availableSize = OmniWindowPlacement.GetWorkArea().Size - OmniTheme.Scale(new Vector2(48f));
        var scale = MathF.Min(
            1f,
            MathF.Min(
                MathF.Min(OmniTheme.Scale(720f), availableSize.X) / texture.Size.X,
                MathF.Min(OmniTheme.Scale(540f), availableSize.Y) / texture.Size.Y));
        ImGui.Image(texture.Handle, texture.Size * MathF.Max(0.01f, scale));
    }

    public static void DrawWindowBackground
    (
        Vector2 pos,
        Vector2 size,
        bool    collapsed
    ) => DrawWindowBackground(pos, size, collapsed, opaque: false);

    internal static void DrawWindowBackground
    (
        Vector2 pos,
        Vector2 size,
        bool    collapsed,
        bool    opaque
    )
    {
        if (size.X <= 1f || size.Y <= 1f)
        {
            return;
        }

        var tokens = OmniTheme.Tokens;
        var background = opaque ? tokens.Background with { W = 1f } : tokens.Background;
        var drawList = ImGui.GetWindowDrawList();
        if (OmniTheme.UsesMaterial)
        {
            var glassRadius = OmniTheme.Scale(tokens.BorderRadius);
            var outerGlow = OmniTheme.Scale(new Vector2(OmniTheme.IsGlass ? 8f : 18f));
            drawList.PushClipRect(pos - outerGlow, pos + size + outerGlow, false);
            if (opaque)
                drawList.AddRectFilled(pos, pos + size, OmniTheme.Color(background), glassRadius);
            DrawGlassSurface(drawList, pos, size, background, glassRadius, sampleBackground: !opaque);
            if (!collapsed)
            {
                var y = pos.Y + OmniTheme.TitleBarHeight();
                drawList.AddLine(new Vector2(pos.X + glassRadius, y),
                    new Vector2(pos.X + size.X - glassRadius, y),
                    OmniTheme.Color(tokens.Border), OmniTheme.BorderThickness());
            }
            drawList.PopClipRect();
            return;
        }
        var border = OmniTheme.MainPanelBorderThickness();
        var radius = OmniTheme.Scale(tokens.BorderRadius);
        var shadowOffset = OmniTheme.Scale(MathF.Max(0f, tokens.ShadowOffset));
        drawList.PushClipRect(
            pos - new Vector2(border),
            pos + size + new Vector2(border + shadowOffset),
            false);
        DrawControlShadow(drawList, pos, size, radius);
        drawList.AddRectFilled(
            pos,
            pos + size,
            OmniTheme.Color(collapsed ? tokens.Primary with
            {
                W = 1f
            } : background),
            radius);
        if (!collapsed)
        {
            drawList.AddRectFilled(
                pos,
                pos + new Vector2(size.X, OmniTheme.TitleBarHeight()),
                OmniTheme.Color(tokens.Primary),
                radius,
                ImDrawFlags.RoundCornersTop);
            drawList.AddLine(
                pos + new Vector2(border * 0.5f, OmniTheme.TitleBarHeight()),
                pos + new Vector2(size.X - border * 0.5f, OmniTheme.TitleBarHeight()),
                OmniTheme.Color(tokens.Border),
                border);
        }

        DrawControlFrame(drawList, pos, size, radius, border);
        DrawControlHighlight(drawList, pos, size, radius);
        drawList.PopClipRect();
    }

    public static void DrawTextCentered
    (
        string  text,
        Vector2 pos,
        Vector2 size,
        Vector4 color,
        bool    wrap = false
    )
    {
        var wrapWidth = wrap && OmniTextMeasurements.Measure(text).X > size.X ? MathF.Max(1f, size.X) : 0f;
        var textSize = OmniTextMeasurements.Measure(text, false, wrapWidth);
        ImGui.GetWindowDrawList().AddText(
            ImGui.GetFont(), ImGui.GetFontSize(),
            pos + new Vector2(MathF.Max(0f, (size.X - textSize.X) * 0.5f), MathF.Max(0f, (size.Y - textSize.Y) * 0.5f)),
            OmniTheme.Color(color),
            text, wrapWidth);
    }

    public static unsafe void DrawTableGroupTitle(string title)
    {
        ImGui.TableSetColumnIndex(0);
        var table = ImGuiP.GetCurrentTable();
        var clip = table.Bg2ClipRectForDrawCmd;
        if (table.RowPosY2 <= clip.Min.Y || table.RowPosY1 >= clip.Max.Y) return;

        ImGuiP.TablePushBackgroundChannel();
        try
        {
            DrawTextCentered(title, new Vector2(clip.Min.X, table.RowPosY1),
                new Vector2(clip.Max.X - clip.Min.X, table.RowPosY2 - table.RowPosY1), OmniTheme.ControlAccent);
        }
        finally
        {
            ImGuiP.TablePopBackgroundChannel();
        }
    }

    // 分组表格用 NoBordersInBody 保留表头列线，数据行绘制完毕后单独补列线。
    internal static unsafe void DrawTableRowDividers()
    {
        var table = ImGuiP.GetCurrentTable();
        var clip = table.Bg2ClipRectForDrawCmd;
        var top = MathF.Max(table.RowPosY1, clip.Min.Y);
        var bottom = MathF.Min(MathF.Max(table.RowPosY2,
            table.InnerWindow.DC.CursorMaxPos.Y + ImGui.GetStyle().CellPadding.Y), clip.Max.Y);
        if (bottom <= top) return;

        ImGuiP.TablePushBackgroundChannel();
        try
        {
            var draw = ImGui.GetWindowDrawList();
            for (var index = 0; index < table.ColumnsCount; index++)
            {
                ref var column = ref table.Columns.Data[index];
                if (column.IsEnabled == 0 || column.NextEnabledColumn < 0 ||
                    column.MaxX <= clip.Min.X || column.MaxX >= clip.Max.X)
                    continue;
                draw.AddLine(new Vector2(column.MaxX, top), new Vector2(column.MaxX, bottom), table.BorderColorLight);
            }
        }
        finally
        {
            ImGuiP.TablePopBackgroundChannel();
        }
    }

    public static void BeginTableHeaderRow() =>
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers, MathF.Max(OmniTheme.SmallButtonSize().Y, ImGui.GetFrameHeight()));

    public static void BeginTableHeaderRow(float contentHeight) =>
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers, contentHeight);

    public static void ScrollableTableHeadersRow(int frozenColumns = 0)
    {
        ImGui.TableSetupScrollFreeze(frozenColumns, 1);
        ImGui.TableHeadersRow();
    }

    public static void TableHeader
    (
        string  label,
        string? tooltip = null
    )
    {
        using var wrap = ImRaii.TextWrapPos(-1f);
        ImGui.TableNextColumn();
        ImGui.TableSetBgColor(ImGuiTableBgTarget.CellBg, ImGui.GetColorU32(ImGuiCol.TableHeaderBg));
        if (tooltip is null)
        {
            TableTextCentered(label);
            return;
        }

        var spacing = OmniTheme.Scale(4f);
        var width = MeasureTableHeader(label, true).X;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (ImGui.GetContentRegionAvail().X - width) * 0.5f));
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        var lineTop = ImGui.GetItemRectMin().Y;
        var lineHeight = ImGui.GetItemRectSize().Y;
        ImGui.SameLine(0f, spacing);
        DrawHelpIcon(lineTop, lineHeight, referenceText: label);
        HelpTooltip(tooltip);
    }

    public static void TableHeader
    (
        string label,
        float  contentHeight
    )
    {
        ImGui.TableNextColumn();
        ImGui.TableSetBgColor(ImGuiTableBgTarget.CellBg, ImGui.GetColorU32(ImGuiCol.TableHeaderBg));
        TableTextCentered(label, contentHeight);
    }

    public static void AvailabilityTableHeader
    (
        string label,
        string introduction
    )
    {
        using var wrap = ImRaii.TextWrapPos(-1f);
        ImGui.TableNextColumn();
        ImGui.TableSetBgColor(ImGuiTableBgTarget.CellBg, ImGui.GetColorU32(ImGuiCol.TableHeaderBg));
        var spacing = OmniTheme.Scale(4f);
        var width = MeasureTableHeader(label, true).X;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (ImGui.GetContentRegionAvail().X - width) * 0.5f));
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        var lineTop = ImGui.GetItemRectMin().Y;
        var lineHeight = ImGui.GetItemRectSize().Y;
        ImGui.SameLine(0f, spacing);
        DrawHelpIcon(lineTop, lineHeight, referenceText: label);
        DrawAvailabilityHelpTooltip(introduction);
    }

    public static Vector2 HelpIconSize() =>
        new(
            GetScaledIconSize(GetIconText(FontAwesomeIcon.InfoCircle)).X,
            OmniTheme.SmallButtonSize().Y);

    public static void HelpIcon(string tooltip) => HelpIcon(tooltip, string.Empty);

    public static void HelpIcon
    (
        string tooltip,
        string referenceText
    )
    {
        DrawHelpIcon(
            ImGui.GetItemRectMin().Y,
            ImGui.GetItemRectSize().Y,
            referenceText: referenceText);
        HelpTooltip(tooltip);
    }

    public static void HelpIcon(Action drawTooltip)
        => HelpIcon(drawTooltip, 0f);

    public static void HelpIcon
    (
        Action drawTooltip,
        string referenceText
    ) => HelpIcon(drawTooltip, 0f, referenceText);

    public static void HelpIcon
    (
        Action drawTooltip,
        float  verticalOffset
    ) => HelpIcon(drawTooltip, verticalOffset, string.Empty);

    public static void HelpIcon
    (
        Action drawTooltip,
        float  verticalOffset,
        string referenceText
    )
    {
        DrawHelpIcon(
            ImGui.GetItemRectMin().Y,
            ImGui.GetItemRectSize().Y,
            verticalOffset,
            referenceText);
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            return;
        }

        using var tooltipScope = BeginHelpTooltip();
        if (!tooltipScope.IsVisible)
            return;
        drawTooltip();
    }

    public static void HelpIcon
    (
        string  tooltip,
        string  markerText,
        Vector4 markerColor
    ) => HelpIcon(tooltip, markerText, markerColor, string.Empty);

    public static void HelpIcon
    (
        string  tooltip,
        string  markerText,
        Vector4 markerColor,
        string  referenceText
    )
    {
        DrawHelpIcon(
            ImGui.GetItemRectMin().Y,
            ImGui.GetItemRectSize().Y,
            referenceText: referenceText);
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) || string.IsNullOrWhiteSpace(tooltip))
        {
            return;
        }

        using var tooltipScope = BeginHelpTooltip();
        if (!tooltipScope.IsVisible)
            return;
        if (SplitTooltipSource != tooltip)
        {
            SplitTooltipSource = tooltip;
            SplitTooltipLines = tooltip.Split('\n');
        }
        foreach (var line in SplitTooltipLines)
        {
            HelpTooltipLine(line, markerText, markerColor);
        }
    }

    public static void AvailabilityHelpIcon() => AvailabilityHelpIcon(string.Empty);

    public static void AvailabilityHelpIcon(string referenceText)
    {
        DrawHelpIcon(ImGui.GetItemRectMin().Y, ImGui.GetItemRectSize().Y, referenceText: referenceText);
        DrawAvailabilityHelpTooltip();
    }

    public static void TableHeaderWithStatus
    (
        string  label,
        string  status,
        Vector4 statusColor
    )
    {
        ImGui.TableNextColumn();
        ImGui.TableSetBgColor(ImGuiTableBgTarget.CellBg, ImGui.GetColorU32(ImGuiCol.TableHeaderBg));
        var statusText = $"[{status}]";
        var spacing = OmniTheme.Scale(4f);
        var width = MeasureTableHeader(label, status).X;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (ImGui.GetContentRegionAvail().X - width) * 0.5f));
        ImGui.AlignTextToFramePadding();
        using var wrap = ImRaii.TextWrapPos(0f);
        ImGui.TextUnformatted(label);
        SameLineOrWrap(OmniTextMeasurements.Measure(statusText).X, spacing);
        ImGui.TextColored(statusColor, statusText);
    }

    public static void InlineStatusLabel
    (
        string  label,
        Vector4 color,
        bool    alignToFramePadding = true
    )
    {
        var text = $"[{label}]";
        SameLineOrWrap(OmniTextMeasurements.Measure(text).X, OmniTheme.Scale(4f));
        if (alignToFramePadding)
        {
            ImGui.AlignTextToFramePadding();
        }

        using var wrap = ImRaii.TextWrapPos(0f);
        ImGui.TextColored(color, text);
    }

    public static void InlineAutoPathStatus
    (
        bool enabled,
        bool alignToFramePadding = true
    ) =>
        InlineStatusLabel(
            OmniLoc.Get(enabled ? "Common.Status.AutoPathEnabled" : "Common.Status.AutoPathDisabled"),
            enabled ? OmniTheme.Tokens.Success : OmniTheme.Tokens.Error,
            alignToFramePadding);

    public static void CenterTableItem
    (
        Vector2 size,
        float   contentHeight = 0f
    )
    {
        var cursor = ImGui.GetCursorPos();
        var availableWidth = ImGui.GetContentRegionAvail().X;
        ImGui.SetCursorPosX(cursor.X + MathF.Max(0f, (availableWidth - size.X) * 0.5f));
        if (contentHeight > 0f)
            ImGuiP.GetCurrentWindow().DC.CurrLineTextBaseOffset = 0f;
        if (contentHeight > size.Y)
        {
            ImGui.SetCursorPosY(cursor.Y + (contentHeight - size.Y) * 0.5f);
        }
    }

    public static void TableTextCentered
    (
        string   text,
        float    contentHeight = 0f,
        Vector4? color = null
    ) =>
        TableTextCentered(text, contentHeight, color, true);

    public static void TableTextCentered
    (
        string   text,
        float    contentHeight,
        Vector4? color,
        bool     centerHorizontally
    )
    {
        if (contentHeight > 0f)
            ImGuiP.GetCurrentWindow().DC.CurrLineTextBaseOffset = 0f;
        var width = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
        var textSize = OmniTextMeasurements.Measure(text);
        if (textSize.X > width)
        {
            textSize = OmniTextMeasurements.Measure(text, false, width);
            var height = MathF.Max(contentHeight, textSize.Y);
            var position = ImGui.GetCursorScreenPos();
            ImGui.GetWindowDrawList().AddText(ImGui.GetFont(), ImGui.GetFontSize(),
                position + new Vector2(0f, MathF.Max(0f, (height - textSize.Y) * 0.5f)),
                ImGui.GetColorU32(color ?? ImGui.GetStyle().Colors[(int)ImGuiCol.Text]), text, width);
            ImGui.Dummy(new Vector2(width, height));
            return;
        }
        if (contentHeight > 0f)
        {
            DrawTextCentered(
                text,
                ImGui.GetCursorScreenPos(),
                new Vector2(centerHorizontally ? width : textSize.X, contentHeight),
                color ?? ImGui.GetStyle().Colors[(int)ImGuiCol.Text]);
            ImGui.Dummy(new Vector2(width, contentHeight));
            return;
        }

        if (centerHorizontally)
            CenterTableItem(textSize, contentHeight);
        ImGui.AlignTextToFramePadding();
        using var wrap = ImRaii.TextWrapPos(-1f);

        if (color is { } textColor)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, textColor);
            ImGui.TextUnformatted(text);
            ImGui.PopStyleColor();
            return;
        }

        ImGui.TextUnformatted(text);
    }

    public static void TableTextWrappedCentered(string text)
    {
        var cursorX = ImGui.GetCursorPosX();
        var availableWidth = ImGui.GetContentRegionAvail().X;
        var textSize = OmniTextMeasurements.Measure(text, false, availableWidth);
        ImGui.SetCursorPosX(cursorX + MathF.Max(0f, (availableWidth - textSize.X) * 0.5f));
        ImGui.PushTextWrapPos(cursorX + availableWidth);
        ImGui.TextWrapped(text);
        ImGui.PopTextWrapPos();
    }

    private static bool DrawOutlinedButton
    (
        string   label,
        Vector2  size,
        Vector4  normal,
        Vector4? textColor = null,
        bool     selected = false,
        bool     navigation = false,
        bool     alignLeft = false
    )
    {
        var text = DisplayLabel(label);
        var padding = ImGui.GetStyle().FramePadding;
        var customContent = navigation && text.Length == 0;
        var textSize = customContent ? Vector2.Zero : OmniTextMeasurements.Measure(text);
        if (!customContent)
            size = Vector2.Max(size, textSize + padding * 2f);
        size = new(MathF.Ceiling(size.X), MathF.Ceiling(size.Y));
        WrapControl(size.X);
        size.X = MathF.Min(size.X, GetControlAvailableWidth());
        var wrap = textSize.X > size.X - padding.X * 2f + 1f;
        if (!customContent)
        {
            if (wrap)
                textSize = OmniTextMeasurements.Measure(text, false, MathF.Max(1f, size.X - padding.X * 2f));
            size.Y = MathF.Max(size.Y, textSize.Y + padding.Y * 2f);
        }
        var pos = ImGui.GetCursorScreenPos();
        var clicked = false;
        if (OmniTheme.UsesMaterial || navigation)
        {
            using var colors = ControlScope.PushColor(ImGuiCol.Text, Vector4.Zero)
                .Push(ImGuiCol.Button, Vector4.Zero)
                .Push(ImGuiCol.ButtonHovered, Vector4.Zero)
                .Push(ImGuiCol.ButtonActive, Vector4.Zero)
                .Push(ImGuiCol.Border, Vector4.Zero);
            clicked = ImGui.Button(label, size);
        }
        else
        {
            ImGui.InvisibleButton(label, size);
        }
        var tokens = OmniTheme.Tokens;
        var fill = ImGui.IsItemActive()
            ? OmniTheme.UsesDarkPalette ? OmniTheme.ActiveBackground : tokens.Accent with
            {
                W = BUTTON_ACTIVE_ALPHA
            }
            : ImGui.IsItemHovered()
                ? OmniTheme.UsesDarkPalette ? OmniTheme.HoverBackground : tokens.Accent with
                {
                    W = BUTTON_HOVER_ALPHA
                }
                : normal;
        var radius = OmniTheme.Scale(tokens.ButtonRadius);
        var drawList = ImGui.GetWindowDrawList();
        if (OmniTheme.UsesMaterial)
        {
            DrawMaterialControl(drawList, pos + new Vector2(0f, GlassMotion.ButtonOffset()), size,
                GlassMotion.ButtonFill(normal), radius, GlassMotion.CurrentItemID, selected);
        }
        else
        {
            DrawControlShadow(drawList, pos, size, radius);
            drawList.AddRectFilled(pos, pos + size, OmniTheme.Color(fill), radius);
            DrawControlFrame(drawList, pos, size, radius, OmniTheme.BorderThickness());
            DrawControlHighlight(drawList, pos, size, radius);
        }

        if (!customContent)
        {
            var contentSize = Vector2.Max(Vector2.One, size - padding * 2f);
            if (navigation)
                drawList.PushClipRect(pos, pos + size, true);
            if (alignLeft)
                drawList.AddText(ImGui.GetFont(), ImGui.GetFontSize(),
                    pos + new Vector2(padding.X, MathF.Max(0f, (size.Y - textSize.Y) * 0.5f)),
                    OmniTheme.Color(textColor ?? tokens.Text), text, wrap ? contentSize.X : 0f);
            else
                DrawTextCentered(text, pos + padding, contentSize, textColor ?? tokens.Text, wrap);
            if (navigation)
                drawList.PopClipRect();
        }
        if (navigation && ImGui.IsItemFocused())
            ImGuiP.RenderNavHighlight(new ImRect(pos, pos + size), ImGui.GetID(label));
        return OmniTheme.UsesMaterial || navigation ? clicked : ImGui.IsItemClicked();
    }

    public static void DrawPopupBackground()
    {
        var inset = OmniTheme.ChromeFrameInset();
        var windowPosition = ImGui.GetWindowPos();
        var windowSize = ImGui.GetWindowSize();
        var position = windowPosition + new Vector2(inset);
        var size = windowSize - new Vector2(inset * 2f);
        var drawList = ImGui.GetWindowDrawList();
        var scrollbarSize = ImGui.GetStyle().ScrollbarSize;
        var clipEnd = windowPosition + windowSize - new Vector2(
            ImGui.GetScrollMaxY() > 0f ? scrollbarSize : 0f,
            ImGui.GetScrollMaxX() > 0f ? scrollbarSize : 0f);
        drawList.PushClipRect(windowPosition, clipEnd, false);
        if (OmniTheme.UsesMaterial)
            DrawGlassSurface(drawList, position, size, OmniTheme.Tokens.Background,
                OmniTheme.Scale(OmniTheme.Tokens.BorderRadius));
        else
            drawList.AddRectFilled(position, position + size, OmniTheme.Color(OmniTheme.Tokens.Background),
                OmniTheme.Scale(OmniTheme.Tokens.BorderRadius));
        DrawPanelBackground(position, size, OmniTheme.Tokens.Surface);
        drawList.PopClipRect();
    }

    internal static void DrawPanelBackground
    (
        Vector2 pos,
        Vector2 size,
        Vector4 fill
    )
    {
        if (size.X <= 1f || size.Y <= 1f)
        {
            return;
        }

        var drawList = ImGui.GetWindowDrawList();
        var radius = OmniTheme.Scale(OmniTheme.Tokens.BorderRadius);
        if (OmniTheme.UsesMaterial)
        {
            drawList.AddRectFilled(pos, pos + size, OmniTheme.Color(fill with
            {
                W = fill.W * 0.30f
            }), 0f);
            return;
        }
        DrawControlShadow(drawList, pos, size, radius);
        drawList.AddRectFilled(pos, pos + size, OmniTheme.Color(fill), radius);
        DrawControlFrame(drawList, pos, size, radius, OmniTheme.BorderThickness());
        DrawControlHighlight(drawList, pos, size, radius);
    }

    internal static void DrawBorderedPanelBackground
    (
        Vector2 pos,
        Vector2 size,
        Vector4 fill
    )
    {
        if (size.X <= 1f || size.Y <= 1f)
        {
            return;
        }

        if (!OmniTheme.UsesMaterial)
        {
            DrawPanelBackground(pos, size, fill);
            return;
        }

        var drawList = ImGui.GetWindowDrawList();
        var radius = OmniTheme.Scale(OmniTheme.Tokens.BorderRadius);
        drawList.AddRectFilled(pos, pos + size, OmniTheme.Color(fill with
        {
            W = fill.W * 0.30f
        }), radius, ImDrawFlags.RoundCornersAll);
        drawList.AddRect(pos, pos + size, OmniTheme.Color(OmniTheme.Tokens.Border), radius,
            ImDrawFlags.RoundCornersAll, OmniTheme.BorderThickness());
    }

    public static void DrawCardBackground
    (
        Vector2 pos,
        Vector2 size,
        bool    active,
        float   hoverProgress
    )
    {
        var tokens = OmniTheme.Tokens;
        var drawList = ImGui.GetWindowDrawList();
        var radius = OmniTheme.Scale(tokens.ButtonRadius);
        hoverProgress = Math.Clamp(hoverProgress, 0f, 1f);
        if (OmniTheme.UsesMaterial)
        {
            var baseFill = active ? tokens.Accent : tokens.Surface;
            MaterialPainter.Draw(drawList, pos, size,
                Vector4.Lerp(baseFill, OmniTheme.HoverBackground, hoverProgress),
                radius, 1f, false, ImDrawFlags.RoundCornersAll, selected: active);
            return;
        }
        var border = OmniTheme.BorderThickness() + OmniTheme.Scale(1f) * hoverProgress;
        var glowExtent = OmniTheme.Scale(6f) * hoverProgress;
        var shadowOffset = OmniTheme.Scale(MathF.Max(0f, tokens.ShadowOffset));
        var clipMin = pos - new Vector2(border + glowExtent);
        var clipMax = pos + size + new Vector2(border + MathF.Max(glowExtent, shadowOffset));
        if (IsRectClipped(drawList, clipMin, clipMax))
            return;

        drawList.PushClipRect(clipMin, clipMax, true);
        DrawControlShadow(drawList, pos, size, radius);
        if (hoverProgress > 0.01f)
        {
            ImGuiOm.AddGlowRect(
                drawList,
                pos,
                pos + size,
                OmniTheme.Color(tokens.Border with
                {
                    W = 0.18f * hoverProgress
                }),
                radius,
                OmniTheme.Scale(6f) * hoverProgress,
                10);
        }

        drawList.AddRectFilled(pos, pos + size, OmniTheme.Color(active ? tokens.Accent : tokens.Surface), radius);
        DrawControlFrame(
            drawList,
            pos,
            size,
            radius,
            border);
        DrawControlHighlight(drawList, pos, size, radius);
        drawList.PopClipRect();
    }

    public static void DrawLogoPlaceholder
    (
        Vector2 pos,
        Vector2 size
    )
    {
        var tokens = OmniTheme.Tokens;
        var drawList = ImGui.GetWindowDrawList();
        var radius = OmniTheme.Scale(tokens.ButtonRadius);
        drawList.AddRectFilled(pos, pos + size, OmniTheme.Color(tokens.Accent), radius);
        DrawControlFrame(drawList, pos, size, radius, OmniTheme.BorderThickness());
        DrawControlHighlight(drawList, pos, size, radius);
        DrawTextCentered("O", pos, size, tokens.Text);
    }

    internal static void DrawControlShadow
    (
        Vector2 pos,
        Vector2 size,
        float   radius
    ) =>
        DrawControlShadow(ImGui.GetWindowDrawList(), pos, size, radius);

    public static void DrawGlassSurface
    (
        ImDrawListPtr drawList,
        Vector2       pos,
        Vector2       size,
        Vector4       fill,
        float         radius,
        float         opacity = 1f,
        bool          sampleBackground = true,
        ImDrawFlags   corners = ImDrawFlags.RoundCornersAll
    ) => MaterialPainter.Draw(drawList, pos, size, fill, radius, opacity, sampleBackground, corners);

    private static void DrawMaterialControl
    (
        ImDrawListPtr drawList,
        Vector2       pos,
        Vector2       size,
        Vector4       fill,
        float         radius,
        uint          id,
        bool          selected = false
    ) =>
        MaterialPainter.Draw(drawList, pos, size, fill, radius, 1f, false, ImDrawFlags.RoundCornersAll, id, selected);

    internal static void DrawControlFrame
    (
        Vector2 pos,
        Vector2 size,
        float   radius
    ) =>
        DrawControlFrame(ImGui.GetWindowDrawList(), pos, size, radius, OmniTheme.BorderThickness());

    public static void HelpTooltip
    (
        string tooltip,
        bool   requireItemHover = true
    )
    {
        if ((requireItemHover && !ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) || string.IsNullOrWhiteSpace(tooltip))
        {
            return;
        }

        using var tooltipScope = BeginHelpTooltip();
        if (!tooltipScope.IsVisible)
            return;
        ImGui.TextUnformatted(tooltip);
    }

    public static void HelpTooltip
    (
        ReadOnlySeString tooltip,
        Vector4?         textColor = null
    )
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) || tooltip.IsEmpty)
        {
            return;
        }

        using var tooltipScope = BeginHelpTooltip();
        if (!tooltipScope.IsVisible)
            return;
        ImGuiHelpers.SeStringWrapped(
            tooltip,
            new SeStringDrawParams
            {
                Color = textColor is { } color ? OmniTheme.Color(color) : null,
                WrapWidth = MathF.Min(
                    OmniTheme.Scale(520f),
                    MathF.Max(1f, OmniWindowPlacement.GetWorkArea().Size.X - OmniTheme.Scale(16f) -
                        ImGui.GetStyle().WindowPadding.X * 2f))
            });
    }

    public static void HelpTooltip(Action drawTooltip)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            return;
        using var tooltipScope = BeginHelpTooltip();
        if (!tooltipScope.IsVisible)
            return;
        drawTooltip();
    }

    public static void HelpTooltip
    (
        Action drawTooltip,
        uint   sourceID,
        float  width
    )
    {
        using var tooltipScope = BeginHelpTooltip(sourceID, width);
        if (!tooltipScope.IsVisible)
            return;
        drawTooltip();
    }

    public static IDisposable PushTooltipStyle() => BeginTooltipStyle();

    internal static TooltipStyleScope BeginTooltipStyle()
    {
        var font = Fonts.GetUIFont().Push();
        var scale = new OmniTheme.ScaleScope(ImGui.GetFont().FontSize * ImGui.GetIO().FontGlobalScale / OmniTheme.REFERENCE_FONT_SIZE);
        var tokens = OmniTheme.Tokens;
        var background = OmniTheme.IsGlass ? Vector4.Zero : OmniTheme.TooltipBackground with
        {
            W = 1f
        };
        ImGui.PushStyleColor(ImGuiCol.WindowBg, background);
        ImGui.PushStyleColor(ImGuiCol.PopupBg, background);
        ImGui.PushStyleColor(ImGuiCol.Border, OmniTheme.IsGlass ? Vector4.Zero : tokens.Border with
        {
            W = 1f
        });
        ImGui.PushStyleColor(ImGuiCol.Text, tokens.Text);
        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 1f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, OmniTheme.Scale(new Vector2(10f, 7f)));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, OmniTheme.Scale(tokens.BorderRadius));
        ImGui.PushStyleVar(ImGuiStyleVar.PopupRounding, OmniTheme.Scale(tokens.BorderRadius));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, OmniTheme.BorderThickness());
        ImGui.PushStyleVar(ImGuiStyleVar.PopupBorderSize, OmniTheme.BorderThickness());
        return new TooltipStyleScope(font, scale);
    }

    public static void DrawTooltipBackground()
    {
        if (!OmniTheme.UsesMaterial)
            return;

        if (OmniTheme.IsGlass)
        {
            var tokens = OmniTheme.Tokens with
            {
                Background = OmniTheme.TooltipBackground,
                Border = OmniTheme.Tokens.Border with
                {
                    W = 1f
                }
            };
            using var colors = new OmniTheme.ColorScope(tokens, OmniTheme.ControlAccent);
            var drawList = ImGui.GetWindowDrawList();
            var position = ImGui.GetWindowPos();
            var size = ImGui.GetWindowSize();
            var border = new Vector2(OmniTheme.BorderThickness());
            // 底板覆盖窗口内边距，文字和控件仍使用原有内容裁剪区域。
            drawList.PushClipRect(position - border, position + size + border, false);
            DrawGlassSurface(drawList, position, size, tokens.Background, OmniTheme.Scale(tokens.BorderRadius));
            drawList.PopClipRect();
            return;
        }

        DrawGlassSurface(ImGui.GetWindowDrawList(), ImGui.GetWindowPos(), ImGui.GetWindowSize(),
            OmniTheme.TooltipBackground with
            {
                W = 0.92f
            }, OmniTheme.Scale(OmniTheme.Tokens.BorderRadius));
    }

    private static HelpTooltipScope BeginHelpTooltip
    (
        uint? tooltipSourceID = null,
        float width = 0f
    )
    {
        var sourceID = tooltipSourceID ?? GlassMotion.CurrentItemID;
        var sourcePosition = ImGui.GetItemRectMin();
        var frame = ImGui.GetFrameCount();
        var resetScroll = sourceID != HelpTooltipSourceID || sourcePosition != HelpTooltipSourcePosition || frame > HelpTooltipFrame + 1;
        if (frame == HelpTooltipFrame)
        {
            var previousTooltip = ImGuiP.FindWindowByName(GetTooltipWindowName(HelpTooltipIndex));
            if (!previousTooltip.IsNull)
            {
                previousTooltip.Hidden                   = true;
                previousTooltip.HiddenFramesCanSkipItems = 1;
            }
            HelpTooltipIndex++;
        }
        else
            HelpTooltipIndex = 0;

        HelpTooltipSourceID       = sourceID;
        HelpTooltipSourcePosition = sourcePosition;
        HelpTooltipFrame          = frame;
        var tooltipStyle = BeginTooltipStyle();
        var maximumSize = OmniTheme.ClampWindowSize(OmniWindowPlacement.GetWorkArea().Size - OmniTheme.Scale(new Vector2(16f)));
        width = MathF.Min(width, maximumSize.X);
        SetNextAutoResizeWindowSizeConstraints(new Vector2(width, 0f),
            new Vector2(width > 0f ? width : maximumSize.X, maximumSize.Y));
        // 独立窗口隔离提示内容与绘制列表，保留原生 Tooltip 定位与同帧替换行为。
        if (!OmniWindowPlacement.IsMultiMonitorActive)
            ImGui.SetNextWindowViewport(ImGui.GetMainViewport().ID);
        var isVisible = ImGui.Begin(GetTooltipWindowName(HelpTooltipIndex),
            ImGuiWindowFlags.Tooltip | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoTitleBar |
            ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoSavedSettings |
            ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (!isVisible)
            return new HelpTooltipScope(tooltipStyle, false);
        if (resetScroll)
            ImGui.SetScrollY(0f);
        DrawTooltipBackground();
        ImGui.SetWindowFontScale(1f);
        var textWrap = ImRaii.TextWrapPos(ImGui.GetCursorPosX() + MathF.Min(OmniTheme.Scale(520f),
            MathF.Max(1f, (width > 0f ? width : maximumSize.X) -
                ImGui.GetStyle().WindowPadding.X * 2f)));
        if (ImGui.GetScrollMaxY() > 0f &&
            ImGui.IsMouseHoveringRect(ImGui.GetWindowPos(), ImGui.GetWindowPos() + ImGui.GetWindowSize(), false))
        {
            ImGuiP.SetItemUsingMouseWheel();
            if (ImGui.GetIO().MouseWheel != 0f)
                ImGui.SetScrollY(ImGui.GetScrollY() - ImGui.GetIO().MouseWheel * ImGui.GetTextLineHeightWithSpacing() * 3f);
        }
        return new HelpTooltipScope(tooltipStyle, true, textWrap);
    }

    private static string GetTooltipWindowName(int index)
    {
        if (TooltipWindowNames.TryGetValue(index, out var name))
            return name;
        name = $"##OmniToolboxHelpTooltip{index}";
        if (TooltipWindowNames.Count < 64)
            TooltipWindowNames.Add(index, name);
        return name;
    }

    private static void DrawHelpIcon
    (
        float   lineTop,
        float   lineHeight,
        float   verticalOffset = 0f,
        string? referenceText = null
    )
        => DrawInlineIcon(
            FontAwesomeIcon.InfoCircle,
            lineTop,
            lineHeight,
            OmniTheme.Tokens.Text with
            {
                W = 0.70f
            },
            verticalOffset,
            referenceText);

    private static unsafe void DrawInlineIcon
    (
        FontAwesomeIcon icon,
        float           lineTop,
        float           lineHeight,
        Vector4         color,
        float           verticalOffset = 0f,
        string?         referenceText = null
    )
    {
        var iconText = GetIconText(icon);
        var iconSize = GetScaledIconSize(iconText);
        WrapControl(iconSize.X);
        if (ImGuiP.GetCurrentWindowRead().DC.IsSameLine == 0)
        {
            lineTop    = ImGui.GetCursorScreenPos().Y;
            lineHeight = MathF.Max(ImGui.GetFrameHeight(), iconSize.Y);
        }
        else if (!string.IsNullOrEmpty(referenceText))
            verticalOffset += GetTextVisualCenterOffset(referenceText);
        var position = new Vector2(ImGui.GetCursorScreenPos().X, lineTop);
        ImGui.SetCursorScreenPos(position);
        ImGui.Dummy(new Vector2(iconSize.X, lineHeight));
        var fontSize = ImGui.GetFontSize() * ICON_GLYPH_SCALE;
        using var iconFont = ImRaii.PushFont(UiBuilder.IconFont);
        var font = ImGui.GetFont();
        var glyph = new ImFontGlyphPtr(font.FindGlyph(iconText[0]));
        var glyphCenter = new Vector2(glyph.X0 + glyph.X1, glyph.Y0 + glyph.Y1) * (fontSize / font.FontSize * 0.5f);
        var glyphPosition = position + new Vector2(iconSize.X * 0.5f, lineHeight * 0.5f + verticalOffset) - glyphCenter;
        ImGui.GetWindowDrawList().AddText(
            font,
            fontSize,
            new Vector2(MathF.Round(glyphPosition.X), MathF.Round(glyphPosition.Y)),
            OmniTheme.Color(color),
            iconText);
    }

    private static unsafe float GetTextVisualCenterOffset(string text)
    {
        text = DisplayLabel(text);
        var font = ImGui.GetFont();
        if (TextVisualFontRevision != Fonts.Revision)
        {
            TextVisualFontRevision = Fonts.Revision;
            TextVisualOffsets.Clear();
        }
        var key = ((nint)font.Handle, ImGui.GetFontSize(), text);
        if (TextVisualOffsets.TryGetValue(key, out var cachedOffset))
            return cachedOffset;
        var scale = ImGui.GetFontSize() / font.FontSize;
        var lineHeight = ImGui.GetTextLineHeight();
        var lineTop = 0f;
        var minimum = float.PositiveInfinity;
        var maximum = float.NegativeInfinity;
        foreach (var character in text)
        {
            if (character == '\n')
            {
                lineTop += lineHeight;
                continue;
            }
            if (char.IsWhiteSpace(character))
                continue;
            var glyph = font.FindGlyph(character);
            if (glyph is null || glyph->Y1 <= glyph->Y0)
                continue;
            minimum = MathF.Min(minimum, lineTop + glyph->Y0 * scale);
            maximum = MathF.Max(maximum, lineTop + glyph->Y1 * scale);
        }
        var offset = float.IsPositiveInfinity(minimum) ? 0f : (minimum + maximum - OmniTextMeasurements.Measure(text).Y) * 0.5f;
        if (TextVisualOffsets.Count >= 256)
            TextVisualOffsets.Clear();
        TextVisualOffsets.Add(key, offset);
        return offset;
    }

    private static Vector2 GetScaledIconSize
    (
        string icon,
        float  glyphScale = ICON_GLYPH_SCALE
    ) =>
        OmniTextMeasurements.MeasureAtSize(icon, UiBuilder.IconFont, ImGui.GetFontSize() * glyphScale, -1f);

    public static unsafe void DrawIconGlyph
    (
        FontAwesomeIcon icon,
        Vector2         center,
        float           targetSize,
        float           angle = 0f,
        float           alpha = 1f
    )
    {
        using var iconFont = ImRaii.PushFont(UiBuilder.IconFont);
        var iconText = GetIconText(icon);
        var font = ImGui.GetFont();
        var glyph = new ImFontGlyphPtr(font.FindGlyph(iconText[0]));
        var scale = targetSize / MathF.Max(glyph.X1 - glyph.X0, glyph.Y1 - glyph.Y0);
        var position = center - new Vector2(glyph.X0 + glyph.X1, glyph.Y0 + glyph.Y1) * (scale * 0.5f);
        var drawList = ImGui.GetWindowDrawList();
        var firstVertex = drawList.VtxBuffer.Size;
        drawList.AddText(
            font,
            font.FontSize * scale,
            new Vector2(MathF.Round(position.X), MathF.Round(position.Y)),
            OmniTheme.Color(OmniTheme.Tokens.Text with
            {
                W = OmniTheme.Tokens.Text.W * alpha
            }),
            iconText);
        if (angle == 0f)
            return;

        var cosine = MathF.Cos(angle);
        var sine = MathF.Sin(angle);
        var vertices = drawList.VtxBuffer;
        for (var index = firstVertex; index < vertices.Size; index++)
        {
            var vertex = vertices[index];
            var offset = vertex.Pos - center;
            vertex.Pos      = center + new Vector2(
                offset.X * cosine - offset.Y * sine,
                offset.X * sine + offset.Y * cosine);
            vertices[index] = vertex;
        }
    }

    private static void DrawScaledIcon
    (
        ImDrawListPtr drawList,
        string        icon,
        Vector2       center,
        Vector4       color,
        float         horizontalOffset = 0f,
        float         glyphScale = ICON_GLYPH_SCALE
    )
    {
        var iconSize = GetScaledIconSize(icon, glyphScale);
        var fontSize = ImGui.GetFontSize() * glyphScale;
        using var iconFont = ImRaii.PushFont(UiBuilder.IconFont);
        drawList.AddText(
            ImGui.GetFont(),
            fontSize,
            center - iconSize * 0.5f + OmniTheme.Scale(new Vector2(horizontalOffset, 1f)),
            OmniTheme.Color(color),
            icon);
    }

    private static void DrawAvailabilityHelpTooltip(string? introduction = null)
    {
        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            return;
        }

        using var tooltipScope = BeginHelpTooltip();
        if (!tooltipScope.IsVisible)
            return;
        if (introduction is not null)
        {
            foreach (var line in introduction.Split('\n'))
            {
                HelpTooltipLine(
                    line,
                    $"[{OmniLoc.Get("TreeHouse.Status.VerificationRequired")}]",
                    OmniTheme.AvailabilityColor(ItemAvailability.Unobtainable));
            }
        }

        HelpTooltipLine(
            OmniLoc.Get("ItemSearch.Availability.Help.Purchasable"),
            OmniLoc.Get(ItemAvailability.Purchasable),
            OmniTheme.AvailabilityColor(ItemAvailability.Purchasable));
        HelpTooltipLine(
            OmniLoc.Get("ItemSearch.Availability.Help.Obtainable"),
            OmniLoc.Get(ItemAvailability.Obtainable),
            OmniTheme.AvailabilityColor(ItemAvailability.Obtainable));
        HelpTooltipLine(
            OmniLoc.Get("ItemSearch.Availability.Help.Unobtainable"),
            OmniLoc.Get(ItemAvailability.Unobtainable),
            OmniTheme.AvailabilityColor(ItemAvailability.Unobtainable));
    }

    public static void HelpTooltipLine
    (
        string  template,
        string  markerText,
        Vector4 markerColor
    )
    {
        const string MARKER = "{0}";
        var markerIndex = template.IndexOf(MARKER, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            ImGui.TextUnformatted(template);
            return;
        }

        ImGui.TextUnformatted(template[..markerIndex]);
        ImGui.SameLine(0f, 0f);
        ImGui.TextColored(markerColor, markerText);
        ImGui.SameLine(0f, 0f);
        ImGui.TextUnformatted(template[(markerIndex + MARKER.Length)..]);
    }

    private static string DrawLeadingControlLabel
    (
        string    id,
        ref float width
    )
    {
        if (!ControlLabels.TryGetValue(id, out var display))
        {
            var separator = id.IndexOf("##", StringComparison.Ordinal);
            var text = separator < 0 ? id : id[..separator];
            display = (text, text.Length == 0 ? id : $"###{id}");
            if (ControlLabels.Count >= 512)
                ControlLabels.Clear();
            ControlLabels.Add(id, display);
        }
        var label = display.Label;
        WrapControl(width + (label.Length == 0 ? 0f : OmniTextMeasurements.Measure(label).X + ImGui.GetStyle().ItemInnerSpacing.X));
        if (label.Length == 0)
        {
            width = MathF.Max(1f, MathF.Min(width, GetControlAvailableWidth()));
            return id;
        }

        var spacing = ImGui.GetStyle().ItemInnerSpacing.X;
        var labelWidth = OmniTextMeasurements.Measure(label).X;
        var available = GetControlAvailableWidth();
        ImGui.AlignTextToFramePadding();
        using (ImRaii.TextWrapPos(ImGui.GetCursorPosX() + available))
            ImGui.TextUnformatted(label);
        if (available + 1f >= labelWidth + spacing + width)
        {
            ImGui.SameLine(0f, spacing);
        }
        width = MathF.Max(1f, MathF.Min(width, GetControlAvailableWidth()));
        // 保留完整标识以区分同名控件，最后提交的项目仍是输入框，供编辑完成检测使用。
        return display.ID;
    }

    private static NativeControlFrame BeginNativeControl
    (
        string id,
        float  width,
        bool   fillSurface
    ) =>
        BeginNativeControl(
            id,
            new Vector2(MathF.Max(1f, width), MathF.Max(OmniTheme.SmallButtonSize().Y, ImGui.GetFrameHeight())),
            fillSurface);

    private static NativeControlFrame BeginNativeControl
    (
        string  id,
        Vector2 requestedSize,
        bool    fillSurface
    )
    {
        var tokens = OmniTheme.Tokens;
        var pos = ImGui.GetCursorScreenPos();
        var size = new Vector2(MathF.Max(1f, requestedSize.X), MathF.Max(1f, requestedSize.Y));
        var radius = OmniTheme.CheckboxRounding();
        var drawList = ImGui.GetWindowDrawList();
        var itemID = ImGui.GetID(id);
        var hovered = ImGui.IsWindowHovered() && ImGui.IsMouseHoveringRect(pos, pos + size, true) && !GlassMotion.IsDisabled;
        if (OmniTheme.UsesMaterial)
        {
            if (!OmniTheme.IsGlass)
                radius = OmniTheme.Scale(tokens.ButtonRadius);
            DrawMaterialControl(drawList, pos, size,
                GlassMotion.ControlFill(itemID, tokens.Surface, hovered, GlassMotion.ActiveItemID == itemID), radius, itemID);
            ImGui.SetNextItemWidth(size.X);
            return new NativeControlFrame(drawList, pos, size, radius, itemID);
        }
        DrawControlShadow(drawList, pos, size, radius);
        if (fillSurface)
        {
            drawList.AddRectFilled(
                pos,
                pos + size,
                OmniTheme.Color(tokens.Surface with
                {
                    W = 1f
                }),
                radius,
                ImDrawFlags.RoundCornersAll);
        }

        ImGui.SetNextItemWidth(size.X);
        return new NativeControlFrame(drawList, pos, size, radius, itemID);
    }

    private static void EndNativeControl
    (
        NativeControlFrame frame,
        bool?              active = null
    )
    {
        if (OmniTheme.UsesMaterial)
        {
            var focused = active ?? (ImGui.IsItemActive() || ImGui.IsItemFocused());
            var focus = GlassMotion.Value(frame.ID, 2, focused ? 0.65f : 0f, 0.14f);
            if (focus > 0.01f)
            {
                frame.DrawList.AddRect(frame.Pos, frame.Pos + frame.Size,
                    OmniTheme.Color(OmniTheme.ControlAccent with
                    {
                        W = focus
                    }),
                    frame.Radius, ImDrawFlags.RoundCornersAll, OmniTheme.BorderThickness());
            }
            return;
        }
        DrawControlFrame(frame.DrawList, frame.Pos, frame.Size, frame.Radius, OmniTheme.BorderThickness());
        DrawControlHighlight(frame.DrawList, frame.Pos, frame.Size, frame.Radius);
    }

    internal static bool IsRectClipped(ImDrawListPtr drawList, Vector2 min, Vector2 max)
    {
        var clipMin = drawList.GetClipRectMin();
        var clipMax = drawList.GetClipRectMax();
        return clipMax.X <= clipMin.X || clipMax.Y <= clipMin.Y ||
               max.X < clipMin.X || max.Y < clipMin.Y || min.X > clipMax.X || min.Y > clipMax.Y;
    }

    private static void DrawControlShadow
    (
        ImDrawListPtr drawList,
        Vector2       pos,
        Vector2       size,
        float         radius,
        float         opacity = 1f
    )
    {
        var tokens = OmniTheme.Tokens;
        if (tokens.Shadow.W <= 0f || size.X <= 1f || size.Y <= 1f)
        {
            return;
        }

        var offset = OmniTheme.Scale(MathF.Max(0f, tokens.ShadowOffset));
        var extent = OmniTheme.IsGlass ? OmniTheme.Scale(5.75f) + 1f : 1f;
        var shadowMin = pos + (OmniTheme.IsGlass ? new Vector2(0f, offset) : new Vector2(offset));
        if (IsRectClipped(drawList, shadowMin - new Vector2(extent), shadowMin + size + new Vector2(extent)))
            return;

        if (OmniTheme.IsGlass)
        {
            for (var band = 4; band >= 1; band--)
            {
                var spread = OmniTheme.Scale(band * 1.25f);
                drawList.AddRect(pos + new Vector2(0f, offset) - new Vector2(spread),
                    pos + size + new Vector2(0f, offset) + new Vector2(spread),
                    OmniTheme.Color(tokens.Shadow with
                    {
                        W = tokens.Shadow.W * opacity * (5 - band) / 10f
                    }),
                    radius + spread, ImDrawFlags.RoundCornersAll, OmniTheme.Scale(1.5f));
            }
            return;
        }
        drawList.AddRectFilled(
            pos + new Vector2(offset),
            pos + size + new Vector2(offset),
            OmniTheme.Color(tokens.Shadow),
            radius,
            ImDrawFlags.RoundCornersAll);
    }

    internal static void DrawControlHighlight
    (
        ImDrawListPtr drawList,
        Vector2       pos,
        Vector2       size,
        float         radius
    )
    {
        var alpha = OmniTheme.Tokens.HighlightStrength;
        if (alpha <= 0f || size.X <= 1f || size.Y <= 1f)
        {
            return;
        }

        radius = MathF.Min(MathF.Max(0f, radius), MathF.Min(size.X, size.Y) * 0.5f);
        var height = Math.Clamp(
            size.Y * 0.22f + radius * 0.25f,
            size.Y * 0.12f,
            size.Y * 0.38f);
        var max = pos + size;
        if (IsRectClipped(drawList, pos, new Vector2(max.X, pos.Y + height)))
            return;

        if (TryDrawControlHighlight(drawList, pos, size, radius, height, alpha))
            return;

        DrawControlHighlightImmediate(drawList, pos, size, radius, height, alpha);
    }

    private static void DrawControlHighlightImmediate
    (
        ImDrawListPtr drawList,
        Vector2       pos,
        Vector2       size,
        float         radius,
        float         height,
        float         alpha
    )
    {
        var max = pos + size;
        var bandHeight = height / BORDER_HIGHLIGHT_BANDS;
        var clipMin = drawList.GetClipRectMin();
        var clipMax = drawList.GetClipRectMax();
        for (var i = 0; i < BORDER_HIGHLIGHT_BANDS; i++)
        {
            var y0 = pos.Y + i * bandHeight;
            var y1 = i == BORDER_HIGHLIGHT_BANDS - 1 ? pos.Y + height : y0 + bandHeight;
            if (y1 < clipMin.Y || y0 > clipMax.Y)
                continue;

            drawList.PushClipRect(new Vector2(pos.X, y0), new Vector2(max.X, y1), true);
            drawList.AddRectFilled(
                pos,
                max,
                OmniTheme.Color(Vector4.One with
                {
                    W = alpha * (1f - (i + 0.5f) / BORDER_HIGHLIGHT_BANDS)
                }),
                radius,
                ImDrawFlags.RoundCornersAll);
            drawList.PopClipRect();
        }
    }

    internal static void DrawControlFrame
    (
        ImDrawListPtr drawList,
        Vector2       pos,
        Vector2       size,
        float         radius,
        float         thickness
    )
    {
        if (thickness <= 0.01f || size.X <= thickness || size.Y <= thickness)
        {
            return;
        }

        if (IsRectClipped(drawList, pos - Vector2.One, pos + size + Vector2.One))
            return;

        var half = thickness * 0.5f;
        drawList.AddRect(
            pos + new Vector2(half),
            pos + size - new Vector2(half),
            OmniTheme.Color(OmniTheme.Tokens.Border),
            MathF.Max(0f, radius - half),
            ImDrawFlags.RoundCornersAll,
            thickness);
    }

    private static string GetIconText(FontAwesomeIcon icon)
    {
        if (IconTexts.TryGetValue(icon, out var text))
            return text;
        if (IconTexts.Count >= 512)
            IconTexts.Clear();
        text = icon.ToIconString();
        IconTexts.Add(icon, text);
        return text;
    }

    private static string DisplayLabel(string label)
    {
        var separator = label.IndexOf("##", StringComparison.Ordinal);
        if (separator < 0)
            return label;
        if (DisplayLabels.TryGetValue(label, out var text))
            return text;
        if (DisplayLabels.Count >= 512)
            DisplayLabels.Clear();
        text = label[..separator];
        DisplayLabels.Add(label, text);
        return text;
    }

    internal static void ClearDisplayCaches()
    {
        OmniListInteraction.Clear();
        ClearControlHighlights();
        IconTexts.Clear();
        IconButtonIDs.Clear();
        DisplayLabels.Clear();
        ControlLabels.Clear();
        TooltipWindowNames.Clear();
        SplitTooltipSource = string.Empty;
        SplitTooltipLines = [];
        TextVisualOffsets.Clear();
        OmniTextMeasurements.Clear();
        OmniFontSelector.ClearDisplayCaches();
        OmniPager.ClearDisplayCaches();
        OmniRecordHistoryMenu.ClearDisplayCaches();
        OmniUIHost.ClearDisplayCaches();
    }

    private readonly record struct HelpTooltipScope
    (
        TooltipStyleScope Style,
        bool         IsVisible,
        IDisposable? TextWrap = null
    ) : IDisposable
    {
        public void Dispose()
        {
            TextWrap?.Dispose();
            ImGui.End();
            Style.Dispose();
        }
    }

    internal readonly record struct TooltipStyleScope
    (
        IDisposable          Font,
        OmniTheme.ScaleScope Scale
    ) : IDisposable
    {
        public void Dispose()
        {
            ImGui.PopStyleVar(6);
            ImGui.PopStyleColor(4);
            Scale.Dispose();
            Font.Dispose();
        }
    }

    private readonly record struct NativeControlFrame
    (
        ImDrawListPtr DrawList,
        Vector2       Pos,
        Vector2       Size,
        float         Radius,
        uint          ID
    );

    private readonly record struct FavoriteParticle
    (
        Vector2 Origin,
        Vector2 Velocity,
        float   Scale,
        float   Lifetime,
        double  StartedAt
    );

    #region 常量

    private const int COMBO_VISIBLE_ITEMS = 20;

    private const int BORDER_HIGHLIGHT_BANDS = 12;

    private const float BUTTON_HOVER_ALPHA = 0.60f;

    private const float BUTTON_ACTIVE_ALPHA = 0.80f;

    private const float SLIDER_BG_ALPHA = 0.04f;

    private const float SLIDER_HOVER_ALPHA = 0.10f;

    private const float SLIDER_ACTIVE_ALPHA = 0.14f;

    private const float ICON_GLYPH_SCALE = 0.82f;

    private const float TITLE_GLYPH_SCALE = 0.72f;

    #endregion
}
