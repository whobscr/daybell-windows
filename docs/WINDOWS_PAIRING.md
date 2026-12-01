# Windows device pairing

DayBell for Windows uses the PersonalHub device-pairing flow. The administrator token is used only to create a short-lived pairing code; it is never entered into or stored by the Windows app.

## One-time application registration

Use the PersonalHub administrator access token from initial bootstrap to register the Windows client. If the application already exists, list applications and reuse its ID.

```powershell
$Hub = "https://your-personalhub.example"
$AdminToken = "<administrator access token>"

# Create once. If the slug exists already, use GET /v1/applications instead.
$application = Invoke-RestMethod -Method Post -Uri "$Hub/v1/applications" `
  -Headers @{ Authorization = "Bearer $AdminToken" } -ContentType "application/json" `
  -Body '{"slug":"daybell-windows","name":"DayBell for Windows"}'
$ApplicationId = $application.id
```

If it already exists:

```powershell
$applications = Invoke-RestMethod -Uri "$Hub/v1/applications" -Headers @{ Authorization = "Bearer $AdminToken" }
$ApplicationId = ($applications | Where-Object slug -eq "daybell-windows").id
```

## Generate a one-time pairing code

The code expires after 10 minutes and can be consumed only once. Explicitly request DayBell, Notes, and realtime permissions; the API's default pairing scopes do not include these permissions. Notes access is required for the standalone Notes page and Meeting Workspace.

```powershell
$body = @{
  application_id = $ApplicationId
  scopes = @("identity:read", "daybell:read", "daybell:write", "notes:read", "notes:write", "realtime:connect", "realtime:send")
} | ConvertTo-Json

$pairing = Invoke-RestMethod -Method Post -Uri "$Hub/v1/devices/pairing-codes" `
  -Headers @{ Authorization = "Bearer $AdminToken" } -ContentType "application/json" -Body $body
$pairing.pairing_code
$pairing.expires_at
```

Paste the returned code into **DayBell → PersonalHub settings → Pair device**. If Windows was previously paired without `notes:read` and `notes:write`, revoke the old device/session and pair it again with a new code containing these scopes. The app exchanges it at `POST /v1/devices/pair`, stores access and refresh tokens using Windows DPAPI CurrentUser, and clears the code field.

## Token lifecycle and revocation

- Access tokens expire after 15 minutes. Windows refreshes them before expiry using `POST /v1/identity/token/refresh`.
- Refresh tokens rotate on every use. The Windows credential store serializes refresh attempts within the process and persists the new pair before continuing.
- Tokens are protected by DPAPI for the current Windows user; they are not logged or written in plaintext.
- Removing credentials in the app only removes this computer's local copy. To revoke the server-side device/session, revoke the device in PersonalHub.
- Manual access-token entry remains available for diagnostics, but it has no automatic refresh.

Never put the administrator token into DayBell or share a pairing code. Treat the pairing code as a short-lived credential.
