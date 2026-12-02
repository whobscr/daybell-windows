using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DayBell.Windows.Runtime;
using WpfCheckBox = System.Windows.Controls.CheckBox;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfButton = System.Windows.Controls.Button;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfThickness = System.Windows.Thickness;

namespace DayBell.Windows;

public sealed class LiveTranscriptionWindow : Window
{
    private readonly WpfCheckBox _microphone = new() { Content = "Микрофон (устройство по умолчанию)", IsChecked = true, Margin = new WpfThickness(0, 0, 0, 8) };
    private readonly WpfCheckBox _systemAudio = new() { Content = "Системный звук (выход по умолчанию)", IsChecked = true, Margin = new WpfThickness(0, 0, 0, 8) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new WpfThickness(0, 8, 0, 12) };
    private readonly WpfTextBox _transcript = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        FontSize = 15,
        Padding = new WpfThickness(14),
        BorderThickness = new WpfThickness(0)
    };
    private readonly WpfButton _start = new() { Content = "Начать", MinWidth = 100, Padding = new WpfThickness(14, 8, 14, 8), Margin = new WpfThickness(0, 0, 8, 0) };
    private readonly WpfButton _pause = new() { Content = "Пауза", MinWidth = 100, Padding = new WpfThickness(14, 8, 14, 8), Margin = new WpfThickness(0, 0, 8, 0), IsEnabled = false };
    private readonly WpfButton _stop = new() { Content = "Завершить", MinWidth = 100, Padding = new WpfThickness(14, 8, 14, 8), IsEnabled = false };
    private readonly StringBuilder _finalized = new();
    private LocalAudioStreamingSession? _session;
    private WasapiLiveAudioCapture? _capture;
    private Task? _captureTask;
    private CancellationTokenSource? _captureCancellation;
    private string _partial = "";
    private DateTimeOffset _sessionStartedAt;
    private bool _closing;
    private bool _stopping;

    public LiveTranscriptionWindow()
    {
        Title = "DayBell — живая транскрибация";
        Width = 900;
        Height = 680;
        MinWidth = 620;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = System.Windows.Application.Current.TryFindResource("DayBellBackground") as WpfBrush ?? WpfBrushes.White;
        Foreground = System.Windows.Application.Current.TryFindResource("DayBellText") as WpfBrush ?? WpfBrushes.Black;

        var root = new DockPanel { Margin = new WpfThickness(22) };
        var controls = new StackPanel();
        controls.Children.Add(new TextBlock
        {
            Text = "Потоковое распознавание речи",
            FontSize = 21,
            FontWeight = FontWeights.SemiBold,
            Foreground = System.Windows.Application.Current.TryFindResource("DayBellText") as WpfBrush ?? WpfBrushes.Black
        });
        controls.Children.Add(new TextBlock
        {
            Text = "Выберите источники. Системный звук захватывается целиком с устройства вывода Windows, а не из отдельного приложения.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new WpfThickness(0, 5, 0, 12),
            Foreground = System.Windows.Application.Current.TryFindResource("DayBellMuted") as WpfBrush ?? WpfBrushes.Gray
        });
        controls.Children.Add(_microphone);
        controls.Children.Add(_systemAudio);
        var buttons = new StackPanel { Orientation = WpfOrientation.Horizontal, Margin = new WpfThickness(0, 4, 0, 0) };
        buttons.Children.Add(_start);
        buttons.Children.Add(_pause);
        buttons.Children.Add(_stop);
        var copyButton = new WpfButton
        {
            Content = "Копировать",
            MinWidth = 100,
            Padding = new WpfThickness(14, 8, 14, 8),
            Margin = new WpfThickness(8, 0, 0, 0)
        };
        buttons.Children.Add(copyButton);
        copyButton.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_finalized.ToString() + _partial))
                System.Windows.Clipboard.SetText(_finalized.ToString() + _partial);
        };
        controls.Children.Add(buttons);
        controls.Children.Add(_status);
        DockPanel.SetDock(controls, Dock.Top);
        root.Children.Add(controls);
        root.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = System.Windows.Application.Current.TryFindResource("DayBellCard") as WpfBrush ?? WpfBrushes.WhiteSmoke,
            Child = _transcript
        });
        Content = root;

        _start.Click += Start_Click;
        _pause.Click += PauseResume_Click;
        _stop.Click += Stop_Click;
        _status.Text = "Готово. Для запуска нужен включённый локальный режим, установленное ML-окружение и модель T-one.";
        Closing += Window_Closing;
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        _start.IsEnabled = false;
        try
        {
            if (_microphone.IsChecked != true && _systemAudio.IsChecked != true)
                throw new InvalidOperationException("Выберите хотя бы один источник аудио.");

            var settings = await new LocalAudioProcessingSettingsStore().LoadAsync();
            if (!settings.Enabled)
                throw new InvalidOperationException("Сначала включите локальную обработку в настройках DayBell.");
            var runtime = new LocalAudioRuntimeClient(settings.PythonExecutable);
            var environment = await runtime.GetMlEnvironmentStatusAsync();
            if (!environment.Installed)
                throw new InvalidOperationException("ML-окружение не установлено или повреждено. Проверьте его в настройках локальной обработки.");
            var models = await runtime.ListModelsAsync();
            if (!models.Any(x => x.Id == LocalAudioRuntimeClient.RussianStreamingModelId && x.Installed))
                throw new InvalidOperationException("Модель T-one Russian streaming не установлена. Установите её в настройках локальной обработки.");

            _status.Text = "Загружаем потоковую модель…";
            _session = await LocalAudioStreamingSession.StartAsync(settings.PythonExecutable);
            _sessionStartedAt = DateTimeOffset.UtcNow;
            await StartCaptureAsync();
            _microphone.IsEnabled = false;
            _systemAudio.IsEnabled = false;
            _start.Content = "Запущено";
            _pause.IsEnabled = true;
            _stop.IsEnabled = true;
            _status.Text = "Идёт распознавание. Результат обрабатывается локально на этом компьютере.";
        }
        catch (Exception exception)
        {
            await StopSessionAsync();
            _start.IsEnabled = true;
            _start.Content = "Начать";
            _status.Text = $"Не удалось начать транскрибацию: {exception.Message}";
        }
    }

    private async Task StartCaptureAsync()
    {
        _captureCancellation = new CancellationTokenSource();
        _capture = new WasapiLiveAudioCapture(_microphone.IsChecked == true, _systemAudio.IsChecked == true);
        _capture.CaptureError += exception => Dispatcher.InvokeAsync(() =>
            _status.Text = $"Ошибка захвата аудио: {exception.Message}");
        await _capture.StartAsync();
        var capture = _capture;
        var session = _session!;
        var cancellation = _captureCancellation.Token;
        _captureTask = Task.Run(async () =>
        {
            await foreach (var frame in capture.Frames.ReadAllAsync(cancellation))
            {
                var update = await session.SendAudioAsync(frame, cancellationToken: cancellation);
                await Dispatcher.InvokeAsync(() => ApplyUpdate(update));
            }
        }, cancellation);
    }

    private void ApplyUpdate(LiveTranscriptionUpdate update)
    {
        if (!string.IsNullOrWhiteSpace(update.FinalText))
        {
            AppendFinalText(update.FinalText);
            _partial = "";
        }
        else
        {
            _partial = update.PartialText;
        }
        _transcript.Text = _finalized.ToString() + _partial;
        _transcript.CaretIndex = _transcript.Text.Length;
        _transcript.ScrollToEnd();
    }

    private void AppendFinalText(string text)
    {
        var elapsed = DateTimeOffset.UtcNow - _sessionStartedAt;
        var timestamp = $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        _finalized.Append('[').Append(timestamp).Append("] ").AppendLine(text);
    }

    private async void PauseResume_Click(object sender, RoutedEventArgs e)
    {
        _pause.IsEnabled = false;
        try
        {
            if (_capture is not null)
            {
                await StopCaptureAsync();
                _pause.Content = "Продолжить";
                _status.Text = "Пауза. Сессия распознавания сохранена; новые аудиоданные не поступают.";
            }
            else
            {
                await StartCaptureAsync();
                _pause.Content = "Пауза";
                _status.Text = "Распознавание продолжено.";
            }
        }
        catch (Exception exception)
        {
            _status.Text = $"Не удалось изменить состояние захвата: {exception.Message}";
        }
        finally { _pause.IsEnabled = _session is not null; }
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        _stop.IsEnabled = false;
        await StopSessionAsync();
        _start.IsEnabled = true;
        _start.Content = "Начать";
        _pause.IsEnabled = false;
        _pause.Content = "Пауза";
        _microphone.IsEnabled = true;
        _systemAudio.IsEnabled = true;
        _stop.IsEnabled = false;
        _status.Text = "Транскрибация завершена. Текст остался в этом окне.";
    }

    private async Task StopCaptureAsync()
    {
        var capture = _capture;
        _capture = null;
        // Complete the capture channel first and let every already-written audio frame
        // receive its matching sidecar response before sending live.stop. Cancelling an
        // in-flight JSON-lines request could leave an unread response and desynchronize
        // the request/response stream.
        if (capture is not null) await capture.DisposeAsync();
        if (_captureTask is not null)
        {
            try { await _captureTask; }
            catch (OperationCanceledException) { }
            catch (Exception exception) { _status.Text = $"Ошибка обработки аудиопотока: {exception.Message}"; }
        }
        _captureTask = null;
        _captureCancellation?.Cancel();
        _captureCancellation?.Dispose();
        _captureCancellation = null;
    }

    private async Task StopSessionAsync()
    {
        if (_stopping) return;
        _stopping = true;
        try
        {
            await StopCaptureAsync();
            if (_session is not null)
            {
                var session = _session;
                _session = null;
                try
                {
                    var final = await session.StopAsync();
                    if (!string.IsNullOrWhiteSpace(final))
                    {
                        AppendFinalText(final);
                        _partial = "";
                        _transcript.Text = _finalized.ToString();
                        _transcript.CaretIndex = _transcript.Text.Length;
                        _transcript.ScrollToEnd();
                    }
                }
                catch (Exception exception)
                {
                    _status.Text = $"Не удалось завершить live-сессию: {exception.Message}";
                }
                finally { await session.DisposeAsync(); }
            }
        }
        finally { _stopping = false; }
    }

    private async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closing) return;
        e.Cancel = true;
        _closing = true;
        await StopSessionAsync();
        Close();
    }
}
