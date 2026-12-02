using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DayBell.Core.Meetings;
using DayBell.Windows.Sync;

namespace DayBell.Windows;

public partial class NotesWindow : System.Windows.Controls.UserControl
{
    private const int PageSize = 12;
    private readonly PersonalHubCredentialStore _credentialStore = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "personalhub.credentials"));
    private readonly Func<Guid, Meeting?> _resolveMeeting;
    private readonly Action<Meeting> _openMeeting;
    private readonly ObservableCollection<NoteItem> _notes = [];
    private readonly List<NoteItem> _allNotes = [];
    private PersonalHubClient? _client;
    private PersonalHubNoteDto? _selected;
    private bool _loading;
    private bool _updatingList;
    private bool _initialized;
    private bool _isNew;
    private int _currentPage = 1;
    private Guid _mutationId = Guid.NewGuid();

    public NotesWindow(Func<Guid, Meeting?> resolveMeeting, Action<Meeting> openMeeting)
    {
        _resolveMeeting = resolveMeeting;
        _openMeeting = openMeeting;
        InitializeComponent();
        NotesList.ItemsSource = _notes;
        Loaded += async (_, _) =>
        {
            if (_initialized) return;
            _initialized = true;
            await LoadAsync();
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
        _loading = true;
        try
        {
            StatusText.Text = "Загружаем заметки…";
            await EnsureClientAsync();
            var notes = await _client!.GetNotesAsync();
            _allNotes.Clear();
            _allNotes.AddRange(notes.Where(x => x.DeletedAt is null).Select(x => new NoteItem(x, _resolveMeeting)));
            _currentPage = 1;
            RefreshNotesList();
            StatusText.Text = $"Заметок: {_allNotes.Count}";
            ClearEditor();
        }
        catch (Exception exception) { StatusText.Text = exception.Message; }
        finally { _loading = false; }
    }

    private void RefreshNotesList()
    {
        var query = SearchBox.Text.Trim();
        var scope = SearchScopeBox.SelectedIndex;
        var filtered = _allNotes.Where(note =>
        {
            var isLinked = note.Note.MeetingIds is { Length: > 0 };
            if (scope == 1 && !isLinked || scope == 2 && isLinked) return false;
            if (string.IsNullOrEmpty(query)) return true;
            return note.DisplayTitle.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                note.Note.ContentMarkdown.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                note.MeetingLabel.Contains(query, StringComparison.CurrentCultureIgnoreCase);
        }).ToList();

        var pageCount = Math.Max(1, (int)Math.Ceiling(filtered.Count / (double)PageSize));
        _currentPage = Math.Clamp(_currentPage, 1, pageCount);
        _updatingList = true;
        _notes.Clear();
        foreach (var note in filtered.Skip((_currentPage - 1) * PageSize).Take(PageSize))
            _notes.Add(note);
        NotesList.SelectedItem = null;
        _updatingList = false;

        NotesCountText.Text = string.IsNullOrEmpty(query) && scope == 0
            ? $"Всего заметок: {_allNotes.Count}"
            : $"Найдено: {filtered.Count} из {_allNotes.Count}";
        PageText.Text = $"{_currentPage} / {pageCount}";
        PreviousPageButton.IsEnabled = _currentPage > 1;
        NextPageButton.IsEnabled = _currentPage < pageCount;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _currentPage = 1;
        RefreshNotesList();
    }

    private void SearchScope_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _loading) return;
        _currentPage = 1;
        RefreshNotesList();
    }

    private void PreviousPage_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage <= 1) return;
        _currentPage--;
        RefreshNotesList();
    }

    private void NextPage_Click(object sender, RoutedEventArgs e)
    {
        _currentPage++;
        RefreshNotesList();
    }

    private void NotesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _updatingList) return;
        if (NotesList.SelectedItem is not NoteItem item) { ClearEditor(); return; }
        _selected = item.Note;
        _isNew = false;
        _mutationId = Guid.NewGuid();
        EditorHeading.Text = "Редактирование · Markdown";
        NoteTitleBox.Text = item.Note.Title;
        NoteContentBox.Text = item.Note.ContentMarkdown;
        NoteTitleBox.IsEnabled = NoteContentBox.IsEnabled = true;
        SaveButton.IsEnabled = DeleteButton.IsEnabled = true;
        RenderMeetingLinks(item.Note);
    }

    private void RenderMeetingLinks(PersonalHubNoteDto note)
    {
        MeetingLinksPanel.Children.Clear();
        foreach (var meetingId in note.MeetingIds ?? [])
        {
            var meeting = _resolveMeeting(meetingId);
            var button = new System.Windows.Controls.Button
            {
                Content = meeting is null ? "Открыть связанную встречу" : $"Открыть встречу: {meeting.Title}",
                Tag = meetingId,
                Padding = new Thickness(9, 5, 9, 5),
                Margin = new Thickness(0, 0, 8, 6),
                IsEnabled = meeting is not null
            };
            button.Click += (_, _) =>
            {
                if (button.Tag is Guid id && _resolveMeeting(id) is { } target)
                    _openMeeting(target);
            };
            MeetingLinksPanel.Children.Add(button);
        }
        if (MeetingLinksPanel.Children.Count == 0)
            MeetingLinksPanel.Children.Add(new TextBlock
            {
                Text = "Не привязана к встрече",
                Foreground = (System.Windows.Media.Brush)FindResource("DayBellMuted"),
                VerticalAlignment = VerticalAlignment.Center
            });
    }

    private void ClearEditor()
    {
        _selected = null;
        _isNew = false;
        EditorHeading.Text = "Выберите заметку или создайте новую";
        NoteTitleBox.Clear();
        NoteContentBox.Clear();
        MeetingLinksPanel.Children.Clear();
        NoteTitleBox.IsEnabled = NoteContentBox.IsEnabled = false;
        SaveButton.IsEnabled = DeleteButton.IsEnabled = false;
    }

    private void NewNote_Click(object sender, RoutedEventArgs e)
    {
        _updatingList = true;
        NotesList.SelectedItem = null;
        _updatingList = false;
        _selected = null;
        _isNew = true;
        _mutationId = Guid.NewGuid();
        EditorHeading.Text = "Новая заметка · Markdown";
        NoteTitleBox.Clear();
        NoteContentBox.Clear();
        MeetingLinksPanel.Children.Clear();
        MeetingLinksPanel.Children.Add(new TextBlock
        {
            Text = "Не привязана к встрече",
            Foreground = (System.Windows.Media.Brush)FindResource("DayBellMuted")
        });
        NoteTitleBox.IsEnabled = NoteContentBox.IsEnabled = true;
        SaveButton.IsEnabled = true;
        DeleteButton.IsEnabled = false;
        NoteTitleBox.Focus();
        StatusText.Text = "Заметка не привязана к встрече.";
    }

    private void Editor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        _mutationId = Guid.NewGuid();
    }

    private async void SaveNote_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _loading = true;
        SaveButton.IsEnabled = false;
        try
        {
            await EnsureClientAsync();
            if (_isNew)
                await _client!.CreateNoteAsync(NoteTitleBox.Text, NoteContentBox.Text, "manual", _mutationId);
            else if (_selected is not null)
                await _client!.UpdateNoteAsync(_selected.Id, NoteTitleBox.Text, NoteContentBox.Text,
                    _selected.Revision, _mutationId);
            await LoadAsync();
            StatusText.Text = "Заметка сохранена.";
        }
        catch (Exception exception) { StatusText.Text = exception.Message; }
        finally { _loading = false; SaveButton.IsEnabled = _isNew || _selected is not null; }
    }

    private async void DeleteNote_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        if (System.Windows.MessageBox.Show(Window.GetWindow(this), "Удалить заметку из всех связанных встреч?", "Удаление заметки",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        _loading = true;
        try
        {
            await EnsureClientAsync();
            await _client!.DeleteNoteAsync(_selected.Id, _selected.Revision, Guid.NewGuid());
            await LoadAsync();
            StatusText.Text = "Заметка удалена.";
        }
        catch (Exception exception) { StatusText.Text = exception.Message; }
        finally { _loading = false; }
    }

    private sealed class NoteItem(PersonalHubNoteDto note, Func<Guid, Meeting?> resolveMeeting)
    {
        public PersonalHubNoteDto Note { get; } = note;
        public string DisplayTitle => string.IsNullOrWhiteSpace(Note.Title) ? "Без названия" : Note.Title;
        public string MeetingLabel
        {
            get
            {
                var ids = Note.MeetingIds ?? [];
                if (ids.Length == 0) return "Без привязки к встрече";
                var titles = ids.Select(id => resolveMeeting(id)?.Title).Where(title => !string.IsNullOrWhiteSpace(title)).ToArray();
                return titles.Length == 0 ? "Связанная встреча недоступна" : "Встреча: " + string.Join(", ", titles);
            }
        }
        public string UpdatedLabel => Note.UpdatedAt?.ToLocalTime().ToString("g") ?? "Без даты";
    }
}
