namespace TreeTools.UI;

public interface IEscapeClosableWindow
{
    bool IsOpen { get; }

    bool IsFocused { get; }

    void Close();
}
