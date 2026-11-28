namespace DayBell.Windows.Sync;

public static class PersonalHubEndpoint
{
    public static string Normalize(string value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps &&
             !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Enter an HTTPS PersonalHub URL (HTTP is allowed only for localhost).", nameof(value));

        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }
}
