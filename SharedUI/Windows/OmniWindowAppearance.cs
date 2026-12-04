using OmniToolbox.Config;
using OmniToolbox.UI.Controls;
using OmniToolbox.UI.Theme;

namespace OmniToolbox.UI;

public static class OmniWindowAppearance
{
    private static UIConfig? Config;
    [ThreadStatic] private static int ScopeDepth;

    internal static bool IsActive => ScopeDepth > 0;

    public static void Configure(UIConfig? config) => Config = config;

    public static Scope BeginScope() => new();

    public static void DrawBackground(Vector2 position, Vector2 size, bool collapsed)
    {
        var blur = Config?.WindowBackgroundBlur ?? 0f;
        if (IsActive && float.IsFinite(blur) && blur > 0f &&
            size.X > 1f && size.Y > 1f &&
            ImGui.GetWindowViewport().ID == ImGui.GetMainViewport().ID)
        {
            ImGuiHelpers.AddBlurBehind(ImGui.GetWindowDrawList(), position, position + size,
                Math.Clamp(blur, 0f, 1f) * 2.5f, OmniTheme.Scale(OmniTheme.Tokens.BorderRadius),
                Vector4.Zero, Vector4.Zero, 0f);
        }
        OmniControls.DrawWindowBackground(position, size, collapsed);
    }

    public readonly struct Scope : IDisposable
    {
        private readonly bool pushedOpacity;

        public Scope()
        {
            var ownsOpacity = ScopeDepth++ == 0;
            if (!ownsOpacity)
                return;
            var opacity = Config?.WindowOpacity ?? 1f;
            var clamped = float.IsFinite(opacity) ? Math.Clamp(opacity, 0.1f, 1f) : 1f;
            if (clamped >= 0.999f)
                return;
            pushedOpacity = true;
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, ImGui.GetStyle().Alpha * clamped);
        }

        public void Dispose()
        {
            ScopeDepth--;
            if (pushedOpacity)
                ImGui.PopStyleVar();
        }
    }
}
