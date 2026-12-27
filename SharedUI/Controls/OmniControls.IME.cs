using System.Runtime.InteropServices;

namespace OmniToolbox.UI.Controls;

public static partial class OmniControls
{
    private static uint PendingIMESyncItemID;

    public static void CancelActiveIMEComposition()
    {
        PendingIMESyncItemID = 0u;
        CancelIMEComposition(useCurrentWindowViewport: false);
    }

    private static void ClearIMEState() => PendingIMESyncItemID = 0u;

    private static unsafe void SyncTextInputIMEState()
    {
        var contextPtr = ImGui.GetCurrentContext();
        var itemID = contextPtr.IsNull ? 0u : contextPtr.LastItemData.ID;
        if (ImGui.IsItemDeactivated())
        {
            if (PendingIMESyncItemID == itemID)
                PendingIMESyncItemID = 0u;
            CancelIMEComposition(useCurrentWindowViewport: true);
            return;
        }

        if (ImGui.IsItemActivated())
            PendingIMESyncItemID = itemID;

        if (PendingIMESyncItemID != 0u &&
            PendingIMESyncItemID == itemID &&
            ImGui.IsItemActive() &&
            ImGui.GetIO().WantTextInput)
        {
            PendingIMESyncItemID = 0u;
            FlushStaleIMEPopupIfIdle(useCurrentWindowViewport: true);
        }
    }

    private static void CancelIMEComposition(bool useCurrentWindowViewport)
    {
        if (!TryAcquireIMEContext(useCurrentWindowViewport, out _, out var windowHandle, out var inputContext))
            return;

        try
        {
            if (HasNativeIMEComposition(inputContext))
                _ = ImmNotifyIME(inputContext, NI_COMPOSITIONSTR, CPS_CANCEL, 0u);
        }
        finally
        {
            _ = ImmReleaseContext(windowHandle, inputContext);
        }

        // 在 ImGui.IO.WantTextInput 翻转为 false 前送达 WM_IME_ENDCOMPOSITION，
        // 让 DalamudIme 通过 case 270u 清空合成与候选缓存并拦截该消息，避免残留候选框或透传至游戏窗口。
        _ = SendMessageW(windowHandle, WM_IME_ENDCOMPOSITION, 0, 0);
    }

    private static unsafe void FlushStaleIMEPopupIfIdle(bool useCurrentWindowViewport)
    {
        if (!TryAcquireIMEContext(useCurrentWindowViewport, out var contextPtr, out var windowHandle, out var inputContext))
            return;

        bool hasNativeComposition;
        try
        {
            hasNativeComposition = HasNativeIMEComposition(inputContext);
        }
        finally
        {
            _ = ImmReleaseContext(windowHandle, inputContext);
        }

        if (hasNativeComposition)
            return;

        ref var stb = ref contextPtr.Handle->InputTextState.Stb;
        var selectStart = stb.SelectStart;
        var selectEnd = stb.SelectEnd;
        var cursor = stb.Cursor;

        // 仅在系统 IME 已无活动合成态时清空 DalamudIme 残留候选框，并恢复文本选区。
        _ = SendMessageW(windowHandle, WM_IME_ENDCOMPOSITION, 0, 0);

        stb.SelectStart = selectStart;
        stb.SelectEnd   = selectEnd;
        stb.Cursor      = cursor;
    }

    private static bool TryAcquireIMEContext
    (
        bool                useCurrentWindowViewport,
        out ImGuiContextPtr contextPtr,
        out nint            windowHandle,
        out nint            inputContext
    )
    {
        contextPtr   = ImGui.GetCurrentContext();
        windowHandle = 0;
        inputContext = 0;
        if (contextPtr.IsNull || !ImGui.GetIO().WantTextInput)
            return false;

        windowHandle = ResolveIMEWindowHandle(useCurrentWindowViewport);
        if (windowHandle == 0 || !IsOwnedByCurrentThread(windowHandle))
            return false;

        inputContext = ImmGetContext(windowHandle);
        return inputContext != 0;
    }

    private static unsafe nint ResolveIMEWindowHandle(bool useCurrentWindowViewport)
    {
        if (useCurrentWindowViewport)
        {
            var current = ImGui.GetWindowViewport();
            if (!current.IsNull && current.PlatformHandle != null)
                return (nint)current.PlatformHandle;
        }

        var main = ImGui.GetMainViewport();
        return !main.IsNull && main.PlatformHandle != null ? (nint)main.PlatformHandle : 0;
    }

    private static bool IsOwnedByCurrentThread(nint windowHandle) =>
        GetWindowThreadProcessID(windowHandle, out _) == GetCurrentThreadID();

    private static bool HasNativeIMEComposition(nint inputContext) =>
        ImmGetCompositionStringW(inputContext, GCS_COMPSTR, 0, 0) > 0 ||
        ImmGetCandidateListW(inputContext, 0u, 0, 0u) > 0u;

    [DllImport("imm32.dll", ExactSpelling = true)]
    private static extern nint ImmGetContext(nint windowHandle);

    [DllImport("imm32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmReleaseContext(nint windowHandle, nint inputContext);

    [DllImport("imm32.dll", ExactSpelling = true)]
    private static extern int ImmGetCompositionStringW(nint inputContext, uint index, nint buffer, uint bufferLength);

    [DllImport("imm32.dll", ExactSpelling = true)]
    private static extern uint ImmGetCandidateListW(nint inputContext, uint index, nint candidateList, uint bufferLength);

    [DllImport("imm32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmNotifyIME(nint inputContext, uint action, uint index, uint value);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint windowHandle, uint message, nuint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessID(nint windowHandle, out uint processID);

    [DllImport("kernel32.dll", EntryPoint = "GetCurrentThreadId", ExactSpelling = true)]
    private static extern uint GetCurrentThreadID();

    #region 常量

    private const uint WM_IME_ENDCOMPOSITION = 0x010Eu;

    private const uint GCS_COMPSTR = 0x0008u;

    private const uint NI_COMPOSITIONSTR = 0x0015u;

    private const uint CPS_CANCEL = 0x0004u;

    #endregion
}
