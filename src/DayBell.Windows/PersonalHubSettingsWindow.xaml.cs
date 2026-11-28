using System.IO;
using System.Windows;
using DayBell.Windows.Sync;

namespace DayBell.Windows;

public partial class PersonalHubSettingsWindow : Window
{
    private readonly PersonalHubCredentialStore _credentialStore = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DayBell", "personalhub.credentials"));

    public PersonalHubSettingsWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            try
            {
                var credentials = await _credentialStore.LoadAsync();
                if (credentials is null)
                {
                    StatusText.Text = "PersonalHub не подключён.";
                    return;
                }
                BaseUrlBox.Text = credentials.BaseUrl;
                TokenBox.Password = credentials.AccessToken;
                StatusText.Text = "Сохранённые учётные данные загружены.";
            }
            catch (Exception exception)
            {
                StatusText.Text = $"Не удалось прочитать защищённые учётные данные: {exception.Message}";
            }
        };
    }

    private PersonalHubCredentials ReadCredentials() =>
        new(PersonalHubEndpoint.Normalize(BaseUrlBox.Text), TokenBox.Password);

    private async void TestConnection_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            StatusText.Text = "Проверяем доступ к PersonalHub…";
            using var client = new PersonalHubClient(ReadCredentials());
            await client.TestConnectionAsync();
            StatusText.Text = "Подключение успешно. Сервер доступен, токен принят.";
        }
        catch (Exception exception)
        {
            StatusText.Text = exception.Message;
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _credentialStore.SaveAsync(ReadCredentials());
            DialogResult = true;
        }
        catch (Exception exception)
        {
            StatusText.Text = exception.Message;
        }
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        _credentialStore.Delete();
        TokenBox.Clear();
        StatusText.Text = "Учётные данные удалены с этого компьютера.";
    }
}
