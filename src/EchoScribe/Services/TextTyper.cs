using EchoScribe.Utils;

namespace EchoScribe.Services;

public static class TextTyper
{
    public static void Type(string text, IntPtr targetWindow)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (targetWindow != IntPtr.Zero) Win32.ForceForeground(targetWindow);
        Win32.TypeUnicode(text);
    }
}
