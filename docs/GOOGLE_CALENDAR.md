# Google Calendar connection

Google Calendar is connected from **DayBell → Settings → Google Calendar**. The account connection is separate from PersonalHub pairing.

## Prepare Google OAuth

1. Open a project in Google Cloud Console.
2. Enable the **Google Calendar API** for that project.
3. Configure the OAuth consent screen. While the app is in testing mode, add the Google account you will use as a test user.
4. Create an OAuth client ID with application type **Desktop app**.
5. Download the client-secrets JSON to the Windows computer. Do not commit this file to the repository or send it to anyone.

The downloaded JSON is the OAuth client configuration, not an access token. DayBell reads it locally when starting the OAuth flow.

## Connect in DayBell

1. Open **Settings** and expand **Google Calendar**.
2. Browse to the downloaded client-secrets JSON.
3. Select **Connect and verify**. DayBell opens the browser for Google consent and receives the OAuth response through the local loopback redirect.
4. DayBell calls the Google Calendar API to validate the account and list calendars. Only calendars where the account has owner or writer access are offered.
5. Select the calendar that DayBell should use. The selection is saved locally.

Use **Refresh calendars** to revalidate the account and refresh the available writable calendars. If Google reports an OAuth, consent, API enablement or permission error, the message is shown in the settings panel.

## Local data and disconnect

- OAuth tokens are stored under `%LOCALAPPDATA%/DayBell/google-calendar-tokens` and encrypted using Windows DPAPI for the current Windows user.
- The selected calendar and client-secrets file path are stored in `%LOCALAPPDATA%/DayBell/google-calendar.settings.json`. This file contains preferences only, not OAuth tokens.
- The client-secrets JSON remains at the location you selected.
- **Disconnect** deletes the local OAuth token store and saved calendar selection. It does not revoke the Google account's app authorization; revoke that separately from your Google Account security settings if needed.

## Current scope

This stage implements account authorization, live API validation, writable calendar discovery and target-calendar selection. It does not yet start automatic DayBell-to-Google projection. Projection scheduling, server-first eligibility, import and outage recovery are tracked separately in [ROADMAP.md](ROADMAP.md).
