using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DayBell.Core.Meetings;
using DayBell.Windows.Sync;

namespace DayBell.Windows;

public partial class MeetingWorkspaceWindow : Window
{
    private readonly Meeting _meeting;
    private readonly PersonalHubCredentialStore _credentialStore = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "personalhub.credentials"));
    private readonly ObservableCollection<WorkspaceNoteItem> _notes = [];
    private PersonalHubClient? _client;
    private PersonalHubNoteDto? _selected;
    private bool _loading;
    private bool _dirty;
    private Guid _saveMutationId = Guid.NewGuid();
    private Guid _linkMutationId = Guid.NewGuid();
    private PersonalHubNoteDto? _pendingCreatedNote;

    public MeetingWorkspaceWindow(Meeting meeting, string? meetingTypeName = null)
    {
        _meeting = meeting;
        InitializeComponent();
        NotesList.ItemsSource = _notes;
        MeetingTitle.Text = meeting.Title;
        MeetingDetails.Text = $"{meeting.MeetingAt.ToLocalTime():dddd, d MMMM yyyy · HH:mm}" +
            (meetingTypeName is null ? "" : $" · {meetingTypeName}");
        MeetingDescription.Text = meeting.Description;
        Loaded += async (_, _) => await LoadAsync();
        Closed += (_, _) => _client?.Dispose();
    }

    private async Task EnsureClientAsync()
    {
        if (_client is not null) return;
        var credentials = await _credentialStore.LoadFreshAsync()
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
            _notes.Clear();
            foreach (var note in notes.Where(x => x.DeletedAt is null))
                _notes.Add(new WorkspaceNoteItem(note));
            StatusText.Text = $"Заметок: {_notes.Count}";
            ClearEditor();
        }
        catch (Exception exception) { StatusText.Text = exception.Message; }
        finally { _loading = false; }
    }

    private void NotesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (_dirty)
        {
            var answer = MessageBox.Show(this, "Отбросить несохранённые изменения?", "Несохранённая заметка",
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
        if (_dirty && MessageBox.Show(this, "Отбросить несохранённые изменения?", "Несохранённая заметка",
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
            var item = _notes.FirstOrDefault(x => x.Note.Id == saved.Id);
            if (item is not null) { NotesList.SelectedItem = item; SelectNote(item.Note); }
            StatusText.Text = "Заметка сохранена.";
        }
        catch (Exception exception) { StatusText.Text = exception.Message; }
        finally { _loading = false; SaveButton.IsEnabled = _selected is not null || NotesList.SelectedItem is null; }
    }

    private async void DeleteNote_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        if (MessageBox.Show(this, "Удалить заметку? Она будет удалена из всех связанных встреч.", "Удаление заметки",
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

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private sealed class WorkspaceNoteItem(PersonalHubNoteDto note)
    {
        public PersonalHubNoteDto Note { get; } = note;
        public string DisplayTitle => string.IsNullOrWhiteSpace(Note.Title) ? "Без названия" : Note.Title;
    }
}
