using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace DayBell.Windows.Tray;

/// <summary>
/// Owns the WinForms implementation details of the Windows notification-area icon.
/// The WPF application interacts with it only through open/exit callbacks.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly Icon _icon;
    private readonly ContextMenuStrip _contextMenu;
    private readonly NotifyIcon _notifyIcon;
    private bool _disposed;

    public TrayIconService(Action onOpen, Action onOpenTranscription, Action onExit)
    {
        ArgumentNullException.ThrowIfNull(onOpen);
        ArgumentNullException.ThrowIfNull(onOpenTranscription);
        ArgumentNullException.ThrowIfNull(onExit);

        using var process = Process.GetCurrentProcess();
        var executablePath = process.MainModule?.FileName;
        _icon = !string.IsNullOrWhiteSpace(executablePath)
            ? Icon.ExtractAssociatedIcon(executablePath) ?? (Icon)SystemIcons.Application.Clone()
            : (Icon)SystemIcons.Application.Clone();

        _contextMenu = new ContextMenuStrip();
        _contextMenu.Items.Add("Открыть DayBell", null, (_, _) => onOpen());
        _contextMenu.Items.Add("Транскрибация", null, (_, _) => onOpenTranscription());
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add("Выйти", null, (_, _) => onExit());

        _notifyIcon = new NotifyIcon
        {
            Icon = _icon,
            Text = "DayBell",
            ContextMenuStrip = _contextMenu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => onOpen();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _contextMenu.Dispose();
        _icon.Dispose();
    }
}