using Dalamud.Interface.Textures.TextureWraps;
using OmenTools;
using OmenTools.Dalamud;
using OmniToolbox.UI.Widgets;

namespace OmniToolbox.UI.Controls;

public static partial class OmniControls
{
    private const uint HIGHLIGHT_BUDGET_OWNER = 0x4F4D4E49u;
    private const int HIGHLIGHT_TTL_FRAMES = 60;
    private const int HIGHLIGHT_PRUNE_INTERVAL = 30;

    private static readonly Dictionary<HighlightKey, HighlightSlot> Highlights = [];
    private static readonly List<HighlightKey> ExpiredHighlights = [];
    private static int HighlightStyleFrame = -1;
    private static float HighlightCurveTolerance;
    private static float HighlightCircleError;
    private static int HighlightLastPruneScanFrame = -1;
    private static long HighlightRetryAfter;

    internal static void PruneControlHighlights()
    {
        if (Highlights.Count == 0)
            return;
        var frame = ImGui.GetFrameCount();
        PruneControlHighlights(frame);
    }

    private static void PruneControlHighlights(int frame)
    {
        if (Highlights.Count == 0 ||
            (HighlightLastPruneScanFrame >= 0 && frame - HighlightLastPruneScanFrame < HIGHLIGHT_PRUNE_INTERVAL))
            return;
        HighlightLastPruneScanFrame = frame;
        foreach (var (key, slot) in Highlights)
            if (frame - slot.Frame > HIGHLIGHT_TTL_FRAMES)
                ExpiredHighlights.Add(key);
        foreach (var key in ExpiredHighlights)
        {
            ReleaseHighlight(Highlights[key]);
            Highlights.Remove(key);
        }
        ExpiredHighlights.Clear();
    }

    private static bool TryDrawControlHighlight(ImDrawListPtr drawList, Vector2 position,
        Vector2 size, float radius, float height, float alpha, float styleAlpha)
    {
        var frame = ImGui.GetFrameCount();
        if (HighlightStyleFrame != frame)
        {
            HighlightStyleFrame = frame;
            var style = ImGui.GetStyle();
            HighlightCurveTolerance = style.CurveTessellationTol;
            HighlightCircleError    = style.CircleTessellationMaxError;
            PruneControlHighlights(frame);
        }
        var widthQ = (int)MathF.Round(size.X * 2f);
        var heightQ = (int)MathF.Round(height * 4f);
        var radiusQ = (int)MathF.Round(radius * 4f);
        var alphaQ = (int)MathF.Round(alpha * 255f);
        var key = new HighlightKey(widthQ, heightQ, radiusQ, alphaQ, drawList.Flags,
            HighlightCurveTolerance, HighlightCircleError);
        if (!Highlights.TryGetValue(key, out var slot))
        {
            if (Highlights.Count >= 128)
                return false;
            slot = new();
            Highlights.Add(key, slot);
        }
        var alreadyBuilt = slot.Texture is not null;
        var stable = alreadyBuilt || slot.Frame == frame - 1;
        slot.Frame = frame;
        if (!stable || slot.Failed || (!alreadyBuilt && !TryBuildHighlight(slot, key, frame)))
            return false;
        if (slot.Texture is not { } texture)
            return false;
        var min = position - Vector2.One;
        var tint = styleAlpha >= 0.999f
            ? 0xFFFFFFFFu
            : ((uint)(Math.Clamp(styleAlpha, 0f, 1f) * 255f + 0.5f) << 24) | 0x00FFFFFFu;
        drawList.AddImage(texture.Handle, min, min + texture.Size, Vector2.Zero, Vector2.One, tint);
        return true;
    }

