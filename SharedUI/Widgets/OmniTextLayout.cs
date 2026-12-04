using System.Buffers;
using System.Text;
using Dalamud.Interface.ImGuiSeStringRenderer;
using Dalamud.Interface.Utility;
using Lumina.Text.ReadOnly;

namespace OmniToolbox.UI.Widgets;

internal static class OmniTextLayout
{
    private static readonly SearchValues<char> LineBreakOrSeControl = SearchValues.Create("\n\r\u0002\u0003");

    internal static bool ContainsLineBreakOrSeControl(string text) =>
        text.AsSpan().IndexOfAny(LineBreakOrSeControl) >= 0;

    internal static Vector2 Measure(string text, ImFontPtr font, float fontSize, float wrapWidth) =>
        text.Length == 0 ? new Vector2(0f, fontSize) : Render(text, new()
        {
            Font = font,
            FontSize = fontSize,
            LineHeight = 1f,
            WrapWidth = wrapWidth,
            ScreenOffset = Vector2.Zero,
            TargetDrawList = default(ImDrawListPtr),
            Opacity = 1f,
            Edge = false,
            Shadow = false
        });

    internal static void Text(string text, float wrapWidth)
    {
        if (text.Length == 0)
        {
            ImGui.Dummy(new Vector2(0f, ImGui.GetTextLineHeight()));
            return;
        }
        if (!ContainsLineBreakOrSeControl(text) &&
            OmniTextMeasurements.Measure(text).X <= wrapWidth - 1f)
        {
            ImGui.TextUnformatted(text);
            return;
        }
        Render(text, CreateTextStyle(wrapWidth));
    }

    internal static void Text(ReadOnlySeString text, float wrapWidth)
    {
        if (text.IsEmpty)
        {
            ImGui.Dummy(new Vector2(0f, ImGui.GetTextLineHeight()));
            return;
        }
        ImGuiHelpers.SeStringWrapped(text, CreateTextStyle(wrapWidth));
    }

    internal static string PlainText(string text) =>
        !text.Contains('\u0002') && !text.Contains('\u0003') ? text : text.Replace('\u0002', '?').Replace('\u0003', '?');

    private static SeStringDrawParams CreateTextStyle(float wrapWidth) => new()
    {
        Font = ImGui.GetFont(),
        FontSize = ImGui.GetFontSize(),
        LineHeight = 1f,
        WrapWidth = wrapWidth,
        Color = ImGui.GetColorU32(ImGuiCol.Text),
        Opacity = 1f,
        Edge = false,
        Shadow = false
    };

    internal static void Draw
    (
        ImDrawListPtr drawList,
        ImFontPtr font,
        float fontSize,
        Vector2 screenPosition,
        uint color,
        string text,
        float wrapWidth
    )
    {
        if (wrapWidth <= 0f ||
            (!ContainsLineBreakOrSeControl(text) &&
             OmniTextMeasurements.MeasureAtSize(text, font, fontSize, -1f).X <= wrapWidth - 1f))
        {
            drawList.AddText(font, fontSize, screenPosition, color, text);
            return;
        }
        Render(text, new()
        {
            Font = font,
            FontSize = fontSize,
            LineHeight = 1f,
            WrapWidth = wrapWidth,
            ScreenOffset = screenPosition,
            TargetDrawList = drawList,
            Color = color,
            Opacity = 1f,
            Edge = false,
            Shadow = false
        });
    }

    private static Vector2 Render(string text, in SeStringDrawParams style)
    {
        var byteCount = Encoding.UTF8.GetByteCount(text);
        byte[]? rented = null;
        Span<byte> bytes = byteCount <= 512 ? stackalloc byte[byteCount] :
            (rented = ArrayPool<byte>.Shared.Rent(byteCount)).AsSpan(0, byteCount);
        try
        {
            Encoding.UTF8.GetBytes(text, bytes);
            // 普通文字不允许携带 SeString payload 控制标记，富文本另走既有入口。
            for (var index = 0; index < bytes.Length; index++)
                if (bytes[index] is 0x02 or 0x03)
                    bytes[index] = (byte)'?';
            return ImGuiHelpers.SeStringWrapped(bytes, style).Size;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
