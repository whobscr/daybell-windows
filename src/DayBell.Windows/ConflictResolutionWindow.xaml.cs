using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using WpfMessageBox = System.Windows.MessageBox;
using DayBell.Core.Persistence;
using DayBell.Windows.Persistence;
using DayBell.Windows.Sync;

namespace DayBell.Windows;

public partial class ConflictResolutionWindow : System.Windows.Controls.UserControl
{
    private static readonly JsonSerializerOptions PreviewOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly IDayBellStore _store;
    private readonly Func<Task> _onResolved;
    private readonly Action _onClose;
    private readonly string _credentialsPath;
    private PersonalHubSnapshot? _latestSnapshot;
    private bool _busy;

    public ConflictResolutionWindow(IDayBellStore store, Func<Task> onResolved, Action onClose)
    {
        InitializeComponent();
        _store = store;
        _onResolved = onResolved;
        _onClose = onClose;
        _credentialsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "personalhub.credentials");
        Loaded += async (_, _) => await LoadConflictsAsync();
    }

    private async Task LoadConflictsAsync()
    {
        try
        {
            var conflicts = await _store.GetConflictedMutationsAsync();
            ConflictList.ItemsSource = conflicts.Select(x => new ConflictListItem(
                x.MutationId, x.AggregateType, x.AggregateId, x.Operation,
                $"{(x.AggregateType == "meeting" ? "Будильник" : "Повторение")} · {x.AggregateId.ToString()[..8]} · {x.Operation}",
                x.PayloadJson, x.LastError)).ToArray();
            StatusText.Text = conflicts.Count == 0 ? "Активных конфликтов нет." : $"Найдено конфликтов: {conflicts.Count}. Очередь каждого затронутого объекта приостановлена.";
            if (ConflictList.Items.Count > 0) ConflictList.SelectedIndex = 0;
            await RefreshServerPreviewAsync();
        }
        catch (Exception exception)
        {
            StatusText.Text = $"Не удалось загрузить конфликты: {exception.Message}";
        }
    }

    private async Task RefreshServerPreviewAsync()
    {
        if (ConflictList.SelectedItem is not ConflictListItem item) return;
        try
        {
            var credentialStore = new PersonalHubCredentialStore(_credentialsPath);
            var credentials = await credentialStore.LoadFreshAsync();
            if (credentials is null)
            {
                _latestSnapshot = null;
                ServerPreview.Text = "PersonalHub не подключён. Подключи устройство в настройках, чтобы получить актуальную серверную версию.";
                return;
            }
            using var client = new PersonalHubClient(credentials, credentialStore: credentialStore);
            _latestSnapshot = await client.GetSnapshotAsync();
            object? server = item.AggregateType == "meeting"
                ? _latestSnapshot.Meetings.FirstOrDefault(x => x.Id == item.AggregateId)
                : _latestSnapshot.RecurrenceSeries.FirstOrDefault(x => x.Id == item.AggregateId);
            ServerPreview.Text = server is null
                ? "Объект отсутствует в текущем серверном snapshot."
                : JsonSerializer.Serialize(server, PreviewOptions);
        }
        catch (Exception exception)
        {
            _latestSnapshot = null;
            ServerPreview.Text = $"Не удалось получить серверную версию: {exception.Message}";
        }
    }

    private async void ConflictList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ConflictList.SelectedItem is not ConflictListItem item) return;
        LocalPreview.Text = $"Причина конфликта:\n{item.Detail ?? "Не указана"}\n\nЛокальная операция: {item.Operation}\n\n{JsonSerializer.Serialize(JsonDocument.Parse(item.PayloadJson).RootElement, PreviewOptions)}";
        await RefreshServerPreviewAsync();
    }

    private async Task ResolveAsync(bool keepLocal)
    {
        if (_busy || ConflictList.SelectedItem is not ConflictListItem item) return;
        _busy = true;
        try
        {
            StatusText.Text = "Получаю актуальный snapshot PersonalHub…";
            var credentialStore = new PersonalHubCredentialStore(_credentialsPath);
            var credentials = await credentialStore.LoadFreshAsync();
            if (credentials is null) throw new InvalidOperationException("Сначала подключи DayBell к PersonalHub в настройках.");
            using var client = new PersonalHubClient(credentials, credentialStore: credentialStore);
            var latest = await client.GetSnapshotAsync();
            if (keepLocal)
                await _store.ResolveConflictKeepLocalAsync(item.MutationId, latest.ToDomainSnapshot());
            else
                await _store.ResolveConflictKeepServerAsync(item.MutationId, latest.ToDomainSnapshot());
            await _onResolved();
            await LoadConflictsAsync();
            StatusText.Text = keepLocal
                ? "Локальная версия поставлена в новую очередь отправки. Предыдущие попытки сохранены в истории как superseded."
                : "Серверная версия применена локально. Локальные изменения этой очереди помечены как superseded.";
        }
        catch (Exception exception)
        {
            StatusText.Text = $"Не удалось разрешить конфликт: {exception.Message}";
            WpfMessageBox.Show(Window.GetWindow(this), exception.Message, "Разрешение конфликта", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _busy = false; }
    }

    private async void KeepLocal_Click(object sender, RoutedEventArgs e) => await ResolveAsync(true);
    private async void KeepServer_Click(object sender, RoutedEventArgs e) => await ResolveAsync(false);
    private void Close_Click(object sender, RoutedEventArgs e) => _onClose();

    private sealed record ConflictListItem(Guid MutationId, string AggregateType, Guid AggregateId,
        string Operation, string Title, string PayloadJson, string? Detail);
}