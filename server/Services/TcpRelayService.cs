using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Server.Data;
// אם UserEntity נמצא אצלך בתיקיית Models, הסר את ההערה מהשורה הבאה:
// using Server.Models;
using SharedModels;

namespace Server.Services;

public class TcpRelayService : BackgroundService
{
    private const byte PacketTypeJson = 1;
    private const byte PacketTypeBinaryFrame = 2;
    private const int MaxPacketSize = 10 * 1024 * 1024; // 10MB max per frame

    private readonly ILogger<TcpRelayService> _logger;
    private readonly IServiceScopeFactory _scopeFactory;

    // מיפוי ממזהה מנורמל (בלי רווחים) לחיבור הפעיל שלו
    private static readonly ConcurrentDictionary<string, ClientConnection> _activeConnections = new();

    // מיפוי דו-כיווני של סשנים פעילים: Host <-> Controller
    private static readonly ConcurrentDictionary<string, string> _activeSessions = new();

    private class ClientConnection
    {
        public TcpClient Client { get; }
        public string DisplayId { get; set; } = string.Empty;
        public SemaphoreSlim WriteLock { get; } = new(1, 1);

        public ClientConnection(TcpClient client)
        {
            Client = client;
        }
    }

    public TcpRelayService(ILogger<TcpRelayService> logger, IServiceScopeFactory scopeFactory)
    {
        _logger = logger;
        _scopeFactory = scopeFactory;
    }

