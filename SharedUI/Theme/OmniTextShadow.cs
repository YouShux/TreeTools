using System.Text;

namespace OmniToolbox.UI.Theme;

internal static class OmniTextShadow
{
    internal static readonly Vector4 Color = new(0.04f, 0.05f, 0.06f, 0.9f);

    private static readonly Vector2[] EdgeOffsets =
    [
        new(-1f, -1f),
        new(0f, -1f),
        new(1f, -1f),
        new(-1f, 0f),
        new(1f, 0f),
        new(-1f, 1f),
        new(1f, 1f)
    ];

    internal static void Draw
    (
        ImDrawListPtr drawList,
        string        text,
        Vector2       position,
        float         fontSize,
        float         opacity = 1f
    )
    {
        if (text.Length == 0 || opacity <= 0f)
            return;

        var capacity = Encoding.UTF8.GetMaxByteCount(text.Length);
        var buffer = capacity <= 1024 ? stackalloc byte[capacity] : new byte[capacity];
        ReadOnlySpan<byte> encoded = buffer[..Encoding.UTF8.GetBytes(text, buffer)];
        DrawEncoded(drawList, ImGui.GetFont(), fontSize, position, encoded, opacity);
    }

    internal static void DrawWithText
    (
        ImDrawListPtr drawList,
        ImFontPtr     font,
        float         fontSize,
        Vector2       position,
        uint          textColor,
        string        text,
        float         shadowOpacity = 1f
    )
    {
        if (text.Length == 0)
            return;

        var capacity = Encoding.UTF8.GetMaxByteCount(text.Length);
        var buffer = capacity <= 1024 ? stackalloc byte[capacity] : new byte[capacity];
        ReadOnlySpan<byte> encoded = buffer[..Encoding.UTF8.GetBytes(text, buffer)];
        if (shadowOpacity > 0f)
            DrawEncoded(drawList, font, fontSize, position, encoded, shadowOpacity);
        drawList.AddText(font, fontSize, position, textColor, encoded);
    }

    private static void DrawEncoded
    (
        ImDrawListPtr      drawList,
        ImFontPtr          font,
        float              fontSize,
        Vector2            position,
        ReadOnlySpan<byte> encoded,
        float              opacity
    )
    {
        var color = Color;
        color.W *= opacity;
        drawList.AddText(font, fontSize, position + Vector2.UnitY, ImGui.GetColorU32(color), encoded);
        color.W *= EDGE_STRENGTH;
        var edgeColor = ImGui.GetColorU32(color);
        for (var index = 0; index < EdgeOffsets.Length; index++)
        {
            drawList.AddText(font, fontSize, position + EdgeOffsets[index], edgeColor, encoded);
        }
    }

    #region 常量

    internal const float EDGE_STRENGTH = 0.28f;

    #endregion
}
