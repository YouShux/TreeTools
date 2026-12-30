using Dalamud.Interface;
using OmniToolbox.UI.Theme;
using OmniToolbox.UI.Widgets;

namespace OmniToolbox.UI.Controls;

public static class PluginRequirementsView
{
    private static readonly Dictionary<string, bool> CollapsibleOpenStates = [];

    public enum ColumnLayout { Standard, Duty }

    public readonly record struct Row(
        string ID,
        string Name,
        string Version,
        string Status,
        Vector4 StatusColor,
        string Purpose,
        string? Requirement = null,
        string? ConfigurationHint = null,
        string? Details = null,
        Action<Vector2>? DrawIcon = null,
        Action? Open = null,
        string? OpenTooltip = null);

    public static bool DrawCollapsible(
        string tableID,
        IReadOnlyList<Row> rows,
        ColumnLayout layout = ColumnLayout.Standard,
        int maximumVisibleRows = 5,
        Action? drawStatus = null)
    {
        var open = OmniControls.CollapsingHeader(
            $"{OmniLoc.Get("Requirements.Dependencies.Title")}###dependencies{tableID}");
        CollapsibleOpenStates[tableID] = open;
        if (!open)
            return false;

        var reveal = ImGui.IsItemToggledOpen();
        drawStatus?.Invoke();
        Draw(tableID, rows, layout, limitVisibleRows: true, maximumVisibleRows: maximumVisibleRows);
        if (reveal) ImGui.SetScrollHereY(1f);
        return true;
    }

    public static float MeasureCollapsibleHeight(
        string tableID,
        IReadOnlyList<Row> rows,
        ColumnLayout layout = ColumnLayout.Standard,
        int maximumVisibleRows = 5,
        float extraStatusHeight = 0f)
    {
        var headerHeight = ImGui.GetFrameHeightWithSpacing();
        if (!CollapsibleOpenStates.GetValueOrDefault(tableID) || rows.Count == 0)
            return headerHeight;

        return headerHeight + ImGui.GetStyle().ItemSpacing.Y + extraStatusHeight +
               Measure(rows, layout, true, maximumVisibleRows, 0f, 0f).Height;
    }

    public static float MeasurePluginInfoWidth(IReadOnlyList<Row> rows)
    {
        var width = OmniTextMeasurements.Measure(OmniLoc.Get("Requirements.Column.Plugin")).X;
        foreach (var row in rows)
        {
            width = MathF.Max(width, OmniTextMeasurements.Measure(row.Name).X);
            width = MathF.Max(width, OmniTextMeasurements.Measure(row.Version).X);
        }
        return width;
    }

    public static float MeasureStatusWidth(IReadOnlyList<Row> rows)
    {
        var width = OmniTextMeasurements.Measure(OmniLoc.Get("Requirements.Column.Status")).X;
        foreach (var row in rows)
        {
            width = MathF.Max(width, OmniTextMeasurements.Measure(row.Status).X);
        }
        return width;
    }

    public static float MeasureHeight(
        IReadOnlyList<Row> rows,
        ColumnLayout layout = ColumnLayout.Standard,
        int maximumVisibleRows = 5) =>
        Measure(rows, layout, true, maximumVisibleRows, 0f, 0f).Height;

    public static void Draw(
        string tableID,
        IReadOnlyList<Row> rows,
        ColumnLayout layout = ColumnLayout.Standard,
        bool limitVisibleRows = false,
        int maximumVisibleRows = 5,
        float minimumPluginWidth = 0f,
        float minimumStatusWidth = 0f)
    {
        if (rows.Count == 0) return;
        var measured = Measure(rows, layout, limitVisibleRows, maximumVisibleRows, minimumPluginWidth, minimumStatusWidth);
        var flags = ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg |
                    ImGuiTableFlags.NoPadOuterX | ImGuiTableFlags.NoSavedSettings;
        if (measured.ScrollX) flags |= ImGuiTableFlags.ScrollX;
        if (measured.ScrollY) flags |= ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table(tableID, 5, flags,
            new Vector2(ImGui.GetContentRegionAvail().X,
                measured.ScrollX || measured.ScrollY ? measured.Height : 0f),
            measured.ScrollX ? measured.Width : 0f);
        if (!table.Success) return;
        for (var column = 0; column < 5; column++)
            ImGui.TableSetupColumn(measured.Labels[column], ImGuiTableColumnFlags.WidthFixed,
                measured.Widths[column]);
        ImGui.TableSetupScrollFreeze(layout == ColumnLayout.Standard ? 2 : 1, 1);
        OmniControls.BeginTableHeaderRow();
        foreach (var label in measured.Labels) OmniControls.TableHeader(label);
        for (var index = 0; index < rows.Count; index++)
            DrawRow(rows[index], layout, measured.RowHeights[index]);
    }

