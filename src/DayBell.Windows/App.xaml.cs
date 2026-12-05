using DayBell.Windows.Runtime;
using DayBell.Windows.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using WpfApplication = System.Windows.Application;

namespace DayBell.Windows;

public partial class App : WpfApplication
{
    private const string MutexName = "DayBell.Windows.SingleInstance";
    private const string PipeName = "DayBell.Windows.Activation";
    private const char ArgumentSeparator = '\u001f';
    private Mutex? _instanceMutex;
    private bool _ownsMutex;
    private CancellationTokenSource? _activationCancellation;

    protected override void OnStartup(StartupEventArgs e)
    {
        RegisterExceptionLogging();
        DiagnosticLog.Write("Lifecycle", "Application startup requested.");
        _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            ForwardActivation(e.Args);
            Shutdown();
            return;
        }

        base.OnStartup(e);
        // Keep the tray resident even when every visible window is closed.
        // The only normal application exit is the explicit tray-menu Exit command.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        EventManager.RegisterClassHandler(
            typeof(ComboBox),
            UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler(ComboBox_PreviewMouseLeftButtonDown),
            handledEventsToo: true);
        ScrollChainingBehavior.Register();
        ThemeManager.Apply(ThemeManager.LoadMode());
        if (!WindowsStartupRegistration.HasSetting())
            WindowsStartupRegistration.SetEnabled(true);
        else
            WindowsStartupRegistration.SetEnabled(WindowsStartupRegistration.IsPreferredEnabled());
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
        _activationCancellation = new CancellationTokenSource();
        _ = ListenForActivationAsync(_activationCancellation.Token);
    }

    private static void ComboBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ComboBox comboBox || !comboBox.IsEnabled || e.ChangedButton != MouseButton.Left)
            return;

        // A popup item can still route its preview event through the owning ComboBox.
        // Never intercept that click: ComboBoxItem must receive it to update selection.
        if (IsDropDownItemSource(comboBox, e.OriginalSource))
            return;

        // Only clicks on the closed/open field itself toggle the popup.
        comboBox.Focus();
        comboBox.IsDropDownOpen = !comboBox.IsDropDownOpen;
        e.Handled = true;
    }

    internal static bool IsDropDownItemSource(ComboBox comboBox, object? originalSource)
    {
        if (originalSource is not DependencyObject source)
            return false;

        // Handles both a direct ComboBoxItem source and a visual element nested
        // inside its item template (text, border, icon, etc.).
        return source is ComboBoxItem ||
               ItemsControl.ContainerFromElement(comboBox, source) is ComboBoxItem;
    }

    private void RegisterExceptionLogging()
    {
        DispatcherUnhandledException += (_, e) =>
            DiagnosticLog.Write("UnhandledException.Dispatcher",
                "Unhandled UI dispatcher exception. WPF default termination behavior is preserved.", e.Exception);

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            DiagnosticLog.Write("UnhandledException.AppDomain",
                $"Unhandled non-UI exception. IsTerminating={e.IsTerminating}.", e.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, e) =>
            DiagnosticLog.Write("UnhandledException.TaskScheduler",
                "Unobserved task exception.", e.Exception);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DiagnosticLog.Write("Lifecycle", $"Application exiting. ExitCode={e.ApplicationExitCode}.");
        _activationCancellation?.Cancel();
        _activationCancellation?.Dispose();
        if (_ownsMutex)
            _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static void ForwardActivation(string[] args)
    {
        // The first instance may own the mutex before its pipe listener is ready.
        // Retry briefly instead of silently losing a scheduled --fire activation.
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                client.Connect(timeout: 500);
                using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: true);
                writer.WriteLine(string.Join(ArgumentSeparator, args));
                writer.Flush();
                return;
            }
            catch (TimeoutException)
            {
                Thread.Sleep(100);
            }
            catch (IOException)
            {
                Thread.Sleep(100);
            }
        }
        // Never start a second copy: the mutex still guarantees single-instance behavior.
    }

    private async Task ListenForActivationAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(cancellationToken);
                using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, true);
                var payload = await reader.ReadLineAsync(cancellationToken) ?? string.Empty;
                await Dispatcher.InvokeAsync(() =>
                {
                    if (MainWindow is DayBell.Windows.MainWindow mainWindow)
                        _ = mainWindow.ActivateFromIpcAsync(payload);
                }, DispatcherPriority.Normal);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (IOException)
            {
                if (!cancellationToken.IsCancellationRequested)
                    await Task.Delay(250, cancellationToken);
            }
        }
    }

    public static string[] ParseActivationArguments(string payload) =>
        payload.Split(ArgumentSeparator, StringSplitOptions.RemoveEmptyEntries);
}
