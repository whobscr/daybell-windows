# Google Calendar connection

Google Calendar is connected from **DayBell → Settings → Google Calendar**. The Google account connection is separate from the PersonalHub DayBell bearer token.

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
6. Enable **Automatically project confirmed DayBell events** to turn on projection. It is off by default. Use **Synchronize now** for a one-time run; manual sync also works while automatic projection is paused.

Use **Refresh calendars** to revalidate the account and refresh the available writable calendars. If Google reports an OAuth, consent, API enablement or permission error, the message is shown in the settings panel.

## Local data and disconnect

- OAuth tokens are stored under `%LOCALAPPDATA%/DayBell/google-calendar-tokens` and encrypted using Windows DPAPI for the current Windows user.
- The selected calendar and client-secrets file path are stored in `%LOCALAPPDATA%/DayBell/google-calendar.settings.json`. This file contains preferences only, not OAuth tokens.
- The client-secrets JSON remains at the location you selected.
- **Disconnect** deletes the local OAuth token store and saved calendar selection. It does not revoke the Google account's app authorization; revoke that separately from your Google Account security settings if needed.

## Calendar projection

When enabled, DayBell runs a projection at application startup, after PersonalHub confirms outbound mutations or delivers realtime changes, and every five minutes while the app is running. The **Synchronize now** action runs a one-time projection even when automatic projection is paused.

Only server-confirmed meeting state is eligible. Local mutations still waiting in the PersonalHub outbox (including retries and conflicts) are excluded, so an unconfirmed local edit is never pushed to Google Calendar. A Calendar event is not a server mutation receipt and never makes local state server-confirmed. Projection uses stable DayBell event IDs, ownership markers and ETag-conditional updates/deletes; external edits are preserved as conflicts rather than overwritten. If a conditional write loses an ETag race, the latest observed event and ETag are persisted as a conflict for a later explicit review; the sync pass continues for other meetings. A stale server snapshot whose revision is older than the persisted projection revision is ignored, so recovery cannot roll mappings backward.

Automatic projection is opt-in and disabled by default. Disabling it pauses scheduled runs without deleting existing projected events or mappings. Disconnecting Google Calendar removes local OAuth credentials and preferences; it does not bulk-delete events already projected to Google Calendar.

## Emergency exchange during a PersonalHub outage

If a PersonalHub outbox request fails because the server/network is unavailable, and automatic Calendar projection is enabled, DayBell can publish the newest unconfirmed local meeting state as a temporary emergency event. These events use a separate DayBell event-ID namespace and private marker, and their title/description clearly say **not confirmed by PersonalHub**. Only one-off meeting mutations are represented; recurrence-series changes remain safely queued locally. A pending delete is shown as a separate warning overlay while the last server-confirmed event is left untouched until PersonalHub confirms the deletion.

The emergency event does not acknowledge, commit or rewrite the local outbox mutation. Its mutation ID, immutable payload and expected server revision remain unchanged in SQLite. When PersonalHub accepts the mutation, DayBell removes the temporary Calendar copy only if its ownership marker and content fingerprint still match. If someone edits the event in Google Calendar, DayBell preserves it and records a conflict instead of deleting or overwriting it. The regular confirmed-state projection then runs from the server receipt.

Emergency exchange is automatic only after DayBell has observed a PersonalHub network failure, and it requires the existing opt-in Calendar projection setting. It is not a substitute for PersonalHub and does not provide authoritative multi-device conflict resolution.

## Import DayBell-owned events

The **Import DayBell events** action is explicit; it does not run in the background. It scans the selected calendar for timed events in a rolling window (90 days in the past through 365 days ahead). An event is accepted only when its private `daybell_marker` has the exact form `daybell://meeting/{guid}` and its Google event ID exactly matches the deterministic DayBell ID derived from that same GUID. This pair prevents ordinary unrelated calendar events from being imported.

DayBell currently imports only 30-minute timed events, which matches the duration it writes for projected meetings. All-day events, other durations, malformed markers and mismatched IDs are rejected rather than silently losing information. Existing local meetings and IDs with a known PersonalHub revision (including server tombstones) are skipped; a deleted server meeting is never resurrected by Calendar import.

Accepted events are saved as local meetings (with the DayBell default five-minute lead time, because that setting is not represented in Calendar event metadata) and enter the normal durable PersonalHub outbox. They remain unconfirmed until PersonalHub returns a successful mutation receipt. If PersonalHub is unavailable, the import stays queued locally and can be retried by the regular outbox dispatcher. The marker/ID pair is an integrity check for DayBell identity, not a cryptographic signature against someone deliberately forging both fields.

## Current scope

This stage implements account authorization, writable calendar selection, opt-in server-first projection, manual sync, background scheduling and outage-only emergency exchange. Provider-specific validation tests cover invalid import windows, missing ETag safety guards for update/delete, and invalid provider construction. Google API precondition failures (HTTP 412) are translated into projection conflicts; delete of an already-missing event (HTTP 404) is treated as idempotent.