    private static string NormalizeId(string? id)
    {
        return (id ?? string.Empty).Replace(" ", "").Trim();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var listener = new TcpListener(IPAddress.Any, 5000);
        listener.Start();
        _logger.LogInformation("TCP Server is listening on port 5000 (Framed Relay Mode)...");

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stoppingToken);
                _ = HandleClientAsync(client, stoppingToken);
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int totalRead = 0;
        while (totalRead < count)
        {
            int bytesRead = await stream.ReadAsync(buffer, totalRead, count - totalRead, ct);
            if (bytesRead == 0) return false; // החיבור נסגר בצורה מסודרת
            totalRead += bytesRead;
        }
        return true;
    }

    private static async Task SendPacketAsync(ClientConnection conn, byte packetType, byte[] payload, CancellationToken ct)
    {
        await conn.WriteLock.WaitAsync(ct);
        try
        {
            var stream = conn.Client.GetStream();
            byte[] header = new byte[5];
            byte[] lengthBytes = BitConverter.GetBytes(payload.Length);
            Buffer.BlockCopy(lengthBytes, 0, header, 0, 4);
            header[4] = packetType;

            await stream.WriteAsync(header, 0, 5, ct);
            if (payload.Length > 0)
            {
                await stream.WriteAsync(payload, 0, payload.Length, ct);
            }
        }
        finally
        {
            conn.WriteLock.Release();
        }
    }

    private static Task SendJsonAsync(ClientConnection conn, TcpMessage message, CancellationToken ct)
    {
        byte[] payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message));
        return SendPacketAsync(conn, PacketTypeJson, payload, ct);
    }

    private async Task<string> GenerateUniquePermanentIdAsync(AppDbContext db)
    {
        string newId;
        bool exists;
        do
        {
            newId = Random.Shared.Next(100000000, 999999999).ToString("000 000 000");
            exists = await db.Users.AnyAsync(u => u.PermanentId == newId);
        }
        while (exists);

        return newId;
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        var connection = new ClientConnection(client);
        string? currentNormalizedId = null;

        using (client)
        {
            var stream = client.GetStream();
            byte[] headerBuffer = new byte[5];

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    // שלב 1: קריאת 5 בתי הכותרת (4 אורך + 1 סוג חבילה)
                    bool hasHeader = await ReadExactAsync(stream, headerBuffer, 5, cancellationToken);
                    if (!hasHeader) break;

                    int payloadLength = BitConverter.ToInt32(headerBuffer, 0);
                    byte packetType = headerBuffer[4];

                    if (payloadLength < 0 || payloadLength > MaxPacketSize)
                    {
                        _logger.LogWarning("Invalid packet size received: {Size}", payloadLength);
                        break;
                    }

                    // שלב 2: קריאת גוף החבילה במלואו לפי האורך שהוכרז
                    byte[] payload = new byte[payloadLength];
                    if (payloadLength > 0)
                    {
                        bool hasPayload = await ReadExactAsync(stream, payload, payloadLength, cancellationToken);
                        if (!hasPayload) break;
                    }

                    // ערוץ מהיר: העברה ישירה של פריים בינארי (תמונת מסך) לשותף בסשן
                    if (packetType == PacketTypeBinaryFrame)
                    {
                        if (currentNormalizedId != null &&
                            _activeSessions.TryGetValue(currentNormalizedId, out var partnerId) &&
                            _activeConnections.TryGetValue(partnerId, out var partnerConn))
                        {
                            await SendPacketAsync(partnerConn, PacketTypeBinaryFrame, payload, cancellationToken);
                        }
                        continue;
                    }

                    // ערוץ בקרה: הודעת JSON
                    string jsonString = Encoding.UTF8.GetString(payload);
                    var request = JsonSerializer.Deserialize<TcpMessage>(jsonString);
                    if (request == null) continue;

                    switch (request.Action)
                    {
                        case "Register":
                        case "Login":
                        {
                            var authResult = await ProcessAuthRequestAsync(request);
                            if (authResult.Response.Success && request.Action == "Login")
                            {
                                connection.DisplayId = authResult.PermanentId;
                                currentNormalizedId = NormalizeId(authResult.PermanentId);
                                _activeConnections[currentNormalizedId] = connection;
                                _logger.LogInformation("User {User} logged in. Permanent ID: {Id}", request.Username, connection.DisplayId);
                            }

                            await SendJsonAsync(connection, authResult.Response, cancellationToken);
                            break;
                        }

                        case "RequestRemoteConnection":
                            await HandleConnectionRequestAsync(request, connection, currentNormalizedId, cancellationToken);
                            break;

                        case "ConnectionDecision":
                            await HandleConnectionDecisionAsync(request, connection, currentNormalizedId, cancellationToken);
                            break;

                        case "EndSession":
                            await HandleEndSessionAsync(currentNormalizedId, "The remote peer ended the session.", cancellationToken);
                            break;

                        case "RemoteInput":
                            // מוכן מראש לשלב השליטה בעכבר ובמקלדת
                            if (currentNormalizedId != null &&
                                _activeSessions.TryGetValue(currentNormalizedId, out var targetPartnerId) &&
                                _activeConnections.TryGetValue(targetPartnerId, out var targetPartnerConn))
                            {
                                await SendPacketAsync(targetPartnerConn, PacketTypeJson, payload, cancellationToken);
                            }
                            break;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError("Client error ({Id}): {Message}", connection.DisplayId, ex.Message);
            }
            finally
            {
                if (currentNormalizedId != null)
                {
                    await HandleEndSessionAsync(currentNormalizedId, "The remote peer disconnected unexpectedly.", CancellationToken.None);
                    _activeConnections.TryRemove(currentNormalizedId, out _);
                    _logger.LogInformation("ID {Id} disconnected from routing table.", connection.DisplayId);
                }
            }
        }
    }

    private async Task HandleConnectionRequestAsync(TcpMessage request, ClientConnection senderConn, string? senderNormalizedId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(senderNormalizedId)) return;

        string targetRaw = request.MessageText;
        string targetNormalized = NormalizeId(targetRaw);

        if (targetNormalized == senderNormalizedId)
        {
            await SendJsonAsync(senderConn, new TcpMessage
            {
                Action = "Response",
                Success = false,
                MessageText = "You cannot connect to your own machine."
            }, ct);
            return;
        }

        if (!_activeConnections.TryGetValue(targetNormalized, out var targetConn))
        {
            await SendJsonAsync(senderConn, new TcpMessage
            {
                Action = "Response",
                Success = false,
                MessageText = $"Device ID {targetRaw} is offline."
            }, ct);
            return;
        }

        if (_activeSessions.ContainsKey(targetNormalized) || _activeSessions.ContainsKey(senderNormalizedId))
        {
            await SendJsonAsync(senderConn, new TcpMessage
            {
                Action = "Response",
                Success = false,
                MessageText = "One of the devices is already in an active session."
            }, ct);
            return;
        }

        // שליחת בקשת האישור לצד הנשלט (Host)
        await SendJsonAsync(targetConn, new TcpMessage
        {
            Action = "IncomingConnection",
            Username = senderConn.DisplayId,
            MessageText = $"Device {senderConn.DisplayId} wants to connect to your computer."
        }, ct);

        // עדכון למבקש שהוא ממתין לתשובה
        await SendJsonAsync(senderConn, new TcpMessage
        {
            Action = "Response",
            Success = true,
            MessageText = $"Waiting for {targetConn.DisplayId} to accept..."
        }, ct);
    }

    private async Task HandleConnectionDecisionAsync(TcpMessage decision, ClientConnection hostConn, string? hostNormalizedId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(hostNormalizedId)) return;

        string requesterNormalized = NormalizeId(decision.Username);
        if (!_activeConnections.TryGetValue(requesterNormalized, out var requesterConn))
        {
            await SendJsonAsync(hostConn, new TcpMessage
            {
                Action = "Response",
                Success = false,
                MessageText = "The requesting device went offline."
            }, ct);
            return;
        }

        if (decision.Success)
        {
            // פתיחת מנהרת Relay דו-כיוונית בין השניים
            _activeSessions[hostNormalizedId] = requesterNormalized;
            _activeSessions[requesterNormalized] = hostNormalizedId;

            _logger.LogInformation("Session established: {Controller} <-> {Host}", requesterConn.DisplayId, hostConn.DisplayId);

            // עדכון הצד השולט (Controller)
            await SendJsonAsync(requesterConn, new TcpMessage
            {
                Action = "SessionStarted",
                Success = true,
                Username = hostConn.DisplayId,
                MessageText = "Controller"
            }, ct);

            // עדכון הצד הנשלט (Host)
            await SendJsonAsync(hostConn, new TcpMessage
            {
                Action = "SessionStarted",
                Success = true,
                Username = requesterConn.DisplayId,
                MessageText = "Host"
            }, ct);
        }
        else
        {
            await SendJsonAsync(requesterConn, new TcpMessage
            {
                Action = "Response",
                Success = false,
                MessageText = $"Device {hostConn.DisplayId} declined your request."
            }, ct);

            await SendJsonAsync(hostConn, new TcpMessage
            {
                Action = "Response",
                Success = false,
                MessageText = "Connection request declined."
            }, ct);
        }
    }

    private async Task HandleEndSessionAsync(string? initiatorNormalizedId, string reason, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(initiatorNormalizedId)) return;

        if (_activeSessions.TryRemove(initiatorNormalizedId, out var partnerNormalizedId))
        {
            _activeSessions.TryRemove(partnerNormalizedId, out _);

            if (_activeConnections.TryGetValue(partnerNormalizedId, out var partnerConn))
            {
                try
                {
                    await SendJsonAsync(partnerConn, new TcpMessage
                    {
                        Action = "SessionEnded",
                        Success = true,
                        MessageText = reason
                    }, ct);
                }
                catch
                {
                    // השותף כבר התנתק
                }
            }

            if (_activeConnections.TryGetValue(initiatorNormalizedId, out var initiatorConn) && initiatorConn.Client.Connected)
            {
                try
                {
                    await SendJsonAsync(initiatorConn, new TcpMessage
                    {
                        Action = "SessionEnded",
                        Success = true,
                        MessageText = "Session ended."
                    }, ct);
                }
                catch
                {
                    // החיבור נסגר
                }
            }
        }
    }

    private async Task<(TcpMessage Response, string PermanentId)> ProcessAuthRequestAsync(TcpMessage request)
    {
        string permanentId = string.Empty;
        var response = new TcpMessage { Action = "Response" };
        var passwordHasher = new PasswordHasher<UserEntity>();

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        if (request.Action == "Register")
        {
            if (await db.Users.AnyAsync(u => u.Username == request.Username))
            {
                response.Success = false;
                response.MessageText = "User already exists.";
                return (response, permanentId);
            }

            var newUser = new UserEntity { Username = request.Username };
            newUser.PasswordHash = passwordHasher.HashPassword(newUser, request.Password);
            newUser.PermanentId = await GenerateUniquePermanentIdAsync(db);

            db.Users.Add(newUser);
            await db.SaveChangesAsync();

            response.Success = true;
            response.MessageText = "Account created successfully!";
        }
        else if (request.Action == "Login")
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Username == request.Username);
            if (user != null && passwordHasher.VerifyHashedPassword(user, user.PasswordHash, request.Password) == PasswordVerificationResult.Success)
            {
                response.Success = true;
                permanentId = user.PermanentId;
                response.MessageText = permanentId;
            }
            else
            {
                response.Success = false;
                response.MessageText = "Invalid username or password.";
            }
        }

        return (response, permanentId);
    }
}