using QType.Engine;

namespace QType.WinCore;

public interface IPrototypeWindow
{
    void ApplyPalette(ThemePalette palette);
    void UpdateSnapshot(SuggestionSnapshot snapshot);
    void UpdateCaret(CaretProbeResult probe);
    void OnSuggestionAccepted(string word, int index, bool wasAutoFix);
    void OnAutoFixReverted(string originalWord);
    void OnSelectionChanged(int selectedIndex);
    void OnEngineStatusChanged(string status);
    void Dismiss();
    bool ContainsPhysicalScreenPoint(int pxX, int pxY);
    event Action<bool>? VisibilityChanged;
}
