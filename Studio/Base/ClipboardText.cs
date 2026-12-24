// Resonance Toolkit: Studio - text to the clipboard, which another program can hold for a moment.
using System.Runtime.InteropServices;
using System.Windows;

namespace ResonanceStudio.Base;

public static class ClipboardText
{
    public static bool Set(string text)
    {
        try { Clipboard.SetDataObject(text ?? "", true); return true; }
        catch (ExternalException) { return false; }
    }
}
