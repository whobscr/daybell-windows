using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DayBell.Windows.Sync;

namespace DayBell.Windows;

public partial class NotesWindow : System.Windows.Controls.UserControl
{
    private const int PageSize = 12;
    private readonly PersonalHubCredentialStore _credentialStore = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "personalhub.credentials"));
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

    public NotesWindow()
    {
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
            _allNotes.AddRange(notes.Where(x => x.DeletedAt is null).Select(x => new NoteItem(x)));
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
        var filtered = string.IsNullOrEmpty(query)
            ? _allNotes
            : _allNotes.Where(x =>
                x.DisplayTitle.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                x.Note.ContentMarkdown.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();

        var pageCount = Math.Max(1, (int)Math.Ceiling(filtered.Count / (double)PageSize));
        _currentPage = Math.Clamp(_currentPage, 1, pageCount);
        _updatingList = true;
        _notes.Clear();
        foreach (var note in filtered.Skip((_currentPage - 1) * PageSize).Take(PageSize))
            _notes.Add(note);
        NotesList.SelectedItem = null;
        _updatingList = false;

        NotesCountText.Text = string.IsNullOrEmpty(query)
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
    }

    private void ClearEditor()
    {
        _selected = null;
        _isNew = false;
        EditorHeading.Text = "Выберите заметку или создайте новую";
        NoteTitleBox.Clear();
        NoteContentBox.Clear();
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

    private sealed class NoteItem(PersonalHubNoteDto note)
    {
        public PersonalHubNoteDto Note { get; } = note;
        public string DisplayTitle => string.IsNullOrWhiteSpace(Note.Title) ? "Без названия" : Note.Title;
        public string UpdatedLabel => Note.UpdatedAt?.ToLocalTime().ToString("g") ?? "Без даты";
    }
}
