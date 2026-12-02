using System.Diagnostics;
using System.Drawing;
using Forms = System.Windows.Forms;

namespace DayBell.Windows;

/// <summary>
/// Owns the WinForms implementation details of the Windows notification-area icon.
/// The WPF application interacts with it only through open/exit callbacks.
/// </summary>
internal sealed class TrayIconService : IDisposable
{
    private readonly Icon _icon;
    private readonly Forms.ContextMenuStrip _contextMenu;
    private readonly Forms.NotifyIcon _notifyIcon;
    private bool _disposed;

    public TrayIconService(Action onOpen, Action onExit)
    {
        ArgumentNullException.ThrowIfNull(onOpen);
        ArgumentNullException.ThrowIfNull(onExit);

        using var process = Process.GetCurrentProcess();
        var executablePath = process.MainModule?.FileName;
        _icon = !string.IsNullOrWhiteSpace(executablePath)
            ? Icon.ExtractAssociatedIcon(executablePath) ?? (Icon)SystemIcons.Application.Clone()
            : (Icon)SystemIcons.Application.Clone();

        _contextMenu = new Forms.ContextMenuStrip();
        _contextMenu.Items.Add("Открыть DayBell", null, (_, _) => onOpen());
        _contextMenu.Items.Add("Выйти", null, (_, _) => onExit());

        _notifyIcon = new Forms.NotifyIcon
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
