using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;
using OmenTools.Extensions;
using OmenTools.Interop.Game.Helpers;

namespace TreeTools.Interop;

/// <summary>原生窗口可见性、对话框提示文本归一化与背包持有数公共查询。</summary>
public static unsafe class GameUIHelper
{
    public static bool IsAddonVisible(string addonName) =>
        AddonHelper.TryGetByName(addonName, out var addon) && addon->IsVisible;

    public static bool IsAddonReady(string addonName) =>
        AddonHelper.TryGetByName(addonName, out var addon) && addon->IsAddonAndNodesReady();

    public static string NormalizePromptLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        if (!text.AsSpan().ContainsAny('\r', '\n'))
            return text.Trim();

        var buffer = text.Length <= 256 ? stackalloc char[text.Length] : new char[text.Length];
        var length = 0;
        foreach (var character in text)
        {
            if (character is not ('\r' or '\n'))
                buffer[length++] = character;
        }

        return buffer[..length].Trim().ToString();
    }

    public static string StripPromptWhitespace(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var buffer = text.Length <= 256 ? stackalloc char[text.Length] : new char[text.Length];
        var length = 0;
        foreach (var character in text)
        {
            if (!char.IsWhiteSpace(character) && character is not ('\u00ad' or '\u200b' or '\u2060'))
                buffer[length++] = character;
        }

        return length == text.Length ? text : new string(buffer[..length]);
    }

    public static int GetOwnedItemCount(uint itemID)
    {
        var manager = InventoryManager.Instance();
        if (manager == null || itemID == 0)
            return 0;

        return manager->GetInventoryItemCount(itemID) + manager->GetInventoryItemCount(itemID, true);
    }
}
