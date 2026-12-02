using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using DayBell.Core.Meetings;
using DayBell.Windows.Sync;
using DayBell.Windows.Runtime;

namespace DayBell.Windows;

public partial class MeetingWorkspaceWindow : System.Windows.Controls.UserControl
{
    private Meeting _meeting;
    private readonly Action? _onBack;
    private readonly Func<Meeting, Task> _saveMeeting;
    private Guid? _activeTranscriptionJobId;
    private Guid? _observedIntelligenceJobId;
    private CancellationTokenSource? _intelligenceStreamCts;
    private readonly PersonalHubCredentialStore _credentialStore = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "personalhub.credentials"));
    private const int NotesPageSize = 10;
    private readonly ObservableCollection<WorkspaceNoteItem> _notes = [];
    private readonly List<WorkspaceNoteItem> _allNotes = [];
    private readonly ObservableCollection<PersonalHubTranscriptSegmentDto> _transcriptSegments = [];
    private readonly List<PersonalHubTranscriptSegmentDto> _allTranscriptSegments = [];
    private int _notesPage = 1;
    private PersonalHubClient? _client;
    private PersonalHubTranscriptDto? _activeTranscript;
    private PersonalHubTranscriptSpeakerDto[] _transcriptSpeakers = [];
    private PersonalHubSpeakerProfileDto[] _speakerProfiles = [];
    private PersonalHubNoteDto? _selected;
    private string? _shortenedTranscript;
    private bool _loading;
    private bool _dirty;
    private Guid _saveMutationId = Guid.NewGuid();
    private Guid _linkMutationId = Guid.NewGuid();
    private PersonalHubNoteDto? _pendingCreatedNote;

    public MeetingWorkspaceWindow(Meeting meeting, string? meetingTypeName, Action? onBack, Func<Meeting, Task> saveMeeting)
    {
        _meeting = meeting;
        _onBack = onBack;
        _saveMeeting = saveMeeting;
        InitializeComponent();
        _loading = true;
        RetainMediaToggle.IsChecked = meeting.RetainMedia;
        _loading = false;
        NotesList.ItemsSource = _notes;
        TranscriptSegmentsList.ItemsSource = _transcriptSegments;
        MeetingTitle.Text = meeting.Title;
        MeetingDetails.Text = $"{meeting.MeetingAt.ToLocalTime():dddd, d MMMM yyyy · HH:mm}" +
            (meetingTypeName is null ? "" : $" · {meetingTypeName}");
        MeetingDescription.Text = meeting.Description;
        Loaded += async (_, _) =>
        {
            UpdateTranscriptCardHeight();
            await LoadAsync();
        };
        SizeChanged += (_, _) => UpdateTranscriptCardHeight();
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
            var transcripts = await _client!.GetTranscriptsAsync(_meeting.Id);
            var analyses = await _client.GetMeetingIntelligenceAsync(_meeting.Id);
            var intelligenceJobs = await _client.GetMeetingIntelligenceJobsAsync(_meeting.Id);
            var activeIntelligenceJob = intelligenceJobs.FirstOrDefault(x =>
                x.Status is "queued" or "running" or "waiting_for_window" or "waiting_for_capacity");
            var latestTranscript = transcripts.OrderByDescending(x => x.Version).FirstOrDefault();
            var latestAnalysis = analyses.OrderByDescending(x => x.Version).FirstOrDefault();
            var sourceTranscript = latestAnalysis is null
                ? latestTranscript
                : transcripts.FirstOrDefault(x => x.Id == latestAnalysis.TranscriptId) ?? latestTranscript;
            var sourceAnalysis = sourceTranscript is null
                ? null
                : analyses.Where(x => x.TranscriptId == sourceTranscript.Id)
                    .OrderByDescending(x => x.Version).FirstOrDefault();
            _shortenedTranscript = sourceAnalysis?.ShortenedText;
            TranscriptInfoText.Text = sourceTranscript is null
                ? "Транскрипция пока отсутствует."
                : $"Транскрипция v{sourceTranscript.Version} · {sourceTranscript.Provider} / {sourceTranscript.Model}" +
                  (string.IsNullOrWhiteSpace(sourceTranscript.Language) ? "" : $" · {sourceTranscript.Language}") +
                  (sourceTranscript.Id != latestTranscript?.Id ? " · источник текущего AI-анализа" : "");
            _activeTranscript = sourceTranscript;
            _transcriptSpeakers = sourceTranscript is null
                ? []
                : await _client.GetTranscriptSpeakersAsync(sourceTranscript.Id);
            _speakerProfiles = await _client.GetSpeakerProfilesAsync();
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
            var segments = sourceTranscript is null
                ? Array.Empty<PersonalHubTranscriptSegmentDto>()
                : await _client.GetTranscriptSegmentsAsync(sourceTranscript.Id);
            _allTranscriptSegments.Clear();
            _allTranscriptSegments.AddRange(segments.OrderBy(x => x.Sequence));
            _transcriptSegments.Clear();
            foreach (var segment in _allTranscriptSegments)
                _transcriptSegments.Add(segment);
            TranscriptSegmentsList.SelectedItem = null;
            TranscriptSegmentsList.Visibility = Visibility.Visible;
            ShortTranscriptText.Text = _shortenedTranscript ?? "";
            ShortTranscriptText.Visibility = Visibility.Collapsed;
            FullTranscriptButton.IsEnabled = sourceTranscript is not null;
            ShortTranscriptButton.IsEnabled = !string.IsNullOrWhiteSpace(_shortenedTranscript);
            EvidenceButtonsPanel.Children.Clear();
            if (latestAnalysis is null)
            {
                SummaryText.Text = "Суммаризация появится после AI-анализа записи встречи.";
                AnalysisText.Text = "AI-анализ ещё не создан.";
                AnalyzeButton.IsEnabled = latestTranscript is not null;
            }
            else
            {
                SummaryText.Text = string.Join(Environment.NewLine + Environment.NewLine,
                    new[] { latestAnalysis.SummaryShort, latestAnalysis.SummaryDetailed }
                        .Where(x => !string.IsNullOrWhiteSpace(x)));
                var output = new StringBuilder();
                output.AppendLine($"Анализ v{latestAnalysis.Version}");
                AppendGroup(output, "Темы", latestAnalysis.Topics);
                AppendGroup(output, "Решения", latestAnalysis.Decisions);
                AppendGroup(output, "Открытые вопросы", latestAnalysis.OpenQuestions);
                AppendGroup(output, "Предложения задач", latestAnalysis.ActionItems);
                AddEvidenceButtons("Темы", latestAnalysis.Topics);
                AddEvidenceButtons("Решения", latestAnalysis.Decisions);
                AddEvidenceButtons("Открытые вопросы", latestAnalysis.OpenQuestions);
                AddEvidenceButtons("Предложения задач", latestAnalysis.ActionItems);
                AnalysisText.Text = output.ToString();
                AnalyzeButton.IsEnabled = latestTranscript is not null;
            }
            AiSummaryPanel.Visibility = ShowAiSummaryToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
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
                    _ => $"Транскрипций: {transcripts.Length} · версий AI-анализа: {analyses.Length}"
                };
            }
        }
        catch (Exception exception)
        {
            MediaStatusText.Text = $"Не удалось загрузить материалы: {exception.Message}";
            AnalyzeButton.IsEnabled = false;
        }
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

    private void UpdateTranscriptCardHeight()
    {
        if (TranscriptCard is null || ActualHeight <= 0) return;
        TranscriptCard.Height = Math.Max(240, ActualHeight * 0.75);
    }

    private void ShowAiSummary_Changed(object sender, RoutedEventArgs e)
    {
        if (AiSummaryPanel is not null)
            AiSummaryPanel.Visibility = ShowAiSummaryToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FullTranscript_Click(object sender, RoutedEventArgs e)
    {
        TranscriptSegmentsList.Visibility = Visibility.Visible;
        ShortTranscriptText.Visibility = Visibility.Collapsed;
        FullTranscriptButton.IsEnabled = false;
        ShortTranscriptButton.IsEnabled = !string.IsNullOrWhiteSpace(_shortenedTranscript);
    }

    private void ShortTranscript_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_shortenedTranscript)) return;
        TranscriptSegmentsList.Visibility = Visibility.Collapsed;
        ShortTranscriptText.Visibility = Visibility.Visible;
        FullTranscriptButton.IsEnabled = true;
        ShortTranscriptButton.IsEnabled = false;
    }

    private void AddEvidenceButtons(string groupName, JsonElement items)
    {
        if (items.ValueKind != JsonValueKind.Array) return;
        foreach (var item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("evidence_segments", out var evidence) || evidence.ValueKind != JsonValueKind.Array)
                continue;
            var title = item.TryGetProperty("title", out var titleElement) ? titleElement.GetString() : groupName;
            foreach (var sequenceElement in evidence.EnumerateArray())
            {
                if (!sequenceElement.TryGetInt32(out var sequence)) continue;
                var segment = _allTranscriptSegments.FirstOrDefault(x => x.Sequence == sequence);
                if (segment is null) continue;
                var button = new System.Windows.Controls.Button
                {
                    Content = $"{groupName}: {title} · {segment.DisplayText}",
                    Margin = new Thickness(0, 0, 6, 6),
                    Padding = new Thickness(8, 4, 8, 4),
                    ToolTip = segment.Text
                };
                button.Click += (_, _) =>
                {
                    FullTranscript_Click(this, new RoutedEventArgs());
                    TranscriptSegmentsList.SelectedItem = segment;
                    TranscriptSegmentsList.ScrollIntoView(segment);
                    TranscriptSegmentsList.Focus();
                };
                EvidenceButtonsPanel.Children.Add(button);
            }
        }
    }

    private void TranscriptSegmentsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TranscriptSegmentsList.SelectedItem is PersonalHubTranscriptSegmentDto segment)
            MediaStatusText.Text = $"Фрагмент {segment.Sequence + 1} · {segment.StartSeconds:0.0}–{segment.EndSeconds:0.0} сек.";
    }

    private static void AppendGroup(StringBuilder output, string title, JsonElement items)
    {
        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0) return;
        output.AppendLine();
        output.AppendLine(title);
        foreach (var item in items.EnumerateArray())
        {
            output.AppendLine($"• {(item.TryGetProperty("title", out var name) ? name.GetString() : "Без названия")}");
            if (item.TryGetProperty("detail", out var detail)) output.AppendLine(detail.GetString());
            var metadata = new List<string>();
            if (item.TryGetProperty("owner", out var owner) && owner.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(owner.GetString()))
                metadata.Add($"Ответственный: {owner.GetString()}");
            if (item.TryGetProperty("due_date", out var due) && due.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(due.GetString()))
                metadata.Add($"Срок: {due.GetString()}");
            if (item.TryGetProperty("evidence_segments", out var evidence) && evidence.ValueKind == JsonValueKind.Array)
                metadata.Add($"Сегменты: {string.Join(", ", evidence.EnumerateArray().Select(x => x.ToString()))}");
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
            Filter = "Записи встреч|*.mkv;*.mp4;*.mov;*.webm;*.mp3;*.wav;*.m4a|Видео|*.mkv;*.mp4;*.mov;*.webm|Аудио|*.mp3;*.wav;*.m4a|Все файлы|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        try
        {
            UploadRecordingButton.IsEnabled = false;
            await EnsureClientAsync();

            var localSettings = await new LocalAudioProcessingSettingsStore().LoadAsync();
            if (localSettings.Enabled)
            {
                try
                {
                    MediaStatusText.Text = $"Обрабатываем «{Path.GetFileName(dialog.FileName)}» локально…";
                    var processor = new LocalAudioRecordingProcessor();
                    var outcome = await processor.ProcessAsync(_meeting.Id, dialog.FileName, _client!);
                    MediaStatusText.Text = outcome.AlreadyCompleted
                        ? "Эта запись уже была обработана локально и отправлена в PersonalHub."
                        : "Локальная транскрибация отправлена в PersonalHub. Запущен серверный AI-анализ.";
                    await RefreshMediaAsync();
                    return;
                }
                catch (LocalAudioSubmissionPendingException exception)
                {
                    // A valid transcript is already persisted locally. Never upload the
                    // original recording as a fallback; retry the same file to resubmit it.
                    MediaStatusText.Text = exception.Message;
                    return;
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
                    if (answer != MessageBoxResult.Yes)
                    {
                        MediaStatusText.Text = "Локальная обработка не выполнена. Оригинальная запись не отправлялась.";
                        return;
                    }
                }
            }

            await UploadRecordingToServerAsync(dialog.FileName);
        }
        catch (Exception exception)
        {
            MediaStatusText.Text = $"Не удалось обработать запись: {exception.Message}";
        }
        finally { UploadRecordingButton.IsEnabled = true; }
    }

    private async Task UploadRecordingToServerAsync(string filePath)
    {
        MediaStatusText.Text = $"Загружаем запись «{Path.GetFileName(filePath)}» на PersonalHub…";
        var uploaded = await _client!.UploadMeetingAssetAsync(_meeting.Id, filePath);
        if (!uploaded.TryGetProperty("id", out var assetElement))
            throw new InvalidOperationException("PersonalHub не вернул идентификатор загруженной записи.");
        if (!Guid.TryParse(assetElement.GetString(), out var assetId))
            throw new InvalidOperationException("PersonalHub вернул некорректный идентификатор загруженной записи.");
        MediaStatusText.Text = "Запись загружена. Ставим распознавание в очередь…";
        var queued = await _client.EnqueueTranscriptionAsync(assetId, Guid.NewGuid());
        if (!queued.TryGetProperty("job_id", out var jobElement) || !Guid.TryParse(jobElement.GetString(), out var jobId))
            throw new InvalidOperationException("PersonalHub не вернул идентификатор задачи распознавания.");
        _activeTranscriptionJobId = jobId;
        await WaitForTranscriptionAsync(jobId);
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