    private static Measurements Measure(
        IReadOnlyList<Row> rows,
        ColumnLayout layout,
        bool limitVisibleRows,
        int maximumVisibleRows,
        float minimumPluginWidth,
        float minimumStatusWidth)
    {
        var labels = layout == ColumnLayout.Standard
            ? new[]
            {
                "Requirements.Column.Icon", "Requirements.Column.Plugin", "Requirements.Column.Link",
                "Requirements.Column.Status", "Requirements.Column.Reason"
            }
            : ["Requirements.Column.Plugin", "Requirements.Column.Required", "Requirements.Column.Status",
                "Requirements.Column.Reason", "Requirements.Column.Configuration"];
        for (var index = 0; index < labels.Length; index++)
            labels[index] = OmniLoc.Get(labels[index]);
        var padding = ImGui.GetStyle().CellPadding;
        var gap = ImGui.GetStyle().ItemSpacing.X;
        var font = ImGui.GetFontSize();
        var statusWidth = MathF.Max(minimumStatusWidth,
            OmniTextMeasurements.Measure(labels[layout == ColumnLayout.Standard ? 3 : 2]).X);
        var requirementWidth = layout == ColumnLayout.Duty ? OmniTextMeasurements.Measure(labels[1]).X : 0f;
        foreach (var row in rows)
        {
            statusWidth = MathF.Max(statusWidth, OmniTextMeasurements.Measure(row.Status).X);
            if (layout == ColumnLayout.Duty)
                requirementWidth = MathF.Max(requirementWidth,
                    OmniTextMeasurements.Measure(row.Requirement ?? string.Empty).X);
        }
        var pluginWidth = MathF.Max(minimumPluginWidth, MeasurePluginInfoWidth(rows));
        if (layout == ColumnLayout.Duty)
        {
            if (rows.Any(row => row.DrawIcon is not null))
                pluginWidth += OmniTheme.CheckboxSize() + gap;
            if (rows.Any(row => row.Open is not null))
                pluginWidth += OmniTheme.CheckboxSize() + gap;
        }
        var widths = layout == ColumnLayout.Standard
            ? new[]
            {
                MathF.Max(OmniTheme.Scale(40f), OmniTextMeasurements.Measure(labels[0]).X),
                pluginWidth,
                MathF.Max(OmniTheme.CheckboxSize(), OmniTextMeasurements.Measure(labels[2]).X),
                statusWidth,
                font * 8f
            }
            : [pluginWidth, requirementWidth, statusWidth, font * 8f, font * 12f];
        for (var column = 0; column < widths.Length; column++)
            widths[column] = MathF.Ceiling(MathF.Max(widths[column],
                OmniTextMeasurements.Measure(labels[column]).X) + padding.X * 2f);

        var visibleRows = limitVisibleRows
            ? Math.Min(rows.Count, Math.Max(1, maximumVisibleRows))
            : rows.Count;
        var scrollY = visibleRows < rows.Count;
        var available = MathF.Max(1f, ImGui.GetContentRegionAvail().X -
            (scrollY ? ImGui.GetStyle().ScrollbarSize : 0f));
        var minimum = widths.Sum();
        var width = MathF.Max(available, minimum);
        var extra = width - minimum;
        if (layout == ColumnLayout.Standard) widths[4] += extra;
        else
        {
            widths[3] += MathF.Floor(extra * 0.4f);
            widths[4] += extra - MathF.Floor(extra * 0.4f);
        }
        var heights = new float[rows.Count];
        var height = MathF.Max(ImGui.GetFrameHeight(), ImGui.GetTextLineHeight()) + padding.Y * 2f;
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var infoHeight = ImGui.GetTextLineHeight() * (row.Version.Length == 0 ? 1 : 2) +
                             (row.Version.Length == 0 ? 0f : ImGui.GetStyle().ItemSpacing.Y);
            var contentHeight = MathF.Max(infoHeight,
                layout == ColumnLayout.Standard ? OmniTheme.Scale(40f) : ImGui.GetFrameHeight());
            var purposeColumn = layout == ColumnLayout.Standard ? 4 : 3;
            var purposeWidth = widths[purposeColumn] - padding.X * 2f;
            if (!string.IsNullOrEmpty(row.Details))
                purposeWidth -= OmniControls.HelpIconSize().X + gap;
            contentHeight = MathF.Max(contentHeight,
                OmniTextMeasurements.MeasureWrapped(row.Purpose, MathF.Max(1f, purposeWidth)).Y);
            if (layout == ColumnLayout.Duty)
                contentHeight = MathF.Max(contentHeight, OmniTextMeasurements.MeasureWrapped(
                    row.ConfigurationHint ?? string.Empty,
                    MathF.Max(1f, widths[4] - padding.X * 2f)).Y);
            heights[index] = MathF.Ceiling(contentHeight);
            if (index < visibleRows) height += heights[index] + padding.Y * 2f;
        }
        var scrollX = minimum > available;
        if (scrollX) height += ImGui.GetStyle().ScrollbarSize;
        return new(labels, widths, heights, width, MathF.Ceiling(height), scrollX, scrollY);
    }

    private static void DrawRow(Row row, ColumnLayout layout, float height)
    {
        using var id = ImRaii.PushId(row.ID);
        ImGui.TableNextRow(ImGuiTableRowFlags.None, height + ImGui.GetStyle().CellPadding.Y * 2f);
        ImGui.TableNextColumn();
        var top = ImGui.GetCursorPosY();
        if (layout == ColumnLayout.Standard)
        {
            var iconSize = new Vector2(MathF.Round(OmniTheme.Scale(40f)));
            OmniControls.CenterTableItem(iconSize, height);
            if (row.DrawIcon is { } drawIcon) drawIcon(iconSize);
            else ImGui.Dummy(iconSize);
            ImGui.TableNextColumn();
        }
        else if (row.DrawIcon is { } drawIcon)
        {
            var iconSize = new Vector2(OmniTheme.CheckboxSize());
            ImGuiP.GetCurrentWindow().DC.CurrLineTextBaseOffset = 0f;
            ImGui.SetCursorPosY(top + MathF.Max(0f, (height - iconSize.Y) * 0.5f));
            drawIcon(iconSize);
            ImGui.SameLine();
        }
        ImGuiP.GetCurrentWindow().DC.CurrLineTextBaseOffset = 0f;
        var textHeight = ImGui.GetTextLineHeight() * (row.Version.Length == 0 ? 1 : 2) +
                         (row.Version.Length == 0 ? 0f : ImGui.GetStyle().ItemSpacing.Y);
        ImGui.SetCursorPosY(top + MathF.Max(0f, (height - textHeight) * 0.5f));
        ImGui.TextUnformatted(row.Name);
        if (row.Version.Length > 0) ImGui.TextDisabled(row.Version);
        if (layout == ColumnLayout.Duty && row.Open is not null)
        {
            ImGui.SameLine();
            DrawLink(row, height, top);
        }
        ImGui.TableNextColumn();
        if (layout == ColumnLayout.Standard) DrawLink(row, height, top);
        else OmniControls.TableTextCentered(row.Requirement ?? string.Empty, height);
        ImGui.TableNextColumn();
        OmniControls.TableTextCentered(row.Status, height, row.StatusColor);
        ImGui.TableNextColumn();
        DrawText(row.Purpose, height, top, row.Details);
        if (layout == ColumnLayout.Duty)
        {
            ImGui.TableNextColumn();
            DrawText(row.ConfigurationHint ?? string.Empty, height, top);
        }
    }

    private static void DrawLink(Row row, float height, float top)
    {
        if (row.Open is null) return;
        var size = new Vector2(OmniTheme.CheckboxSize());
        OmniControls.CenterTableItem(size, height);
        ImGui.SetCursorPosY(top + MathF.Max(0f, (height - size.Y) * 0.5f));
        if (OmniControls.IconButton("open", FontAwesomeIcon.ExternalLinkAlt, false, size,
                row.OpenTooltip ?? OmniLoc.Get("Requirements.OpenPlugin"), favoriteStyle: true))
            row.Open();
    }

    private static void DrawText(string text, float height, float top, string? details = null)
    {
        ImGuiP.GetCurrentWindow().DC.CurrLineTextBaseOffset = 0f;
        var startX = ImGui.GetCursorPosX();
        var width = ImGui.GetContentRegionAvail().X;
        if (!string.IsNullOrEmpty(details))
            width -= OmniControls.HelpIconSize().X + ImGui.GetStyle().ItemSpacing.X;
        var wrapWidth = MathF.Max(1f, width);
        var textHeight = OmniTextMeasurements.MeasureWrapped(text, wrapWidth).Y;
        ImGui.SetCursorPosY(top + MathF.Max(0f, (height - textHeight) * 0.5f));
        using (ImRaii.TextWrapPos(startX + wrapWidth))
            OmniControls.TextWrapped(text);
        if (string.IsNullOrEmpty(details)) return;
        ImGui.SameLine();
        OmniControls.HelpIcon(details, referenceText: text);
    }

    private sealed record Measurements(
        string[] Labels,
        float[] Widths,
        float[] RowHeights,
        float Width,
        float Height,
        bool ScrollX,
        bool ScrollY);
}
