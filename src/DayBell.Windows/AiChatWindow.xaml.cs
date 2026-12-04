using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DayBell.Windows.Sync;

namespace DayBell.Windows;

public partial class AiChatWindow : System.Windows.Controls.UserControl
{
    private readonly PersonalHubCredentialStore _credentialStore = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DayBell", "personalhub.credentials"));
    private const int ConversationPageSize = 8;
    private readonly ObservableCollection<PersonalHubConversationDto> _conversations = [];
    private readonly List<PersonalHubConversationDto> _allConversations = [];
    private readonly ObservableCollection<ChatBubble> _messages = [];
    private int _conversationPage = 1;
    private PersonalHubClient? _client;
    private Guid? _selectedConversationId;
    private CancellationTokenSource? _generationCancellation;
    private bool _loadingConversations;
    private bool _generationActive;
    private bool _initialized;

    public AiChatWindow()
    {
        InitializeComponent();
        ConversationsList.ItemsSource = _conversations;
        MessagesList.ItemsSource = _messages;
        Loaded += AiChatWindow_Loaded;
        
    }

    private async void AiChatWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            var credentials = await _credentialStore.LoadAsync();
            if (credentials is null)
            {
                StatusText.Text = "Сначала подключите PersonalHub в настройках DayBell.";
                MessageInput.IsEnabled = false;
                return;
            }
            _client = new PersonalHubClient(credentials, credentialStore: _credentialStore);
            var identity = await _client.GetIdentityAsync();
            var missingScopes = new[] { "ai:read", "ai:write" }
                .Where(scope => !identity.Scopes.Contains(scope, StringComparer.Ordinal))
                .ToArray();
            if (missingScopes.Length > 0)
            {
                MessageInput.IsEnabled = false;
                StatusText.Text = "У текущей привязки PersonalHub отсутствуют разрешения " +
                    string.Join(", ", missingScopes) +
                    ". Создайте новый долгоживущий токен DayBell с разрешениями ai:read и ai:write в PersonalHub и замените токен в настройках приложения.";
                return;
            }
            await LoadConversationsAsync();
            if (_conversations.Count == 0)
                await CreateConversationAsync();
            else
                ConversationsList.SelectedIndex = 0;

