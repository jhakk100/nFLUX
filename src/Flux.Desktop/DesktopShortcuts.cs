using Avalonia.Input;

namespace Flux.Desktop;

/// <summary>Use the native shortcut modifier on Mac while retaining the old Ctrl binding.
/// Modified chords such as Ctrl+Shift+Enter are intentionally not treated as sends.</summary>
internal static class DesktopShortcuts
{
    internal static bool IsPrimary(KeyModifiers modifiers) => IsPrimary(modifiers,OperatingSystem.IsMacOS());

    internal static bool IsPrimary(KeyModifiers modifiers,bool mac) =>
        modifiers == KeyModifiers.Control || (mac && modifiers == KeyModifiers.Meta);

    internal static string Modifier => OperatingSystem.IsMacOS() ? "⌘" : "Ctrl";
}
