using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace NekoPcbEmulator.App.Forms;

/// <summary>
/// "Keep on top" for any window of the application, reachable the same way everywhere: Ctrl+T,
/// or the item it adds to the window menu (right-click the title bar, or Alt+Space), which shows
/// a check mark while it is on. Windows owned by another stay above their owner regardless; this
/// keeps a window above other applications too, e.g. a board beside the consumer under test.
/// </summary>
internal sealed partial class KeepOnTop
{
    public const Keys Shortcut = Keys.Control | Keys.T;

    private const int WmSysCommand = 0x0112;
    private const uint MfString = 0x0000, MfSeparator = 0x0800, MfChecked = 0x0008, MfUnchecked = 0x0000;

    // Window-menu commands are below 0xF000 and keep their low four bits clear.
    private const uint CommandId = 0x1F10;

    private readonly Form _form;

    public KeepOnTop(Form form)
    {
        _form = form;
        form.HandleCreated += (_, _) =>
        {
            var menu = GetSystemMenu(form.Handle, false);
            AppendMenu(menu, MfSeparator, 0, null);
            AppendMenu(menu, MfString, CommandId, "Keep on top\tCtrl+T");
            Check();
        };
    }

    /// <summary>Raised after the window went on top or back to normal, whoever asked.</summary>
    public event Action? Changed;

    public bool On
    {
        get => _form.TopMost;
        set
        {
            if (_form.TopMost == value) return;
            _form.TopMost = value;
            Check();
            Changed?.Invoke();
        }
    }

    public void Toggle() => On = !On;

    /// <summary>Call from the form's <c>WndProc</c>; true when the message was the menu item.</summary>
    public bool HandleMessage(ref Message m)
    {
        if (m.Msg != WmSysCommand || ((uint)m.WParam & 0xFFF0) != CommandId) return false;
        Toggle();
        return true;
    }

    /// <summary>Call from the form's <c>ProcessCmdKey</c>; true when the key was the shortcut.</summary>
    public bool HandleKey(Keys keyData)
    {
        if (keyData != Shortcut) return false;
        Toggle();
        return true;
    }

    private void Check()
    {
        if (_form.IsHandleCreated)
            CheckMenuItem(GetSystemMenu(_form.Handle, false), CommandId, _form.TopMost ? MfChecked : MfUnchecked);
    }

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetSystemMenu(IntPtr window, [MarshalAs(UnmanagedType.Bool)] bool revert);

    [LibraryImport("user32.dll", EntryPoint = "AppendMenuW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AppendMenu(IntPtr menu, uint flags, nuint id, string? text);

    [LibraryImport("user32.dll")]
    private static partial uint CheckMenuItem(IntPtr menu, uint id, uint check);
}