    private static bool TryBuildHighlight(HighlightSlot slot, in HighlightKey key, int frame)
    {
        if (Environment.TickCount64 < HighlightRetryAfter)
            return false;
        var width = key.WidthQ * 0.5f;
        var height = key.HeightQ * 0.25f;
        var radius = key.RadiusQ * 0.25f;
        var alpha = key.AlphaQ / 255f;
        var size = new Vector2(MathF.Ceiling(width + 2f),
            MathF.Ceiling(height + 2f));
        if (!float.IsFinite(size.X) || !float.IsFinite(size.Y) || size.X <= 0f || size.Y <= 0f ||
            size.X > 8192f || size.Y > 8192f)
            return false;
        var bytes = (long)size.X * (long)size.Y * 8;
        if (!OmniTextTextureBudget.TryReserve(HIGHLIGHT_BUDGET_OWNER, bytes, frame))
            return false;
        IDrawListTextureWrap? texture = null;
        try
        {
            texture = DService.Instance().Texture.CreateDrawListTexture("Omni control highlight");
            texture.Size = size;
            using (var data = BufferBackedImDrawData.Create())
            {
                data.ListPtr.Flags = key.Flags;
                data.ListPtr.PopClipRect();
                data.ListPtr.PushClipRect(Vector2.Zero, size);
                // 底部圆角始终位于高光带下方，构造足够高度即可与任意原矩形顶部像素完全一致。
                var renderSize = new Vector2(width, MathF.Ceiling(height + radius * 2f + 2f));
                DrawControlHighlightImmediate(data.ListPtr, Vector2.One, renderSize,
                    radius, height, alpha, styleAlpha: 1f);
                texture.Draw(data.ListPtr, Vector2.Zero, Vector2.One);
            }
        }
        catch (Exception)
        {
            slot.Failed = true;
            HighlightRetryAfter = Environment.TickCount64 + 30_000;
            try
            {
                texture?.Dispose();
            }
            catch (Exception ex)
            {
                DLog.Debug($"Failed to dispose control highlight texture: {ex.Message}");
            }
            finally
            {
                OmniTextTextureBudget.Release(HIGHLIGHT_BUDGET_OWNER, bytes);
            }
            return false;
        }
        slot.Texture = texture;
        slot.Bytes   = bytes;
        return true;
    }

    private static void ReleaseHighlight(HighlightSlot slot)
    {
        if (slot.Texture is not { } texture)
            return;
        var bytes = slot.Bytes;
        slot.Texture = null;
        slot.Bytes   = 0;
        try
        {
            texture.Dispose();
        }
        catch (Exception ex)
        {
            DLog.Debug($"Failed to release control highlight texture: {ex.Message}");
        }
        finally
        {
            OmniTextTextureBudget.Release(HIGHLIGHT_BUDGET_OWNER, bytes);
        }
    }

    private static void ClearControlHighlights()
    {
        foreach (var slot in Highlights.Values)
            ReleaseHighlight(slot);
        Highlights.Clear();
        ExpiredHighlights.Clear();
        HighlightStyleFrame = -1;
        HighlightLastPruneScanFrame = -1;
        HighlightRetryAfter = 0;
    }

    private readonly struct HighlightKey(
        int widthQ,
        int heightQ,
        int radiusQ,
        int alphaQ,
        ImDrawListFlags flags,
        float curveTolerance,
        float circleError) : IEquatable<HighlightKey>
    {
        internal int WidthQ { get; } = widthQ;
        internal int HeightQ { get; } = heightQ;
        internal int RadiusQ { get; } = radiusQ;
        internal int AlphaQ { get; } = alphaQ;
        internal ImDrawListFlags Flags { get; } = flags;
        private readonly float curveTolerance = curveTolerance;
        private readonly float circleError = circleError;

        public bool Equals(HighlightKey other) =>
            WidthQ == other.WidthQ && HeightQ == other.HeightQ && RadiusQ == other.RadiusQ &&
            AlphaQ == other.AlphaQ && Flags == other.Flags &&
            curveTolerance.Equals(other.curveTolerance) && circleError.Equals(other.circleError);

        public override bool Equals(object? obj) => obj is HighlightKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(WidthQ, HeightQ, RadiusQ, AlphaQ, Flags, curveTolerance, circleError);
    }

    private sealed class HighlightSlot
    {
        internal int Frame = -1;
        internal IDrawListTextureWrap? Texture;
        internal long Bytes;
        internal bool Failed;
    }
}
