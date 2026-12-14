using Dalamud.Interface;
using TreeTools.UI;

namespace OmniToolbox.UI.Widgets;

public static class OmniTextMeasurements
{
    private static readonly Dictionary<string, Vector2> DefaultSizes = new(StringComparer.Ordinal);
    private static nint DefaultFontHandle;
    private static float DefaultFontSize;
    private static readonly Dictionary<Key, Vector2> Sizes = [];
    private static readonly Queue<Key> Order = new();
    private static long FontRevision = -1;
    private static long LocalizationRevision = -1;

    public static unsafe Vector2 Measure(string text, bool hideTextAfterDoubleHash = false, float wrapWidth = -1f)
    {
        Refresh();
        var fontHandle = (nint)ImGui.GetFont().Handle;
        var fontSize = ImGui.GetFontSize();
        if (!hideTextAfterDoubleHash && wrapWidth < 0f)
        {
            if (DefaultFontHandle != fontHandle || DefaultFontSize != fontSize)
            {
                DefaultFontHandle = fontHandle;
                DefaultFontSize   = fontSize;
                DefaultSizes.Clear();
            }
            if (DefaultSizes.TryGetValue(text, out var defaultSize))
                return defaultSize;
            defaultSize = ImGui.CalcTextSize(text, false, -1f);
            if (DefaultSizes.Count >= MAX_ENTRIES)
                DefaultSizes.Clear();
            DefaultSizes.Add(text, defaultSize);
            return defaultSize;
        }

        var key = new Key(fontHandle, fontSize, text, wrapWidth, hideTextAfterDoubleHash, false, false);
        if (Sizes.TryGetValue(key, out var size))
            return size;
        size = ImGui.CalcTextSize(text, hideTextAfterDoubleHash, wrapWidth);
        Add(key, size);
        return size;
    }

    public static unsafe Vector2 MeasureWrapped(string text, float wrapWidth)
    {
        if (wrapWidth <= 0f)
            return Measure(text);
        if (!OmniTextLayout.ContainsLineBreakOrSeControl(text))
        {
            var single = Measure(text);
            if (single.X <= wrapWidth - 1f)
                return single;
        }
        var key = new Key((nint)ImGui.GetFont().Handle, ImGui.GetFontSize(), text, wrapWidth, false, false, true);
        Refresh();
        if (Sizes.TryGetValue(key, out var size))
            return size;
        size = OmniTextLayout.Measure(text, ImGui.GetFont(), ImGui.GetFontSize(), wrapWidth);
        Add(key, size);
        return size;
    }

    internal static unsafe Vector2 MeasureAtSize(string text, ImFontPtr font, float fontSize, float wrapWidth = 0f)
    {
        var key = new Key((nint)font.Handle, fontSize, text, wrapWidth, false, true, false);
        Refresh();
        if (Sizes.TryGetValue(key, out var size))
            return size;
        size = ImGui.CalcTextSizeA(font, fontSize, float.MaxValue, wrapWidth, text, out _);
        Add(key, size);
        return size;
    }

    internal static void Clear()
    {
        DefaultSizes.Clear();
        DefaultFontHandle = nint.Zero;
        DefaultFontSize   = 0f;
        Sizes.Clear();
        Order.Clear();
    }

    private static void Refresh()
    {
        if (FontRevision == Fonts.Revision && LocalizationRevision == OmniLoc.Revision)
            return;
        Clear();
        FontRevision = Fonts.Revision;
        LocalizationRevision = OmniLoc.Revision;
    }

    private static void Add(Key key, Vector2 size)
    {
        if (Sizes.Count >= MAX_ENTRIES)
            Sizes.Remove(Order.Dequeue());
        Sizes.Add(key, size);
        Order.Enqueue(key);
    }

    private readonly record struct Key(nint Font, float Size, string Text, float WrapWidth, bool HideID, bool ExplicitSize, bool UnicodeWrap);

    #region 常量

    private const int MAX_ENTRIES = 2048;

    #endregion
}
