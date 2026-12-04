namespace OmniToolbox.UI;

public static class OmniUIHost
{
    private static Func<bool>? unloading;
    private static Action? clearHostDisplayCaches;

    public static bool IsUnloading => unloading?.Invoke() ?? false;

    public static void Configure(Func<bool>? isUnloading, Action? clearDisplayCaches = null)
    {
        unloading = isUnloading;
        clearHostDisplayCaches = clearDisplayCaches;
    }

    internal static void ClearDisplayCaches() => clearHostDisplayCaches?.Invoke();
}
