using System.IO;
using System.Windows;
using DayBell.Windows.Runtime;

namespace DayBell.Windows;

public partial class MeetingWorkspaceWindow
{
    private async void UploadRecordingWithTracks_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выберите запись встречи",
            Filter = "Записи встреч|*.mkv;*.mp4;*.mov;*.webm;*.mp3;*.wav;*.m4a|Видео|*.mkv;*.mp4;*.mov;*.webm|Аудио|*.mp3;*.wav;*.m4a|Все файлы|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        try
        {
            UploadRecordingButton.IsEnabled = false;
            await EnsureClientAsync();

            var settings = await new LocalAudioProcessingSettingsStore().LoadAsync();
            if (!settings.Enabled)
            {
                await UploadRecordingToServerAsync(dialog.FileName);
                return;
            }

            LocalAudioStreamInspection inspection;
            try
            {
                MediaStatusText.Text = "Читаем список аудиодорожек…";
                var runtime = new LocalAudioRuntimeClient(settings.PythonExecutable);
                inspection = await runtime.InspectAudioStreamsAsync(dialog.FileName);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw new LocalAudioFallbackAllowedException(
                    $"Не удалось прочитать аудиодорожки локальным runtime: {exception.Message}", exception);
            }

            var selectionStore = new LocalAudioStreamSelectionStore();
            var selectionKey = LocalAudioStreamSelectionStore.CreateKey(_meeting.Id, dialog.FileName);
            var previousSelection = await selectionStore.LoadAsync(selectionKey);
            var selectionDialog = new AudioStreamSelectionWindow(inspection, previousSelection)
            {
                Owner = Window.GetWindow(this)
            };
            if (selectionDialog.ShowDialog() != true || selectionDialog.SelectedStreamIndices is null)
            {
                MediaStatusText.Text = "Обработка записи отменена. Файл не отправлялся на сервер.";
                return;
            }

            var selectedStreams = selectionDialog.SelectedStreamIndices.ToArray();
            await selectionStore.SaveAsync(selectionKey, selectedStreams);
            MediaStatusText.Text = selectedStreams.Length == 1
                ? "Обрабатываем выбранную аудиодорожку локально…"
                : $"Объединяем {selectedStreams.Length} аудиодорожки и запускаем локальную обработку…";

            var processor = new LocalAudioRecordingProcessor();
            var outcome = await processor.ProcessAsync(
                _meeting.Id, dialog.FileName, _client!,
                streamIndices: selectedStreams);
            MediaStatusText.Text = outcome.AlreadyCompleted
                ? "Эта запись с выбранными дорожками уже обработана и отправлена в PersonalHub."
                : "Локальная транскрибация отправлена в PersonalHub. Запущен серверный AI-анализ.";
            await RefreshMediaAsync();
        }
        catch (LocalAudioSubmissionPendingException exception)
        {
            // A durable local result must be retried as-is; never upload the source as fallback.
            MediaStatusText.Text = exception.Message;
        }
        catch (LocalAudioFallbackAllowedException exception)
        {
            var answer = System.Windows.MessageBox.Show(
                Window.GetWindow(this),
                exception.Message + Environment.NewLine + Environment.NewLine +
                "Переключиться на обычную серверную обработку и загрузить оригинальную запись?",
                "Локальная обработка недоступна",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (answer == MessageBoxResult.Yes)
            {
                try { await UploadRecordingToServerAsync(dialog.FileName); }
                catch (Exception uploadException)
                {
                    MediaStatusText.Text = $"Не удалось загрузить запись на сервер: {uploadException.Message}";
                }
            }
            else
            {
                MediaStatusText.Text = "Локальная обработка не выполнена. Оригинальная запись не отправлялась.";
            }
        }
        catch (Exception exception)
        {
            MediaStatusText.Text = $"Не удалось обработать запись: {exception.Message}";
        }
        finally { UploadRecordingButton.IsEnabled = true; }
    }
}
