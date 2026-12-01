using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DayBell.Core.Persistence;
using DayBell.Windows.Diagnostics;

namespace DayBell.Windows.Sync;

/// <summary>Bounded WebSocket sessions with durable snapshot/replay application and ACK.</summary>
public sealed class PersonalHubRealtimeSync(
    IDayBellStore store,
    PersonalHubCredentials credentials,
    Func<Task>? onStateChanged = null,
    Action<bool>? onConnectionStateChanged = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan SessionLimit = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(15);
    private const int MaxFrameBytes = 64 * 1024;

    public async Task RunSessionAsync(CancellationToken cancellationToken = default)
    {
        using var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        try
        {
            DiagnosticLog.Write("WebSocket", "Session starting; loading local realtime cursor.");
            var previousState = await store.GetLatestRealtimeSyncStateAsync(cancellationToken);
            var endpoint = PersonalHubEndpoint.Normalize(credentials.BaseUrl);
            var httpUri = new Uri(endpoint);
            var builder = new UriBuilder(httpUri)
            {
                Scheme = httpUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
                Path = httpUri.AbsolutePath.TrimEnd('/') + "/v1/realtime/ws"
            };
            DiagnosticLog.Write("WebSocket", $"Connecting to {builder.Uri.Scheme}://{builder.Uri.Host}:{builder.Uri.Port}{builder.Uri.AbsolutePath}; previous cursor={(previousState?.LastSequence.ToString() ?? "none")}.");
            await socket.ConnectAsync(builder.Uri, cancellationToken);
            DiagnosticLog.Write("WebSocket", $"Transport connected; state={socket.State}.");
            await SendAsync(socket, new
            {
                type = "auth",
                protocol_version = 1,
                access_token = credentials.Token,
                sync_mode = previousState is null ? "snapshot" : "replay"
            }, cancellationToken);

            DiagnosticLog.Write("WebSocket", "Sending authentication frame (token value omitted).");
            using var ready = await ReceiveJsonAsync(socket, cancellationToken)
                ?? throw new InvalidOperationException("PersonalHub closed before sending the ready frame.");
            if (ready.RootElement.GetProperty("type").GetString() != "ready")
                throw new InvalidOperationException("PersonalHub did not send a WebSocket ready frame.");
            DiagnosticLog.Write("WebSocket", "Server ready frame received.");
            var userId = ready.RootElement.GetProperty("user_id").GetString()
                ?? throw new InvalidOperationException("PersonalHub ready frame has no user ID.");
            onConnectionStateChanged?.Invoke(true);

            var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint + "|" + userId)));
            var serverCursor = ready.RootElement.GetProperty("acknowledged_sequence").GetInt64();
            var awaitingSnapshot = previousState is null ||
                !string.Equals(previousState.UserId, userId, StringComparison.Ordinal) ||
                !string.Equals(previousState.CredentialFingerprint, fingerprint, StringComparison.Ordinal) ||
                serverCursor > previousState.LastSequence;
            DiagnosticLog.Write("WebSocket", $"Authenticated; sync mode={(awaitingSnapshot ? "snapshot" : "replay")}; server cursor={serverCursor}; local cursor={previousState?.LastSequence ?? 0}.");
            if (awaitingSnapshot)
                await SendAsync(socket, new { type = "snapshot", channel = "user:" + userId }, cancellationToken);

            var started = DateTimeOffset.UtcNow;
            var lastPing = started;
            while (DateTimeOffset.UtcNow - started < SessionLimit)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var frame = await ReceiveJsonAsync(socket, cancellationToken, TimeSpan.FromSeconds(5));
                if (frame is null)
                {
                    if (DateTimeOffset.UtcNow - lastPing >= PingInterval)
                    {
                        await SendAsync(socket, new { type = "ping" }, cancellationToken);
                        lastPing = DateTimeOffset.UtcNow;
                    }
                    continue;
                }

                var root = frame.RootElement;
                var type = root.GetProperty("type").GetString();
                if (type == "snapshot")
                {
                    var sequence = root.GetProperty("sequence").GetInt64();
                    DiagnosticLog.Write("WebSocket", $"Snapshot frame received; sequence={sequence}.");
                    var snapshot = PersonalHubRealtimeState.FromSnapshot(root.GetProperty("state"));
                    await store.ApplyRealtimeSnapshotAsync(snapshot, userId, fingerprint, sequence, cancellationToken);
                    if (onStateChanged is not null) await onStateChanged();
                    await SendAsync(socket, new { type = "snapshot_ack", sequence }, cancellationToken);
                    DiagnosticLog.Write("WebSocket", $"Snapshot applied and acknowledged; sequence={sequence}.");
                    awaitingSnapshot = false;
                    continue;
                }

                if (type == "snapshot_applied")
                    continue;

                if (type == "event")
                {
                    if (awaitingSnapshot) continue;
                    var sequence = root.GetProperty("sequence").GetInt64();
                    var eventType = root.GetProperty("event_type").GetString() ?? "";
                    DiagnosticLog.Write("WebSocket", $"Event received; type={eventType}; sequence={sequence}.");
                    var payload = root.GetProperty("payload");
                    var delta = PersonalHubRealtimeState.FromEvent(eventType, payload);
                    await store.ApplyRealtimeEventAsync(delta, userId, fingerprint, sequence, cancellationToken);
                    if (onStateChanged is not null && (delta.Meetings.Count > 0 || delta.RecurrenceSeries.Count > 0)) await onStateChanged();
                    await SendAsync(socket, new { type = "ack", sequence }, cancellationToken);
                    DiagnosticLog.Write("WebSocket", $"Event applied and acknowledged; sequence={sequence}.");
                    continue;
                }

                if (type == "pong" || type == "ready" || type == "acknowledged" || type == "stored")
                    continue;

                if (type == "error")
                {
                    var code = root.TryGetProperty("code", out var errorCode) ? errorCode.GetString() : "unknown";
                    var detail = root.TryGetProperty("message", out var errorMessage) ? errorMessage.GetString() : null;
                    DiagnosticLog.Write("WebSocket", $"Server error frame; code={code}; message={detail}");
                    throw new InvalidOperationException("PersonalHub realtime error: " + code + (string.IsNullOrWhiteSpace(detail) ? "" : ": " + detail));
                }
            }

            if (socket.State == WebSocketState.Open)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Bounded session complete", cancellationToken);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WebSocket", $"Session failed; socket state={socket.State}.", exception);
            throw;
        }
        finally
        {
            DiagnosticLog.Write("WebSocket", $"Session ended; socket state={socket.State}.");
            onConnectionStateChanged?.Invoke(false);
        }
    }

    private static async Task SendAsync(ClientWebSocket socket, object frame, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, JsonOptions);
        await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken);
    }

    private static async Task<JsonDocument?> ReceiveJsonAsync(
        ClientWebSocket socket, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        using var timeoutSource = timeout is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeoutSource is not null) timeoutSource.CancelAfter(timeout.GetValueOrDefault());
        var token = timeoutSource?.Token ?? cancellationToken;
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(chunk), token);
                if (result.MessageType == WebSocketMessageType.Close)
                    throw new WebSocketException("PersonalHub closed the realtime connection.");
                if (result.MessageType != WebSocketMessageType.Text)
                    throw new WebSocketException("PersonalHub sent a non-text realtime frame.");
                if (buffer.Length + result.Count > MaxFrameBytes)
                    throw new WebSocketException("PersonalHub realtime frame exceeded 64 KiB.");
                buffer.Write(chunk, 0, result.Count);
                if (result.EndOfMessage) break;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout is not null)
        {
            return null;
        }
        return JsonDocument.Parse(buffer.ToArray());
    }
}