            // Refresh the server-owned conversation list whenever the host window
            // becomes active again (for example, after deleting chats on another device).
            if (Window.GetWindow(this) is { } hostWindow)
                hostWindow.Activated += HostWindow_Activated;
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
    }

    private async void HostWindow_Activated(object? sender, EventArgs e)
    {
        if (!_initialized || _client is null || _generationActive || _loadingConversations) return;
        try { await LoadConversationsAsync(); }
        catch (Exception exception) { ShowError(exception); }
    }

    private async Task LoadConversationsAsync()
    {
        if (_client is null || _loadingConversations) return;
        _loadingConversations = true;
        try
        {
            var selected = _selectedConversationId;
            var rows = await _client.GetAiConversationsAsync();
            _allConversations.Clear();
            _allConversations.AddRange(rows);
            var index = selected is null ? -1 : _allConversations.FindIndex(x => x.Id == selected);
            if (selected is not null && index < 0)
            {
                // The selected conversation was deleted by another client.
                _selectedConversationId = null;
                _messages.Clear();
                _generationCancellation?.Cancel();
                _generationActive = false;
                UpdateGenerationControls();
            }
            if (index < 0 && _allConversations.Count > 0) index = 0;
            _conversationPage = index < 0 ? 1 : index / ConversationPageSize + 1;
            RefreshConversationPage();
            if (index >= 0)
                ConversationsList.SelectedItem = _conversations[index % ConversationPageSize];
        }
        finally { _loadingConversations = false; }
        if (ConversationsList.SelectedItem is PersonalHubConversationDto conversation)
            await SelectConversationAsync(conversation);
    }

    private void RefreshConversationPage()
    {
        var pageCount = Math.Max(1, (int)Math.Ceiling(_allConversations.Count / (double)ConversationPageSize));
        _conversationPage = Math.Clamp(_conversationPage, 1, pageCount);
        var wasLoading = _loadingConversations;
        _loadingConversations = true;
        _conversations.Clear();
        foreach (var conversation in _allConversations
                     .Skip((_conversationPage - 1) * ConversationPageSize)
                     .Take(ConversationPageSize))
            _conversations.Add(conversation);
        ConversationsList.SelectedItem = _conversations.FirstOrDefault(x => x.Id == _selectedConversationId);
        ConversationPageText.Text = $"{_conversationPage} / {pageCount}";
        PreviousConversationPageButton.IsEnabled = _conversationPage > 1;
        NextConversationPageButton.IsEnabled = _conversationPage < pageCount;
        _loadingConversations = wasLoading;
    }

    private void PreviousConversationPage_Click(object sender, RoutedEventArgs e)
    {
        if (_conversationPage <= 1) return;
        _conversationPage--;
        RefreshConversationPage();
    }

    private void NextConversationPage_Click(object sender, RoutedEventArgs e)
    {
        var pageCount = Math.Max(1, (int)Math.Ceiling(_allConversations.Count / (double)ConversationPageSize));
        if (_conversationPage >= pageCount) return;
        _conversationPage++;
        RefreshConversationPage();
    }

    private async Task CreateConversationAsync()
    {
        if (_client is null) return;
        try
        {
            var created = await _client.CreateAiConversationAsync();
            _allConversations.Insert(0, created);
            _conversationPage = 1;
            RefreshConversationPage();
            _loadingConversations = true;
            ConversationsList.SelectedItem = created;
            _loadingConversations = false;
            await SelectConversationAsync(created);
        }
        catch (Exception exception) { ShowError(exception); }
    }

    private async void ConversationsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingConversations || ConversationsList.SelectedItem is not PersonalHubConversationDto selected) return;
        await SelectConversationAsync(selected);
    }

    private readonly SemaphoreSlim _conversationSelectionGate = new(1, 1);

    private async Task SelectConversationAsync(PersonalHubConversationDto conversation)
    {
        await _conversationSelectionGate.WaitAsync();
        try
        {
            if (_selectedConversationId is Guid previousId && previousId != conversation.Id)
                await DeletePreviousConversationIfEmptyAsync(previousId);

            _generationCancellation?.Cancel();
            _generationCancellation?.Dispose();
            _generationCancellation = null;
            _generationActive = false;
            UpdateGenerationControls();
            _selectedConversationId = conversation.Id;
            RefreshConversationPage();
            ConversationTitle.Text = conversation.Title;
            _messages.Clear();
            StatusText.Text = "Загрузка истории…";
            try
            {
                if (_client is null) return;
                var rows = await _client.GetAiMessagesAsync(conversation.Id);
                foreach (var row in rows) _messages.Add(ToBubble(row));
                ScrollToEnd();
                StatusText.Text = "";
                var active = rows.LastOrDefault(x => x.Role == "assistant" &&
                    x.Status is "queued" or "prefill" or "running" or "streaming" && x.JobId is not null);
                if (active?.JobId is Guid jobId)
                    StartGeneration(jobId, active.Id);
            }
            catch (Exception exception) { ShowError(exception); }
        }
        finally
        {
            _conversationSelectionGate.Release();
        }
    }

    private async Task DeletePreviousConversationIfEmptyAsync(Guid conversationId)
    {
        if (_client is null) return;

        try
        {
            // The server performs the same empty-history check atomically before deleting.
            // Never remove a conversation locally unless the server confirms deletion.
            var messages = await _client.GetAiMessagesAsync(conversationId);
            if (messages.Length != 0) return;

            await _client.DeleteAiConversationAsync(conversationId);
            _allConversations.RemoveAll(item => item.Id == conversationId);
        }
        catch (Exception exception)
        {
            // A failed cleanup must not prevent switching chats or risk deleting saved history.
            Debug.WriteLine($"Could not clean up empty AI conversation {conversationId}: {exception.Message}");
        }
    }

    private async void NewConversation_Click(object sender, RoutedEventArgs e) =>
        await CreateConversationAsync();

    private async void Send_Click(object sender, RoutedEventArgs e) => await SendMessageAsync();

    private async void MessageInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        e.Handled = true;
        await SendMessageAsync();
    }

    private async Task SendMessageAsync()
    {
        var content = MessageInput.Text.Trim();
        if (content.Length == 0 || _generationActive || _client is null) return;
        try
        {
            if (_selectedConversationId is null)
            {
                await CreateConversationAsync();
                if (_selectedConversationId is null) return;
            }
            StatusText.Text = "Отправка сообщения…";
            var response = await _client.SendAiMessageAsync(
                _selectedConversationId.Value, content, Guid.NewGuid(),
                ThinkingToggle.IsChecked == true);
            MessageInput.Clear();
            var rows = await _client.GetAiMessagesAsync(_selectedConversationId.Value);
            _messages.Clear();
            foreach (var row in rows) _messages.Add(ToBubble(row));
            ScrollToEnd();
            StatusText.Text = "Модель генерирует ответ…";
            StartGeneration(response.JobId, response.AssistantMessageId);
        }
        catch (Exception exception)
        {
            StatusText.Text = "Не удалось отправить сообщение.";
            AddErrorBubble("Не удалось отправить сообщение: " + exception.Message);
            ShowError(exception);
        }
    }

    private void StartGeneration(Guid jobId, Guid assistantMessageId)
    {
        _generationCancellation?.Cancel();
        _generationCancellation?.Dispose();
        _generationCancellation = new CancellationTokenSource();
        _generationActive = true;
        UpdateGenerationControls();
        _ = ConsumeGenerationAsync(jobId, assistantMessageId, _generationCancellation.Token);
    }

    private async Task ConsumeGenerationAsync(Guid jobId, Guid messageId, CancellationToken cancellationToken)
    {
        long cursor = 0;
        var failures = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (_client is null) return;
                    cursor = await _client.StreamAiJobAsync(jobId, cursor,
                        (sequence, type, payload) =>
                        {
                            Dispatcher.Invoke(() => ApplyStreamEvent(messageId, type, payload));
                            return Task.CompletedTask;
                        }, cancellationToken);
                    failures = 0;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
                catch (Exception) when (failures < 5)
                {
                    failures++;
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(700 * failures, 3500)), cancellationToken);
                }

                if (_client is null) return;
                var job = await _client.GetAiJobAsync(jobId, cancellationToken);
                if (job.Status is "completed" or "failed" or "cancelled")
                {
                    await ReloadCurrentMessagesAsync();
                    await Dispatcher.InvokeAsync(() =>
                    {
                        _generationActive = false;
                        UpdateGenerationControls();
                        if (job.Status == "failed")
                            SetAssistantError(messageId, job.ErrorMessage ?? "Генерация завершилась ошибкой.");
                        else if (job.Status == "cancelled")
                            SetAssistantError(messageId, "Генерация остановлена.");
                        StatusText.Text = job.Status == "completed" ? "" :
                            job.Status == "cancelled" ? "Генерация остановлена." :
                            job.ErrorMessage ?? "Генерация завершилась ошибкой.";
                    });
                    return;
                }
                await Task.Delay(350, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                _generationActive = false;
                UpdateGenerationControls();
                SetAssistantError(messageId, "Ошибка получения ответа: " + exception.Message);
                StatusText.Text = "Не удалось восстановить поток. Откройте диалог повторно, чтобы продолжить.";
                ShowError(exception);
            });
        }
    }

    private void ApplyStreamEvent(Guid messageId, string type, JsonElement payload)
    {
        var index = _messages.ToList().FindIndex(x => x.Id == messageId);
        if (index < 0) return;
        var current = _messages[index];
        switch (type)
        {
            case "reset":
                _messages[index] = current with { Content = "", Status = "streaming", Citations = [] };
                break;
            case "sources":
                if (payload.TryGetProperty("citations", out var citations) && citations.ValueKind == JsonValueKind.Array)
                    _messages[index] = current with { Citations = (citations.Deserialize<PersonalHubCitationDto[]>(JsonOptionsForChat) ?? []).Select(ToCitationBubble).ToArray() };
                break;
            case "token":
                _messages[index] = current with
                {
                    Content = current.Content + payload.GetProperty("delta").GetString(),
                    Status = "streaming"
                };
                ScrollToEnd();
                break;
            case "status":
                var status = payload.TryGetProperty("status", out var value) ? value.GetString() : null;
                if (status is not null) _messages[index] = current with { Status = status };
                break;
            case "error":
            case "failed":
                var error = payload.TryGetProperty("error", out var errorValue) && errorValue.ValueKind == JsonValueKind.String
                    ? errorValue.GetString()
                    : payload.TryGetProperty("message", out var messageValue) && messageValue.ValueKind == JsonValueKind.String
                        ? messageValue.GetString()
                        : null;
                _messages[index] = current with
                {
                    Content = string.IsNullOrWhiteSpace(error) ? "Не удалось сгенерировать ответ." : "Ошибка: " + error,
                    Status = "failed"
                };
                ScrollToEnd();
                break;
        }
    }

    private async Task ReloadCurrentMessagesAsync()
    {
        if (_client is null || _selectedConversationId is null) return;
        var rows = await _client.GetAiMessagesAsync(_selectedConversationId.Value);
        _messages.Clear();
        foreach (var row in rows) _messages.Add(ToBubble(row));
        ScrollToEnd();
    }

    private async void Cancel_Click(object sender, RoutedEventArgs e)
    {
        var active = _messages.LastOrDefault(x => x.Role == "assistant" && x.JobId is not null &&
            x.Status is "queued" or "prefill" or "running" or "streaming");
        if (active?.JobId is not Guid jobId || _client is null) return;
        try
        {
            await _client.CancelAiJobAsync(jobId);
            StatusText.Text = "Отправлен запрос на остановку…";
        }
        catch (Exception exception) { ShowError(exception); }
    }

    private static readonly JsonSerializerOptions JsonOptionsForChat = new(JsonSerializerDefaults.Web);

    private ChatBubble ToBubble(PersonalHubChatMessageDto message)
    {
        var isUser = message.Role == "user";
        return new ChatBubble(
            message.Id, message.Role,
            string.IsNullOrWhiteSpace(message.Content) && message.Status == "failed"
                ? "Генерация завершилась ошибкой. Подробности недоступны."
                : message.Content,
            message.Status, message.JobId,
            isUser ? "Вы" : "Qwen",
            isUser ? System.Windows.HorizontalAlignment.Right : System.Windows.HorizontalAlignment.Left,
            (message.Citations ?? []).Select(ToCitationBubble).ToArray());
    }

    private static CitationBubble ToCitationBubble(PersonalHubCitationDto citation)
    {
        var type = citation.SourceType switch
        {
            "note" => "Заметка", "meeting" => "Встреча", "obsidian" => "Заметка Obsidian",
            "transcript" => "Транскрипт", "meeting_intelligence" => "Анализ встречи",
            _ => citation.SourceType
        };
        var details = new List<string> { type };
        var metadata = citation.Metadata;
        if (metadata.ValueKind == JsonValueKind.Object)
        {
            if (metadata.TryGetProperty("starts_at", out var starts) && starts.ValueKind == JsonValueKind.String)
                details.Add("Дата: " + starts.GetString());
            if (metadata.TryGetProperty("language", out var language) && language.ValueKind == JsonValueKind.String)
                details.Add("Язык: " + language.GetString());
            if (metadata.TryGetProperty("start_seconds", out var start) && start.TryGetDouble(out var from) &&
                metadata.TryGetProperty("end_seconds", out var end) && end.TryGetDouble(out var to))
                details.Add($"Фрагмент: {FormatTime(from)}–{FormatTime(to)}");
            if (metadata.TryGetProperty("section", out var section) && section.ValueKind == JsonValueKind.String)
                details.Add("Раздел: " + section.GetString());
            if (metadata.TryGetProperty("segment_sequences", out var segments) && segments.ValueKind == JsonValueKind.Array)
                details.Add("Сегменты: " + string.Join(", ", segments.EnumerateArray().Take(20).Select(x => x.ToString())));
        }
        return new CitationBubble(citation.Title, string.Join(" · ", details), citation);
    }

    private async void Citation_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || (sender as FrameworkElement)?.Tag is not CitationBubble bubble) return;
        try
        {
            StatusText.Text = "Загрузка источника…";
            var citation = bubble.Citation;
            if (citation.SourceType == "obsidian")
            {
                OpenObsidianCitation(citation, bubble.Details);
                return;
            }

            var content = citation.SourceType switch
            {
                "note" => await LoadNoteCitationAsync(citation),
                "meeting" => await LoadMeetingCitationAsync(citation),
                "transcript" or "meeting_intelligence" => await LoadTranscriptCitationAsync(citation),
                _ => "Предпросмотр для этого типа источника пока не поддерживается."
            };
            ShowCitationPreview(citation.Title, bubble.Details, content);
            StatusText.Text = "";
        }
        catch (Exception exception)
        {
            StatusText.Text = "Не удалось открыть источник.";
            ShowError(exception);
        }
    }

    private void OpenObsidianCitation(PersonalHubCitationDto citation, string details)
    {
        if (citation.Metadata.ValueKind != JsonValueKind.Object ||
            !citation.Metadata.TryGetProperty("path", out var pathValue) ||
            pathValue.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(pathValue.GetString()))
        {
            ShowCitationPreview(citation.Title, details,
                "PersonalHub не передал путь к заметке Obsidian.");
            return;
        }

        // The configured Vault folder is named whobscr-obsidian in ownCloud.
        // Obsidian resolves this URI against the Vault registered on this Windows PC.
        var path = pathValue.GetString()!.Replace('\\', '/').TrimStart('/');
        var uri = "obsidian://open?vault=" +
            Uri.EscapeDataString("whobscr-obsidian") +
            "&file=" + Uri.EscapeDataString(path);

        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
            StatusText.Text = "";
        }
        catch (Exception exception)
        {
            ShowCitationPreview(citation.Title, details,
                $"Не удалось открыть Obsidian автоматически. Проверьте, что Obsidian установлен " +
                $"и Vault «whobscr-obsidian» добавлен на этом компьютере.\\n\\nПуть заметки: {path}\\n\\n{exception.Message}");
        }
    }

    private async Task<string> LoadNoteCitationAsync(PersonalHubCitationDto citation)
    {
        if (!Guid.TryParse(citation.SourceId, out var sourceId)) return "Некорректный идентификатор заметки.";
        var notes = await _client!.GetNotesAsync();
        var note = notes.FirstOrDefault(x => x.Id == sourceId);
        return note is null ? "Заметка недоступна или была удалена." :
            $"{note.Title}\n\n{note.ContentMarkdown}";
    }

    private async Task<string> LoadMeetingCitationAsync(PersonalHubCitationDto citation)
    {
        if (!Guid.TryParse(citation.SourceId, out var sourceId)) return "Некорректный идентификатор встречи.";
        var meetings = await _client!.GetMeetingsAsync();
        var meeting = meetings.FirstOrDefault(x => x.Id == sourceId);
        return meeting is null ? "Встреча недоступна или была удалена." :
            $"{meeting.Title}\n{meeting.StartsAt:g}\n\n{meeting.Description}";
    }

    private async Task<string> LoadTranscriptCitationAsync(PersonalHubCitationDto citation)
    {
        if (citation.Metadata.ValueKind != JsonValueKind.Object ||
            !citation.Metadata.TryGetProperty("transcript_id", out var transcriptValue) ||
            transcriptValue.ValueKind != JsonValueKind.String ||
            !Guid.TryParse(transcriptValue.GetString(), out var transcriptId))
            return "В метаданных источника отсутствует transcript_id.";
        var segments = await _client!.GetTranscriptSegmentsAsync(transcriptId);
        var sequences = new HashSet<int>();
        if (citation.Metadata.TryGetProperty("segment_sequences", out var values) &&
            values.ValueKind == JsonValueKind.Array)
        {
            foreach (var value in values.EnumerateArray())
                if (value.TryGetInt32(out var sequence)) sequences.Add(sequence);
        }
        var selected = sequences.Count == 0 ? segments : segments.Where(x => sequences.Contains(x.Sequence)).ToArray();
        if (selected.Length == 0) return "Фрагменты транскрипта недоступны.";
        return string.Join("\n\n", selected.Select(x => $"[{FormatTime(x.StartSeconds)}–{FormatTime(x.EndSeconds)}] {x.Text}"));
    }

    private void ShowCitationPreview(string title, string details, string content)
    {
        var preview = new CitationSourceWindow(title, details, content)
        {
            Owner = Window.GetWindow(this),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        preview.Show();
        preview.Activate();
    }

    private static string FormatTime(double seconds)
    {
        var total = Math.Max(0, (int)seconds);
        return $"{total / 60}:{total % 60:00}";
    }

    private void SetAssistantError(Guid messageId, string error)
    {
        var index = _messages.ToList().FindIndex(x => x.Id == messageId);
        if (index < 0) return;
        var current = _messages[index];
        _messages[index] = current with
        {
            Content = string.IsNullOrWhiteSpace(current.Content) ? "Ошибка: " + error : current.Content + "\n\nОшибка: " + error,
            Status = "failed"
        };
        ScrollToEnd();
    }

    private void AddErrorBubble(string error)
    {
        _messages.Add(new ChatBubble(
            Guid.NewGuid(), "assistant", "Ошибка: " + error, "failed", null,
            "DayBell", System.Windows.HorizontalAlignment.Left, []));
        ScrollToEnd();
    }

    private void UpdateGenerationControls()
    {
        CancelButton.IsEnabled = _generationActive;
        MessageInput.IsEnabled = !_generationActive && _client is not null;
        ThinkingToggle.IsEnabled = !_generationActive;
    }

    private void ScrollToEnd()
    {
        MessagesScroll.Dispatcher.BeginInvoke(new Action(MessagesScroll.ScrollToEnd));
    }

    private void ShowError(Exception exception)
    {
        StatusText.Text = exception.Message;
    }

    private sealed record CitationBubble(string Header, string Details, PersonalHubCitationDto Citation);

    private sealed record ChatBubble(
        Guid Id, string Role, string Content, string Status, Guid? JobId,
        string Header, System.Windows.HorizontalAlignment Alignment, CitationBubble[] Citations);
}
