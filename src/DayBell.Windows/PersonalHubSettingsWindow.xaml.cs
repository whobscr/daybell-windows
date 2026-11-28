using System.IO;
using System.Windows;
using DayBell.Core.Persistence;
using DayBell.Windows.Sync;

namespace DayBell.Windows;

public partial class PersonalHubSettingsWindow : Window
{
    private readonly PersonalHubCredentialStore _credentialStore = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "personalhub.credentials"));
    private readonly IDayBellStore _store;
    private readonly Func<Task> _onSnapshotApplied;

    public PersonalHubSettingsWindow(IDayBellStore store, Func<Task> onSnapshotApplied)
    {
        _store = store;
        _onSnapshotApplied = onSnapshotApplied;
        InitializeComponent();
        DeviceNameBox.Text = Environment.MachineName;
        Loaded += async (_, _) =>
        {
            try
            {
                var credentials = await _credentialStore.LoadFreshAsync();
                if (credentials is null) { StatusText.Text = "PersonalHub не подключён."; return; }
                BaseUrlBox.Text = credentials.BaseUrl;
                StatusText.Text = credentials.RefreshToken is null
                    ? "Сохранён access token. Для автоматического обновления привяжите устройство по pairing code."
                    : $"Устройство привязано. Автоматическое обновление токенов включено. Device ID: {credentials.DeviceId ?? "неизвестен"}.";
            }
            catch (Exception exception) { StatusText.Text = $"Не удалось прочитать или обновить защищённые учётные данные: {exception.Message}"; }
        };
    }

    private PersonalHubCredentials ReadManualCredentials() =>
        new(PersonalHubEndpoint.Normalize(BaseUrlBox.Text), TokenBox.Password);

    private async Task<PersonalHubCredentials> GetCredentialsAsync()
    {
        if (!string.IsNullOrWhiteSpace(TokenBox.Password)) return ReadManualCredentials();
        return await _credentialStore.LoadFreshAsync()
            ?? throw new InvalidOperationException("Сначала привяжите устройство по pairing code или укажите access token.");
    }

    private async void PairDevice_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            StatusText.Text = "Привязываем устройство…";
            var credentials = await PersonalHubIdentityClient.PairAsync(BaseUrlBox.Text, PairingCodeBox.Text, DeviceNameBox.Text);
            await _credentialStore.SaveAsync(credentials);
            PairingCodeBox.Clear(); TokenBox.Clear();
            StatusText.Text = "Устройство успешно привязано. Refresh token сохранён в DPAPI; обновление access token будет автоматическим.";
            DialogResult = true;
        }
        catch (Exception exception) { StatusText.Text = exception.Message; }
    }

    private async void TestConnection_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            StatusText.Text = "Проверяем доступ к PersonalHub…";
            var credentials = await GetCredentialsAsync();
            using var client = new PersonalHubClient(credentials, credentialStore: _credentialStore);
            await client.TestConnectionAsync();
            StatusText.Text = "Подключение успешно. Сервер доступен, токен принят.";
        }
        catch (Exception exception) { StatusText.Text = exception.Message; }
    }

    private async void LoadSnapshot_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            StatusText.Text = "Загружаем серверный снимок…";
            var credentials = await GetCredentialsAsync();
            using var client = new PersonalHubClient(credentials, credentialStore: _credentialStore);
            var snapshot = await client.GetSnapshotAsync();
            await _store.InitializeAsync();
            var result = await _store.ApplyServerSnapshotAsync(snapshot.ToDomainSnapshot());
            await _onSnapshotApplied();
            StatusText.Text = $"Синхронизация снимка завершена. Встреч применено: {result.MeetingsApplied}, " +
                $"пропущено из-за локальных изменений: {result.MeetingsSkippedWithPendingMutations}. Серий применено: {result.SeriesApplied}, пропущено: {result.SeriesSkippedWithPendingMutations}.";
        }
        catch (Exception exception) { StatusText.Text = exception.Message; }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        try { await _credentialStore.SaveAsync(ReadManualCredentials()); DialogResult = true; }
        catch (Exception exception) { StatusText.Text = exception.Message; }
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        _credentialStore.Delete(); TokenBox.Clear(); PairingCodeBox.Clear();
        StatusText.Text = "Учётные данные удалены с этого компьютера. Серверную сессию можно отозвать отдельно в PersonalHub.";
    }
}
