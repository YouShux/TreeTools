using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.Interop;
using InteropGenerator.Runtime;
using Lumina.Text.ReadOnly;
using ExpandedAgentHUD = FFXIVClientStructs.Expansion.FFXIV.Client.UI.Agent.AgentHUD;

namespace TreeTools.Tooltips.Adapters;

internal sealed unsafe class StatusTooltipAdapter
(
    IGameInteropProvider                                 interopProvider,
    IPluginLog                                           pluginLog,
    TooltipHandlerRegistry<Action<StatusTooltipContext>> registry,
    char                                                 inlineSpace
) : IDisposable
{
    private const int MAX_FALLBACK_CACHE_SIZE = 64;

    private readonly Dictionary<ulong, Pointer<Utf8String>>        fallbackCache = new(MAX_FALLBACK_CACHE_SIZE);
    private readonly Queue<ulong>                                  fallbackOrder = new(MAX_FALLBACK_CACHE_SIZE);
    private Hook<ExpandedAgentHUD.Delegates.GetStatusTooltipText>? getStatusTooltipTextHook;
    private bool                                                   disposed;

    public void Initialize()
    {
        var address = ExpandedAgentHUD.Addresses.GetStatusTooltipText.Value;
        if (address == 0)
        {
            pluginLog.Warning("[TreeTools] AgentHUD.GetStatusTooltipText address is unavailable; status tooltip hooks disabled.");
            return;
        }

        getStatusTooltipTextHook = interopProvider.HookFromAddress<ExpandedAgentHUD.Delegates.GetStatusTooltipText>(
            address,
            GetStatusTooltipTextDetour);
        registry.AvailabilityChanged += SyncHookState;
        SyncHookState(registry.HasHandlers);
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        registry.AvailabilityChanged -= SyncHookState;
        getStatusTooltipTextHook?.Dispose();
        getStatusTooltipTextHook = null;
        ClearFallbackCache();
    }

    private void SyncHookState(bool hasHandlers)
    {
        if (disposed || getStatusTooltipTextHook is not { } hook)
            return;

        if (hasHandlers)
        {
            if (!hook.IsEnabled)
                hook.Enable();
        }
        else if (hook.IsEnabled)
        {
            hook.Disable();
        }
    }

    private CStringPointer GetStatusTooltipTextDetour
    (
        ExpandedAgentHUD* agent,
        Utf8String*       output,
        uint              statusID,
        uint              param
    )
    {
        var originalPointer = getStatusTooltipTextHook!.Original(agent, output, statusID, param);

        var handlers = registry.Snapshot();
        if (handlers.IsEmpty || statusID == 0 || statusID == uint.MaxValue || !originalPointer.HasValue)
            return originalPointer;

        var originalText = new ReadOnlySeString(originalPointer.AsSpan());
        if (originalText.IsEmpty)
            return originalPointer;

        var context = new StatusTooltipContext(statusID, param, originalText, inlineSpace);
        foreach (var handler in handlers)
            handler(context);

        if (!context.Text.IsModified)
            return originalPointer;

        var       modified = context.Text.BuildReadOnlySeString();
        using var utf8     = new Utf8String(modified.AsSpan());

        if (output != null)
        {
            output->Copy(&utf8);
            return output->StringPtr;
        }

        return StoreFallbackText(statusID, param, &utf8, originalPointer);
    }

    private CStringPointer StoreFallbackText
    (
        uint           statusID,
        uint           param,
        Utf8String*    utf8,
        CStringPointer fallbackPointer
    )
    {
        var key = ((ulong)statusID << 32) | param;

        if (fallbackCache.TryGetValue(key, out var existing))
        {
            if (!existing.Value->EqualTo(utf8))
                existing.Value->Copy(utf8);

            return existing.Value->StringPtr;
        }

        Utf8String* entry;
        if (fallbackOrder.Count >= MAX_FALLBACK_CACHE_SIZE)
        {
            var oldestKey = fallbackOrder.Dequeue();
            entry = fallbackCache[oldestKey].Value;
            fallbackCache.Remove(oldestKey);
        }
        else
        {
            entry = Utf8String.CreateEmpty();
        }

        if (entry == null)
            return fallbackPointer;

        entry->Copy(utf8);
        fallbackCache[key] = entry;
        fallbackOrder.Enqueue(key);
        return entry->StringPtr;
    }

    private void ClearFallbackCache()
    {
        foreach (var entry in fallbackCache.Values)
        {
            if (entry.Value != null)
                entry.Value->Dtor(true);
        }

        fallbackCache.Clear();
        fallbackOrder.Clear();
    }
}
