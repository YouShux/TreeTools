using Dalamud.Utility;
using Lumina.Text;
using Lumina.Text.ReadOnly;

namespace TreeTools.Tooltips;

public sealed class TooltipFieldEditor
{
    private readonly char                     inlineSpace;
    private readonly List<TooltipFieldEntry>  prepends = [];
    private readonly List<TooltipFieldEntry>  appends  = [];

    internal TooltipFieldEditor
    (
        ReadOnlySeString original,
        char             inlineSpace
    )
    {
        this.inlineSpace = inlineSpace;
        Original         = original;
        CurrentBody      = original;
    }

    public ReadOnlySeString Original { get; }

    public ReadOnlySeString CurrentBody { get; private set; }

    public bool IsCleared { get; private set; }

    public bool IsModified { get; private set; }

    public void Set(ReadOnlySeString text)
    {
        CurrentBody = text;
        IsCleared   = text.IsEmpty;
        IsModified  = true;
    }

    public void Clear()
    {
        CurrentBody = new();
        IsCleared   = true;
        IsModified  = true;
    }

    public void Transform(Func<ReadOnlySeString, ReadOnlySeString> transformer)
    {
        ArgumentNullException.ThrowIfNull(transformer);

        var next = transformer(CurrentBody);
        CurrentBody = next;
        IsCleared   = next.IsEmpty;
        IsModified  = true;
    }

    public void Prepend
    (
        ReadOnlySeString text,
        TooltipSeparator separator = TooltipSeparator.Paragraph
    )
    {
        if (text.IsEmpty)
            return;

        prepends.Add(new(text, separator, default));
        IsModified = true;
    }

    public void Prepend
    (
        ReadOnlySeString text,
        ReadOnlySeString customSeparator
    )
    {
        if (text.IsEmpty)
            return;

        prepends.Add(new(text, TooltipSeparator.None, customSeparator));
        IsModified = true;
    }

    public void Append
    (
        ReadOnlySeString text,
        TooltipSeparator separator = TooltipSeparator.Paragraph
    )
    {
        if (text.IsEmpty)
            return;

        appends.Add(new(text, separator, default));
        IsModified = true;
    }

    public void Append
    (
        ReadOnlySeString text,
        ReadOnlySeString customSeparator
    )
    {
        if (text.IsEmpty)
            return;

        appends.Add(new(text, TooltipSeparator.None, customSeparator));
        IsModified = true;
    }

    public void PrependInline(ReadOnlySeString text) =>
        Prepend(text, TooltipSeparator.InlineSpace);

    public void PrependLine(ReadOnlySeString text) =>
        Prepend(text, TooltipSeparator.NewLine);

    public void PrependParagraph(ReadOnlySeString text) =>
        Prepend(text);

    public void AppendInline(ReadOnlySeString text) =>
        Append(text, TooltipSeparator.InlineSpace);

    public void AppendLine(ReadOnlySeString text) =>
        Append(text, TooltipSeparator.NewLine);

    public void AppendParagraph(ReadOnlySeString text) =>
        Append(text);

    internal void Build(SeStringBuilder builder)
    {
        var hasText = false;

        foreach (var entry in prepends)
        {
            if (hasText)
                AppendSeparator(builder, entry.Separator, entry.CustomSeparator);

            builder.Append(entry.Text.AsSpan());
            hasText = true;
        }

        if (!IsCleared && !CurrentBody.IsEmpty)
        {
            if (hasText)
            {
                var bodySeparator = prepends.Count > 0 ?
                    prepends[^1].Separator :
                    TooltipSeparator.None;
                var bodyCustomSeparator = prepends.Count > 0 ?
                    prepends[^1].CustomSeparator :
                    default;
                AppendSeparator(builder, bodySeparator, bodyCustomSeparator);
            }

            builder.Append(CurrentBody.AsSpan());
            hasText = true;
        }

        foreach (var entry in appends)
        {
            if (hasText)
                AppendSeparator(builder, entry.Separator, entry.CustomSeparator);

            builder.Append(entry.Text.AsSpan());
            hasText = true;
        }
    }

    internal ReadOnlySeString BuildReadOnlySeString()
    {
        using var rented = new RentedSeStringBuilder();
        Build(rented.Builder);
        return rented.Builder.ToReadOnlySeString();
    }

    private void AppendSeparator
    (
        SeStringBuilder  builder,
        TooltipSeparator separator,
        ReadOnlySeString customSeparator
    )
    {
        if (!customSeparator.IsEmpty)
        {
            builder.Append(customSeparator.AsSpan());
            return;
        }

        switch (separator)
        {
            case TooltipSeparator.None:
                break;
            case TooltipSeparator.InlineSpace:
                builder.Append(inlineSpace);
                break;
            case TooltipSeparator.NewLine:
                builder.AppendNewLine();
                break;
            case TooltipSeparator.Paragraph:
                builder.AppendNewLine()
                       .AppendNewLine();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(separator), separator, null);
        }
    }

    private readonly record struct TooltipFieldEntry
    (
        ReadOnlySeString Text,
        TooltipSeparator Separator,
        ReadOnlySeString CustomSeparator
    );
}
