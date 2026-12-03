using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using DayBell.Core.Meetings;
using DayBell.Windows.Sync;
using DayBell.Windows.Runtime;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace DayBell.Windows;

public partial class MeetingWorkspaceWindow : System.Windows.Controls.UserControl
{
    public sealed record VersionChoice(Guid Id, string Label);

    private Meeting _meeting;
    private readonly Action? _onBack;
    private readonly Func<Meeting, Task> _saveMeeting;
    private readonly Action<Guid, string> _startLiveTranscription;
    private Guid? _activeTranscriptionJobId;
    private Guid? _observedIntelligenceJobId;
    private CancellationTokenSource? _intelligenceStreamCts;
    private readonly PersonalHubCredentialStore _credentialStore = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "personalhub.credentials"));
    private const int NotesPageSize = 10;
    private readonly ObservableCollection<WorkspaceNoteItem> _notes = [];
    private readonly List<WorkspaceNoteItem> _allNotes = [];
    private int _notesPage = 1;
    private PersonalHubClient? _client;
    private PersonalHubTranscriptDto? _activeTranscript;
    private string _displayedTranscriptText = "";
    private PersonalHubTranscriptDto[] _allTranscripts = [];
    private PersonalHubIntelligenceDto[] _allAnalyses = [];
    private bool _suppressVersionSelection;
    private PersonalHubTranscriptSpeakerDto[] _transcriptSpeakers = [];
    private PersonalHubSpeakerProfileDto[] _speakerProfiles = [];
    private PersonalHubNoteDto? _selected;
    private PersonalHubIntelligenceDto? _displayedAnalysis;
    private bool _loading;
    private bool _dirty;
    private Guid _saveMutationId = Guid.NewGuid();
    private Guid _linkMutationId = Guid.NewGuid();
    private PersonalHubNoteDto? _pendingCreatedNote;

    public MeetingWorkspaceWindow(
        Meeting meeting, string? meetingTypeName, Action? onBack,
        Func<Meeting, Task> saveMeeting, Action<Guid, string> startLiveTranscription)
    {
        _meeting = meeting;
        _onBack = onBack;
        _saveMeeting = saveMeeting;
        _startLiveTranscription = startLiveTranscription;
        InitializeComponent();
        _loading = true;
        RetainMediaToggle.IsChecked = meeting.RetainMedia;
        _loading = false;
        NotesList.ItemsSource = _notes;
        MeetingTitle.Text = meeting.Title;
        MeetingDetails.Text = $"{meeting.MeetingAt.ToLocalTime():dddd, d MMMM yyyy · HH:mm}" +
            (meetingTypeName is null ? "" : $" · {meetingTypeName}");
        MeetingDescription.Text = meeting.Description;
        Loaded += async (_, _) => await LoadAsync();
        Unloaded += (_, _) =>
        {
            _intelligenceStreamCts?.Cancel();
            _intelligenceStreamCts?.Dispose();
            _intelligenceStreamCts = null;
            _observedIntelligenceJobId = null;
            _client?.Dispose();
            _client = null;
        };
    }

    private void StartLiveTranscription_Click(object sender, RoutedEventArgs e)
    {
        var display = $"{_meeting.MeetingAt.ToLocalTime():dd.MM.yyyy HH:mm} · {_meeting.Title}";
        _startLiveTranscription(_meeting.Id, display);
    }

    private async Task EnsureClientAsync()
    {
        if (_client is not null) return;
        var credentials = await _credentialStore.LoadAsync()
            ?? throw new InvalidOperationException("Сначала подключите PersonalHub в настройках DayBell.");
        _client = new PersonalHubClient(credentials, credentialStore: _credentialStore);
    }

    private async Task LoadAsync()
    {
        try
        {
            _loading = true;
            StatusText.Text = "Загружаем заметки встречи…";
            await EnsureClientAsync();
            var notes = await _client!.GetNotesAsync(_meeting.Id);
            _allNotes.Clear();
            _allNotes.AddRange(notes.Where(x => x.DeletedAt is null).Select(x => new WorkspaceNoteItem(x)));
            _notesPage = 1;
            RefreshNotesPage();
            StatusText.Text = $"Заметок: {_allNotes.Count}";
            ClearEditor();
            await RefreshMediaAsync();
        }
        catch (Exception exception) { StatusText.Text = exception.Message; }
        finally { _loading = false; }
    }

    private void RefreshNotesPage()
    {
        var pageCount = Math.Max(1, (int)Math.Ceiling(_allNotes.Count / (double)NotesPageSize));
        _notesPage = Math.Clamp(_notesPage, 1, pageCount);
        var wasLoading = _loading;
        _loading = true;
        _notes.Clear();
        foreach (var item in _allNotes.Skip((_notesPage - 1) * NotesPageSize).Take(NotesPageSize))
            _notes.Add(item);
        NotesList.SelectedItem = null;
        NotesPageText.Text = $"{_notesPage} / {pageCount}";
        PreviousNotesPageButton.IsEnabled = _notesPage > 1;
        NextNotesPageButton.IsEnabled = _notesPage < pageCount;
        _loading = wasLoading;
    }

    private void PreviousNotesPage_Click(object sender, RoutedEventArgs e)
    {
        if (_notesPage <= 1) return;
        _notesPage--;
        RefreshNotesPage();
    }

    private void NextNotesPage_Click(object sender, RoutedEventArgs e)
    {
        _notesPage++;
        RefreshNotesPage();
    }

    private void NotesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (_dirty)
        {
            var answer = System.Windows.MessageBox.Show(Window.GetWindow(this), "Отбросить несохранённые изменения?", "Несохранённая заметка",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                _loading = true;
                NotesList.SelectedItem = _selected is null ? null : _notes.FirstOrDefault(x => x.Note.Id == _selected.Id);
                _loading = false;
                return;
            }
        }
        if (NotesList.SelectedItem is not WorkspaceNoteItem item) { ClearEditor(); return; }
        SelectNote(item.Note);
    }

    private void SelectNote(PersonalHubNoteDto note)
    {
        _selected = note;
        _dirty = false;
        _saveMutationId = Guid.NewGuid();
        _loading = true;
        EditorHeading.Text = "Редактирование заметки · Markdown";
        NoteTitleBox.Text = note.Title;
        NoteContentBox.Text = note.ContentMarkdown;
        _loading = false;
        NoteTitleBox.IsEnabled = NoteContentBox.IsEnabled = true;
        SaveButton.IsEnabled = DeleteButton.IsEnabled = true;
        StatusText.Text = $"Ревизия {note.Revision} · обновлено {note.UpdatedAt?.ToLocalTime().ToString("g") ?? "—"}";
    }

    private void ClearEditor()
    {
        _selected = null;
        _dirty = false;
        _saveMutationId = Guid.NewGuid();
        _loading = true;
        EditorHeading.Text = "Выберите заметку или создайте новую";
        NoteTitleBox.Clear(); NoteContentBox.Clear();
        _loading = false;
        NoteTitleBox.IsEnabled = NoteContentBox.IsEnabled = false;
        SaveButton.IsEnabled = DeleteButton.IsEnabled = false;
    }

    private void NewNote_Click(object sender, RoutedEventArgs e)
    {
        if (_dirty && System.Windows.MessageBox.Show(Window.GetWindow(this), "Отбросить несохранённые изменения?", "Несохранённая заметка",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _selected = null;
        _dirty = false;
        _saveMutationId = Guid.NewGuid();
        _pendingCreatedNote = null;
        _linkMutationId = Guid.NewGuid();
        NotesList.SelectedItem = null;
        _loading = true;
        EditorHeading.Text = "Новая заметка · Markdown";
        NoteTitleBox.Clear(); NoteContentBox.Clear();
        _loading = false;
        NoteTitleBox.IsEnabled = NoteContentBox.IsEnabled = true;
        SaveButton.IsEnabled = true; DeleteButton.IsEnabled = false;
        NoteTitleBox.Focus();
        StatusText.Text = "Новая заметка будет связана с этой встречей.";
    }

    private void Editor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || !NoteTitleBox.IsEnabled) return;
        _dirty = true;
        _saveMutationId = Guid.NewGuid();
        SaveButton.IsEnabled = true;
    }

    private async void SaveNote_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            _loading = true;
            SaveButton.IsEnabled = false;
            await EnsureClientAsync();
            PersonalHubNoteDto saved;
            if (_selected is null)
            {
                saved = _pendingCreatedNote ?? await _client!.CreateNoteAsync(
                    NoteTitleBox.Text, NoteContentBox.Text, "manual", _saveMutationId);
                if (_pendingCreatedNote is not null &&
                    (saved.Title != NoteTitleBox.Text || saved.ContentMarkdown != NoteContentBox.Text))
                {
                    saved = await _client!.UpdateNoteAsync(saved.Id, NoteTitleBox.Text, NoteContentBox.Text,
                        saved.Revision, _saveMutationId);
                }
                _pendingCreatedNote = saved;
                await _client!.LinkNoteToMeetingAsync(saved.Id, _meeting.Id, _linkMutationId);
                _pendingCreatedNote = null;
                _linkMutationId = Guid.NewGuid();
            }
            else
            {
                saved = await _client!.UpdateNoteAsync(_selected.Id, NoteTitleBox.Text, NoteContentBox.Text,
                    _selected.Revision, _saveMutationId);
            }
            _dirty = false;
            await LoadAsync();
            var noteIndex = _allNotes.FindIndex(x => x.Note.Id == saved.Id);
            if (noteIndex >= 0)
            {
                _notesPage = noteIndex / NotesPageSize + 1;
                RefreshNotesPage();
                var item = _notes.FirstOrDefault(x => x.Note.Id == saved.Id);
                if (item is not null) { NotesList.SelectedItem = item; SelectNote(item.Note); }
            }
            StatusText.Text = "Заметка сохранена.";
        }
        catch (Exception exception) { StatusText.Text = exception.Message; }
        finally { _loading = false; SaveButton.IsEnabled = _selected is not null || NotesList.SelectedItem is null; }
    }

    private async void DeleteNote_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        if (System.Windows.MessageBox.Show(Window.GetWindow(this), "Удалить заметку? Она будет удалена из всех связанных встреч.", "Удаление заметки",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            _loading = true;
            await EnsureClientAsync();
            await _client!.DeleteNoteAsync(_selected.Id, _selected.Revision, Guid.NewGuid());
            await LoadAsync();
            StatusText.Text = "Заметка удалена.";
        }
        catch (Exception exception) { StatusText.Text = exception.Message; }
        finally { _loading = false; }
    }


    private async Task RefreshMediaAsync()
    {
        try
        {
            await EnsureClientAsync();
            MediaStatusText.Text = "Загружаем транскрипции и AI-анализ…";
            _allTranscripts = (await _client!.GetTranscriptsAsync(_meeting.Id))
                .OrderByDescending(x => x.Version).ToArray();
            _allAnalyses = (await _client.GetMeetingIntelligenceAsync(_meeting.Id))
                .OrderByDescending(x => x.Version).ToArray();
            var intelligenceJobs = await _client.GetMeetingIntelligenceJobsAsync(_meeting.Id);
            var activeIntelligenceJob = intelligenceJobs.FirstOrDefault(x =>
                x.Status is "queued" or "running" or "waiting_for_window" or "waiting_for_capacity");

            var latestTranscript = _allTranscripts.FirstOrDefault();
            var latestAnalysis = _allAnalyses.FirstOrDefault();
            var sourceTranscript = latestAnalysis is null
                ? latestTranscript
                : _allTranscripts.FirstOrDefault(x => x.Id == latestAnalysis.TranscriptId) ?? latestTranscript;

            _suppressVersionSelection = true;
            TranscriptVersionPicker.ItemsSource = _allTranscripts
                .Select(x => new VersionChoice(x.Id, $"v{x.Version}")).ToArray();
            TranscriptVersionPicker.DisplayMemberPath = nameof(VersionChoice.Label);
            TranscriptVersionPicker.SelectedValuePath = nameof(VersionChoice.Id);
            TranscriptVersionPicker.SelectedValue = sourceTranscript?.Id;
            TranscriptVersionPicker.IsEnabled = _allTranscripts.Length > 0;
            DeleteTranscriptButton.IsEnabled = sourceTranscript is not null;

            AnalysisVersionPicker.ItemsSource = _allAnalyses
                .Select(x => new VersionChoice(x.Id, $"v{x.Version}")).ToArray();
            AnalysisVersionPicker.DisplayMemberPath = nameof(VersionChoice.Label);
            AnalysisVersionPicker.SelectedValuePath = nameof(VersionChoice.Id);
            AnalysisVersionPicker.SelectedValue = latestAnalysis?.Id;
            AnalysisVersionPicker.IsEnabled = _allAnalyses.Length > 0;
            DeleteAnalysisButton.IsEnabled = latestAnalysis is not null;
            _suppressVersionSelection = false;

            _speakerProfiles = await _client.GetSpeakerProfilesAsync();
            await LoadTranscriptVersionAsync(sourceTranscript);
            ApplyAnalysisVersion(latestAnalysis);
            AnalyzeButton.IsEnabled = latestTranscript is not null;

            if (activeIntelligenceJob is not null)
            {
                var stage = activeIntelligenceJob.StageMessage ?? activeIntelligenceJob.Stage ?? activeIntelligenceJob.Status;
                MediaStatusText.Text = $"AI-анализ на сервере: {stage} · {activeIntelligenceJob.Progress}%";
                ObserveIntelligenceJob(activeIntelligenceJob.Id);
            }
            else
            {
                var latestJob = intelligenceJobs.FirstOrDefault();
                MediaStatusText.Text = latestJob?.Status switch
                {
                    "failed" => $"Последний AI-анализ завершился с ошибкой: {latestJob.ErrorMessage ?? latestJob.ErrorCode ?? "неизвестная ошибка"}",
                    "cancelled" => "Последний AI-анализ отменён.",
                    _ => $"Транскрипций: {_allTranscripts.Length} · версий AI-анализа: {_allAnalyses.Length}"
                };
            }
        }
        catch (Exception exception)
        {
            _displayedAnalysis = null;
            _displayedTranscriptText = "";
            TranscriptTextBlock.Text = "";
            ExportAnalysisButton.IsEnabled = false;
            MediaStatusText.Text = $"Не удалось загрузить материалы: {exception.Message}";
            AnalyzeButton.IsEnabled = false;
        }
    }

    private async void TranscriptVersionPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressVersionSelection || TranscriptVersionPicker.SelectedValue is not Guid transcriptId)
            return;
        var transcript = _allTranscripts.FirstOrDefault(x => x.Id == transcriptId);
        if (transcript is null) return;
        try { await LoadTranscriptVersionAsync(transcript); }
        catch (Exception exception) { MediaStatusText.Text = $"Не удалось загрузить транскрипцию: {exception.Message}"; }
    }

    private async Task LoadTranscriptVersionAsync(PersonalHubTranscriptDto? transcript)
    {
        _activeTranscript = transcript;
        DeleteTranscriptButton.IsEnabled = transcript is not null;
        TranscriptInfoText.Text = transcript is null
            ? "Транскрипция пока отсутствует."
            : $"{transcript.Provider} / {transcript.Model}" +
              (string.IsNullOrWhiteSpace(transcript.Language) ? "" : $" · {transcript.Language}");

        _transcriptSpeakers = transcript is null
            ? []
            : await _client!.GetTranscriptSpeakersAsync(transcript.Id);
        TranscriptSpeakerPicker.ItemsSource = _transcriptSpeakers;
        TranscriptSpeakerPicker.SelectedIndex = _transcriptSpeakers.Length > 0 ? 0 : -1;
        SpeakerProfilePicker.ItemsSource = _speakerProfiles;
        SpeakerProfilePicker.SelectedIndex = -1;
        SpeakerNameBox.Text = "";
        CreateSpeakerProfileButton.IsEnabled = _transcriptSpeakers.Length > 0;
        AddSpeakerSampleButton.IsEnabled = _transcriptSpeakers.Length > 0 && _speakerProfiles.Length > 0;
        SpeakerProfileStatus.Text = _transcriptSpeakers.Length == 0
            ? "Для этой транскрипции нет выделенных говорящих."
            : "Выбери спикера, затем создай профиль или добавь образец к существующему.";

        var segments = transcript is null
            ? Array.Empty<PersonalHubTranscriptSegmentDto>()
            : await _client!.GetTranscriptSegmentsAsync(transcript.Id);
        _displayedTranscriptText = TranscriptTextFormatter.Format(transcript?.FullText ?? "", segments);
        TranscriptTextBlock.Text = _displayedTranscriptText;
        ExportAnalysisButton.IsEnabled = !string.IsNullOrWhiteSpace(_displayedTranscriptText) || _displayedAnalysis is not null;
    }

    private void AnalysisVersionPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressVersionSelection || AnalysisVersionPicker.SelectedValue is not Guid analysisId)
            return;
        ApplyAnalysisVersion(_allAnalyses.FirstOrDefault(x => x.Id == analysisId));
    }

    private async void DeleteTranscript_Click(object sender, RoutedEventArgs e)
    {
        if (TranscriptVersionPicker.SelectedValue is not Guid transcriptId)
            return;
        var transcript = _allTranscripts.FirstOrDefault(item => item.Id == transcriptId);
        if (transcript is null) return;

        var linkedAnalyses = _allAnalyses.Count(item => item.TranscriptId == transcriptId);
        var warning = linkedAnalyses > 0
            ? $" Вместе с ней будут удалены связанные AI-результаты: {linkedAnalyses}."
            : string.Empty;
        var answer = System.Windows.MessageBox.Show(
            Window.GetWindow(this),
            $"Удалить транскрипцию версии v{transcript.Version}? Это действие нельзя отменить.{warning}",
            "Удаление транскрипции",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        try
        {
            DeleteTranscriptButton.IsEnabled = false;
            await EnsureClientAsync();
            var result = await _client!.DeleteTranscriptAsync(transcriptId);
            MediaStatusText.Text = result.DeletedAnalysisCount > 0
                ? $"Транскрипция v{transcript.Version} и связанные AI-результаты удалены."
                : $"Транскрипция v{transcript.Version} удалена.";
            await RefreshMediaAsync();
        }
        catch (Exception exception)
        {
            MediaStatusText.Text = $"Не удалось удалить транскрипцию: {exception.Message}";
            DeleteTranscriptButton.IsEnabled = _activeTranscript is not null;
        }
    }

    private async void DeleteAnalysis_Click(object sender, RoutedEventArgs e)
    {
        if (AnalysisVersionPicker.SelectedValue is not Guid analysisId)
            return;
        var analysis = _allAnalyses.FirstOrDefault(item => item.Id == analysisId);
        if (analysis is null) return;

        var answer = System.Windows.MessageBox.Show(
            Window.GetWindow(this),
            $"Удалить AI-результат версии v{analysis.Version}? Транскрипция останется без изменений. Это действие нельзя отменить.",
            "Удаление AI-результата",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        try
        {
            DeleteAnalysisButton.IsEnabled = false;
            await EnsureClientAsync();
            await _client!.DeleteMeetingIntelligenceAsync(analysisId);
            MediaStatusText.Text = $"AI-результат v{analysis.Version} удалён.";
            await RefreshMediaAsync();
        }
        catch (Exception exception)
        {
            MediaStatusText.Text = $"Не удалось удалить AI-результат: {exception.Message}";
            DeleteAnalysisButton.IsEnabled = _displayedAnalysis is not null;
        }
    }

    private void ApplyAnalysisVersion(PersonalHubIntelligenceDto? analysis)
    {
        _displayedAnalysis = analysis;
        DeleteAnalysisButton.IsEnabled = analysis is not null;
        AnalysisText.Text = analysis is null ? "AI-анализ ещё не создан." : BuildAnalysisText(analysis);
        ExportAnalysisButton.IsEnabled = !string.IsNullOrWhiteSpace(_displayedTranscriptText) || analysis is not null;
    }

    private void ObserveIntelligenceJob(Guid jobId)
    {
        if (_observedIntelligenceJobId == jobId) return;
        _intelligenceStreamCts?.Cancel();
        _intelligenceStreamCts?.Dispose();
        var cancellation = new CancellationTokenSource();
        _intelligenceStreamCts = cancellation;
        _observedIntelligenceJobId = jobId;
        _ = ObserveIntelligenceJobAsync(jobId, cancellation.Token);
    }

    private async Task ObserveIntelligenceJobAsync(Guid jobId, CancellationToken cancellationToken)
    {
        try
        {
            await _client!.StreamMediaJobAsync(jobId, 0, async (_, eventType, payload) =>
            {
                var status = payload.TryGetProperty("status", out var statusElement)
                    ? statusElement.GetString() : eventType;
                var progress = payload.TryGetProperty("progress", out var progressElement)
                    && progressElement.TryGetInt32(out var value) ? value : 0;
                var stage = payload.TryGetProperty("message", out var messageElement)
                    ? messageElement.GetString()
                    : payload.TryGetProperty("stage", out var stageElement) ? stageElement.GetString() : null;
                await Dispatcher.InvokeAsync(() =>
                {
                    MediaStatusText.Text = $"AI-анализ на сервере: {stage ?? status ?? "обработка"} · {progress}%";
                }).Task;
            }, cancellationToken);

            var finalJob = await _client.GetMediaJobAsync(jobId, cancellationToken);
            await Dispatcher.InvokeAsync(() =>
            {
                MediaStatusText.Text = finalJob.Status switch
                {
                    "completed" => "AI-анализ завершён. Обновляем материалы встречи…",
                    "failed" => $"AI-анализ завершился с ошибкой: {finalJob.ErrorMessage ?? finalJob.ErrorCode ?? "неизвестная ошибка"}",
                    "cancelled" => "AI-анализ отменён.",
                    _ => $"AI-анализ на сервере: {finalJob.Status} · {finalJob.Progress}%"
                };
            }).Task;
            if (finalJob.Status == "completed")
                await Dispatcher.InvokeAsync(() => RefreshMediaAsync()).Task.Unwrap();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                MediaStatusText.Text = $"Не удалось получить обновления AI-анализа: {exception.Message}";
            }).Task;
        }
        finally
        {
            if (_observedIntelligenceJobId == jobId)
            {
                _observedIntelligenceJobId = null;
                _intelligenceStreamCts?.Dispose();
                _intelligenceStreamCts = null;
            }
        }
    }

    private void TranscriptSpeakerPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        AddSpeakerSampleButton.IsEnabled = TranscriptSpeakerPicker.SelectedItem is PersonalHubTranscriptSpeakerDto
            && _speakerProfiles.Length > 0;
        CreateSpeakerProfileButton.IsEnabled = TranscriptSpeakerPicker.SelectedItem is PersonalHubTranscriptSpeakerDto;
    }

    private async void CreateSpeakerProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTranscript is null || TranscriptSpeakerPicker.SelectedItem is not PersonalHubTranscriptSpeakerDto speaker)
            return;
        var name = SpeakerNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            SpeakerProfileStatus.Text = "Введи имя человека.";
            return;
        }
        try
        {
            CreateSpeakerProfileButton.IsEnabled = false;
            await EnsureClientAsync();
            await _client!.AssignTranscriptSpeakerAsync(_activeTranscript.Id, speaker.Id, name);
            SpeakerProfileStatus.Text = $"Голосовой профиль «{name}» создан.";
            await RefreshMediaAsync();
        }
        catch (Exception exception) { SpeakerProfileStatus.Text = $"Не удалось создать профиль: {exception.Message}"; }
        finally { CreateSpeakerProfileButton.IsEnabled = TranscriptSpeakerPicker.SelectedItem is PersonalHubTranscriptSpeakerDto; }
    }

    private async void AddSpeakerSample_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTranscript is null
            || TranscriptSpeakerPicker.SelectedItem is not PersonalHubTranscriptSpeakerDto speaker
            || SpeakerProfilePicker.SelectedItem is not PersonalHubSpeakerProfileDto profile)
        {
            SpeakerProfileStatus.Text = "Выбери спикера и существующий профиль.";
            return;
        }
        try
        {
            AddSpeakerSampleButton.IsEnabled = false;
            await EnsureClientAsync();
            await _client!.AssignTranscriptSpeakerAsync(_activeTranscript.Id, speaker.Id, profileId: profile.Id);
            SpeakerProfileStatus.Text = $"Голос добавлен в профиль «{profile.Name}».";
            await RefreshMediaAsync();
        }
        catch (Exception exception) { SpeakerProfileStatus.Text = $"Не удалось добавить образец: {exception.Message}"; }
        finally { AddSpeakerSampleButton.IsEnabled = TranscriptSpeakerPicker.SelectedItem is PersonalHubTranscriptSpeakerDto
            && _speakerProfiles.Length > 0; }
    }

    private static string BuildAnalysisText(PersonalHubIntelligenceDto analysis)
    {
        var output = new StringBuilder();
        AppendGroup(output, "Темы", analysis.Topics);
        AppendGroup(output, "Решения", analysis.Decisions);
        AppendGroup(output, "Открытые вопросы", analysis.OpenQuestions);
        AppendGroup(output, "Предложения задач", analysis.ActionItems);
        return output.ToString().TrimEnd();
    }

    private async void ExportAnalysis_Click(object sender, RoutedEventArgs e)
    {
        var transcriptText = _displayedTranscriptText.Trim();
        if (string.IsNullOrWhiteSpace(transcriptText) && _displayedAnalysis is null) return;

        var dialog = new SaveFileDialog
        {
            Title = "Выгрузить транскрипцию и AI-анализ встречи",
            Filter = "Текстовые файлы (*.txt)|*.txt",
            DefaultExt = ".txt",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = $"{MakeSafeFileName(_meeting.Title)}.txt"
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        try
        {
            var output = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(transcriptText))
            {
                output.AppendLine("ТРАНСКРИПЦИЯ");
                output.AppendLine();
                output.AppendLine(transcriptText);
            }

            if (_displayedAnalysis is not null)
            {
                if (output.Length > 0) output.AppendLine().AppendLine(new string('—', 48)).AppendLine();
                output.AppendLine("AI-АНАЛИЗ");
                output.AppendLine();
                output.Append(BuildAnalysisText(_displayedAnalysis));
            }

            await File.WriteAllTextAsync(dialog.FileName, output.ToString().TrimEnd(), new UTF8Encoding(false));
            MediaStatusText.Text = $"Транскрипция и AI-анализ сохранены: {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception exception)
        {
            MediaStatusText.Text = $"Не удалось выгрузить материалы встречи: {exception.Message}";
        }
    }

    private static string MakeSafeFileName(string title)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var safe = new string((string.IsNullOrWhiteSpace(title) ? "Встреча" : title)
            .Select(character => invalid.Contains(character) || char.IsControl(character) ? '_' : character)
            .ToArray()).Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(safe) ? "Встреча" : safe;
    }

    private static void AppendGroup(StringBuilder output, string title, JsonElement items)
    {
        if (items.ValueKind != JsonValueKind.Array) return;
        output.AppendLine();
        output.AppendLine(title);
        if (items.GetArrayLength() == 0)
        {
            output.AppendLine("—");
            return;
        }
        foreach (var item in items.EnumerateArray())
        {
            output.AppendLine($"• {(item.TryGetProperty("title", out var name) ? name.GetString() : "Без названия")}");
            if (item.TryGetProperty("detail", out var detail)) output.AppendLine(detail.GetString());
            var metadata = new List<string>();
            if (item.TryGetProperty("owner", out var owner) && owner.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(owner.GetString()))
                metadata.Add($"Ответственный: {owner.GetString()}");
            if (item.TryGetProperty("due_date", out var due) && due.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(due.GetString()))
                metadata.Add($"Срок: {due.GetString()}");
            if (metadata.Count > 0) output.AppendLine(string.Join(" · ", metadata));
        }
    }


    private async void RetainMedia_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || RetainMediaToggle.IsChecked is null) return;
        var retain = RetainMediaToggle.IsChecked == true;
        if (_meeting.RetainMedia == retain) return;
        RetainMediaToggle.IsEnabled = false;
        try
        {
            var updated = _meeting with { RetainMedia = retain };
            await _saveMeeting(updated);
            _meeting = updated;
            MediaStatusText.Text = retain
                ? "Оригинал записи будет сохранён на сервере после распознавания."
                : "Оригинал записи будет удалён с сервера после успешного распознавания.";
        }
        catch (Exception exception)
        {
            _loading = true;
            RetainMediaToggle.IsChecked = _meeting.RetainMedia;
            _loading = false;
            MediaStatusText.Text = $"Не удалось сохранить настройку записи: {exception.Message}";
        }
        finally { RetainMediaToggle.IsEnabled = true; }
    }

    private async void UploadRecording_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выберите запись встречи",
            Filter = "Материалы встречи|*.mkv;*.mp4;*.mov;*.webm;*.mp3;*.wav;*.m4a;*.aac;*.flac;*.ogg;*.txt;*.md;*.srt;*.vtt|Записи|*.mkv;*.mp4;*.mov;*.webm;*.mp3;*.wav;*.m4a;*.aac;*.flac;*.ogg|Текстовые транскрипты|*.txt;*.md;*.srt;*.vtt|Все файлы|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        string? temporaryAudioPath = null;
        try
        {
            UploadRecordingButton.IsEnabled = false;
            await EnsureClientAsync();

            // Text imports are already transcripts: always send them to PersonalHub.
            // Local GPU processing is only for source audio/video recordings.
            if (IsTranscriptFile(dialog.FileName))
            {
                await ImportTranscriptFileAsync(dialog.FileName);
                return;
            }

            IReadOnlyList<VideoAudioTrack>? selectedVideoTracks = null;
            IReadOnlyList<int>? selectedStreamIndices = null;
            if (VideoAudioTrackExtractor.IsVideoFile(dialog.FileName))
            {
                MediaStatusText.Text = "Анализируем аудиодорожки видео…";
                var tracks = await VideoAudioTrackExtractor.GetAudioTracksAsync(dialog.FileName);
                if (tracks.Count == 0)
                    throw new InvalidOperationException("В выбранном видео не найдено аудиодорожек.");

                var selector = new VideoAudioTrackSelectorWindow(dialog.FileName, tracks)
                {
                    Owner = Window.GetWindow(this)
                };
                if (selector.ShowDialog() != true) return;

                selectedVideoTracks = selector.SelectedTracks;
                selectedStreamIndices = selectedVideoTracks.Select(track => track.StreamIndex).ToArray();
            }

            var localSettings = await new LocalAudioProcessingSettingsStore().LoadAsync();
            if (localSettings.Enabled)
            {
                MediaStatusText.Text = "Обрабатываем запись локально: Whisper, диаризация и идентификация говорящих…";
                try
                {
                    // Process the original source and selected stream indices. This keeps
                    // the job fingerprint stable across retries and avoids a temporary
                    // mixed WAV becoming the durable source identity.
                    var outcome = await new LocalAudioRecordingProcessor().ProcessAsync(
                        _meeting.Id, dialog.FileName, _client!,
                        streamIndices: selectedStreamIndices);

                    await RefreshMediaAsync();
                    if (outcome.AlreadyCompleted)
                    {
                        MediaStatusText.Text = "Эта запись уже была обработана локально.";
                        return;
                    }

                    if (outcome.IntelligenceJobId is { } intelligenceJobId)
                    {
                        MediaStatusText.Text = "Локальная обработка завершена. AI-анализ выполняется на сервере…";
                        ObserveIntelligenceJob(intelligenceJobId);
                    }
                    else
                    {
                        MediaStatusText.Text = "Локальная обработка завершена. Транскрипция добавлена к встрече.";
                    }
                    return;
                }
                catch (LocalAudioSubmissionPendingException exception)
                {
                    // The transcript is already durable locally. Never upload the
                    // original recording as a fallback after this point.
                    MediaStatusText.Text = exception.Message;
                    return;
                }
                catch (LocalAudioFallbackAllowedException exception)
                {
                    var answer = System.Windows.MessageBox.Show(
                        Window.GetWindow(this),
                        $"{exception.Message}\n\nОтправить оригинальную запись в PersonalHub для серверной обработки?",
                        "Локальная обработка недоступна",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);
                    if (answer != MessageBoxResult.Yes)
                    {
                        MediaStatusText.Text = "Локальная обработка не выполнена. Запись не отправлена на сервер.";
                        return;
                    }
                }
            }

            // Server route (local mode disabled or the user explicitly accepted
            // fallback). For video, keep the existing FFmpeg track-mix upload path.
            var uploadPath = dialog.FileName;
            if (selectedVideoTracks is not null)
            {
                MediaStatusText.Text = "Извлекаем выбранные аудиодорожки…";
                temporaryAudioPath = await VideoAudioTrackExtractor.ExtractAndMixAsync(
                    dialog.FileName, selectedVideoTracks);
                uploadPath = temporaryAudioPath;
            }

            // Persist the uploaded asset id beside the original source file. A retry
            // after a network/UI failure reuses the same asset and idempotency key.
            var sourceInfo = new FileInfo(dialog.FileName);
            var assetMarkerPath = dialog.FileName + ".daybell-asset";
            Guid assetId;
            var markerParts = File.Exists(assetMarkerPath)
                ? (await File.ReadAllTextAsync(assetMarkerPath)).Split('|')
                : [];
            if (markerParts.Length == 3 &&
                long.TryParse(markerParts[1], out var savedLength) &&
                long.TryParse(markerParts[2], out var savedWriteTicks) &&
                savedLength == sourceInfo.Length && savedWriteTicks == sourceInfo.LastWriteTimeUtc.Ticks &&
                Guid.TryParse(markerParts[0], out var savedAssetId))
            {
                assetId = savedAssetId;
                MediaStatusText.Text = $"Повторно используем ранее загруженный материал {assetId}…";
            }
            else
            {
                MediaStatusText.Text = $"Отправляем аудио «{Path.GetFileName(dialog.FileName)}» на PersonalHub…";
                var uploaded = await _client!.UploadMeetingAssetAsync(_meeting.Id, uploadPath);
                if (!uploaded.TryGetProperty("id", out var assetElement))
                    throw new InvalidOperationException("PersonalHub не вернул идентификатор загруженной записи.");
                if (!Guid.TryParse(assetElement.GetString(), out assetId))
                    throw new InvalidOperationException("PersonalHub вернул некорректный идентификатор загруженной записи.");
                await File.WriteAllTextAsync(assetMarkerPath,
                    $"{assetId}|{sourceInfo.Length}|{sourceInfo.LastWriteTimeUtc.Ticks}");
            }
            MediaStatusText.Text = "Аудио загружено. Ставим распознавание в очередь…";
            var queued = await _client.EnqueueTranscriptionAsync(assetId, assetId);
            if (!queued.TryGetProperty("job_id", out var jobElement) || !Guid.TryParse(jobElement.GetString(), out var jobId))
                throw new InvalidOperationException("PersonalHub не вернул идентификатор задачи распознавания.");
            _activeTranscriptionJobId = jobId;
            await WaitForTranscriptionAsync(jobId);
        }
        catch (OperationCanceledException) { MediaStatusText.Text = "Загрузка записи отменена."; }
        catch (Exception exception)
        {
            MediaStatusText.Text = $"Не удалось обработать запись: {exception.Message}";
        }
        finally
        {
            if (temporaryAudioPath is not null)
            {
                try { File.Delete(temporaryAudioPath); } catch { }
            }
            UploadRecordingButton.IsEnabled = true;
        }
    }

    private static bool IsTranscriptFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".txt" or ".md" or ".srt" or ".vtt";

    private async Task ImportTranscriptFileAsync(string path)
    {
        MediaStatusText.Text = $"Читаем готовую транскрипцию «{Path.GetFileName(path)}»…";
        var text = await File.ReadAllTextAsync(path, Encoding.UTF8);
        text = NormalizeImportedTranscript(text, Path.GetExtension(path));
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("В выбранном файле не найден текст транскрипции.");
        if (text.Length > 2_000_000)
            throw new InvalidOperationException("Размер транскрипции превышает допустимые 2 000 000 символов.");

        MediaStatusText.Text = "Отправляем готовую транскрипцию в PersonalHub…";
        var request = new PersonalHubLocalProcessingResultRequest(
            1,
            $"transcript-import-{Guid.NewGuid():N}",
            Guid.NewGuid(),
            "external-transcript-import",
            "1",
            null,
            text,
            null,
            [],
            [],
            []);
        var result = await _client!.SubmitLocalProcessingResultAsync(_meeting.Id, request);
        await RefreshMediaAsync();
        if (result.IntelligenceJobId is { } jobId)
        {
            MediaStatusText.Text = "Готовая транскрипция сохранена. AI-анализ поставлен в очередь на сервере…";
            ObserveIntelligenceJob(jobId);
        }
        else
        {
            MediaStatusText.Text = "Готовая транскрипция сохранена в материалах встречи.";
        }
    }

    private static string NormalizeImportedTranscript(string content, string extension)
    {
        content = content.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        if (extension.Equals(".srt", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".vtt", StringComparison.OrdinalIgnoreCase))
        {
            var lines = content.Split('\n');
            var output = new List<string>();
            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index].Trim();
                if (line.Length == 0 || line.Equals("WEBVTT", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("NOTE ", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("STYLE", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("REGION", StringComparison.OrdinalIgnoreCase)
                    || Regex.IsMatch(line, @"^\s*(?:\d{2}:)?\d{2}:\d{2}[,.]\d{3}\s+-->"))
                    continue;
                if (Regex.IsMatch(line, @"^\d+$") && index + 1 < lines.Length
                    && Regex.IsMatch(lines[index + 1], @"^\s*(?:\d{2}:)?\d{2}:\d{2}[,.]\d{3}\s+-->"))
                    continue;
                line = Regex.Replace(line, @"</?(?:i|b|u|c(?:\.[^ >]+)?|v(?:\s+[^>]*)?)>", "", RegexOptions.IgnoreCase);
                if (!string.IsNullOrWhiteSpace(line)) output.Add(line);
            }
            content = string.Join(Environment.NewLine, output);
        }
        return content.Trim();
    }

    private async Task WaitForTranscriptionAsync(Guid jobId)
    {
        MediaStatusText.Text = "Распознавание выполняется на сервере…";
        for (var attempt = 0; attempt < 300; attempt++)
        {
            var job = await _client!.GetMediaJobAsync(jobId);
            MediaStatusText.Text = $"Распознавание на сервере: {job.Status} · {job.Progress}%";
            if (job.Status == "completed")
            {
                _activeTranscriptionJobId = null;
                await RefreshMediaAsync();
                MediaStatusText.Text = "Распознавание завершено. Транскрипция добавлена к встрече.";
                return;
            }
            if (job.Status is "failed" or "cancelled")
            {
                _activeTranscriptionJobId = null;
                throw new InvalidOperationException(job.ErrorMessage ?? $"Задача завершилась со статусом {job.Status}.");
            }
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
        MediaStatusText.Text = "Распознавание всё ещё выполняется на сервере. Нажмите «Обновить», чтобы проверить результат позже.";
    }

    private async void RefreshMedia_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTranscriptionJobId is { } jobId)
        {
            try { await WaitForTranscriptionAsync(jobId); }
            catch (Exception exception) { MediaStatusText.Text = $"Ошибка распознавания: {exception.Message}"; }
        }
        else await RefreshMediaAsync();
    }

    private async void Analyze_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await EnsureClientAsync();
            var transcripts = await _client!.GetTranscriptsAsync(_meeting.Id);
            var transcript = transcripts.OrderByDescending(x => x.Version).FirstOrDefault();
            if (transcript is null)
            {
                MediaStatusText.Text = "Сначала дождитесь полной транскрипции встречи.";
                return;
            }
            AnalyzeButton.IsEnabled = false;
            MediaStatusText.Text = "Отправляем задачу анализа на сервер…";
            var queued = await _client.EnqueueMeetingIntelligenceAsync(transcript.Id, Guid.NewGuid());
            if (!queued.TryGetProperty("job_id", out var jobIdElement) || !Guid.TryParse(jobIdElement.GetString(), out var jobId))
                throw new InvalidOperationException("Сервер не вернул идентификатор фоновой задачи.");
            // The server reuses an in-flight automatic analysis. A new job is created
            // only when the user explicitly requests a rerun after the previous one.
            ObserveIntelligenceJob(jobId);
        }
        catch (Exception exception)
        {
            MediaStatusText.Text = $"Не удалось выполнить AI-анализ: {exception.Message}";
        }
        finally { AnalyzeButton.IsEnabled = true; }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => _onBack?.Invoke();

    private sealed class WorkspaceNoteItem(PersonalHubNoteDto note)
    {
        public PersonalHubNoteDto Note { get; } = note;
        public string DisplayTitle => string.IsNullOrWhiteSpace(Note.Title) ? "Без названия" : Note.Title;
    }
}
