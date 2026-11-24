using System;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using client.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SharedModels;

namespace client.ViewModels;

public partial class DashboardViewModel : ViewModelBase
{
    private readonly TcpNetworkService _networkService;

    [ObservableProperty]
    private string _localId = string.Empty;

    [ObservableProperty]
    private string _targetId = string.Empty;

    [ObservableProperty]
    private string _connectionStatus = "Ready to connect";

    [ObservableProperty]
    private bool _requestElevation = true;

    [ObservableProperty]
    private bool _clipboardSync = true;

    [ObservableProperty]
    private bool _isSettingsOpen = false;

    [ObservableProperty]
    private bool _hasIncomingRequest = false;

    [ObservableProperty]
    private string _incomingRequesterId = string.Empty;

    [ObservableProperty]
    private bool _isInActiveSession = false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SessionBannerText))]
    private string _activePartnerId = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SessionBannerText))]
    private string _sessionRole = string.Empty;

    public string SessionBannerText => SessionRole == "Controller"
        ? $"Active Relay Session: Controlling {ActivePartnerId}"
        : $"Active Relay Session: Sharing screen with {ActivePartnerId}";

    public DashboardViewModel(TcpNetworkService networkService)
    {
        _networkService = networkService;
        _networkService.OnDataReceived += HandleDataReceived;
    }

    public void InitializeSession()
    {
        LocalId = _networkService.LocalSessionId;
        ConnectionStatus = "Ready to connect";
        HasIncomingRequest = false;
        IsInActiveSession = false;
    }

    [RelayCommand]
    private void ShowHome()
    {
        IsSettingsOpen = false;
    }

    [RelayCommand]
    private void ShowSettings()
    {
        IsSettingsOpen = true;
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (string.IsNullOrWhiteSpace(TargetId))
        {
            ConnectionStatus = "Please enter a valid Target ID.";
            return;
        }

        ConnectionStatus = $"Contacting node {TargetId}...";

        await SendJsonMessageAsync(new TcpMessage
        {
            Action = "RequestRemoteConnection",
            Username = LocalId,
            MessageText = TargetId
        });
    }

    [RelayCommand]
    private async Task AcceptConnectionAsync()
    {
        string requesterId = IncomingRequesterId;
        HasIncomingRequest = false;

        await SendJsonMessageAsync(new TcpMessage
        {
            Action = "ConnectionDecision",
            Username = requesterId,
            Success = true
        });
    }

    [RelayCommand]
    private async Task DeclineConnectionAsync()
    {
        string requesterId = IncomingRequesterId;
        HasIncomingRequest = false;
        IncomingRequesterId = string.Empty;

        await SendJsonMessageAsync(new TcpMessage
        {
            Action = "ConnectionDecision",
            Username = requesterId,
            Success = false
        });
    }

    [RelayCommand]
    private async Task EndSessionAsync()
    {
        await SendJsonMessageAsync(new TcpMessage
        {
            Action = "EndSession"
        });
    }

    [RelayCommand]
    private async Task CopyIdAsync()
    {
        if (string.IsNullOrEmpty(LocalId)) return;

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
            desktop.MainWindow?.Clipboard != null)
        {
            await desktop.MainWindow.Clipboard.SetTextAsync(LocalId);
            ConnectionStatus = "Local ID copied to clipboard!";
        }
    }

    private async Task SendJsonMessageAsync(TcpMessage message)
    {
        try
        {
            string json = JsonSerializer.Serialize(message);
            byte[] data = Encoding.UTF8.GetBytes(json);
            await _networkService.SendAsync(data);
        }
        catch
        {
            ConnectionStatus = "Network error. Connection to server lost.";
        }
    }

    private static void BringWindowToFront()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
            desktop.MainWindow != null)
        {
            desktop.MainWindow.Activate();
        }
    }

    private void HandleDataReceived(byte[] data)
    {
        string jsonString = Encoding.UTF8.GetString(data);

        try
        {
            var message = JsonSerializer.Deserialize<TcpMessage>(jsonString);
            if (message == null) return;

            Dispatcher.UIThread.Post(() =>
            {
                switch (message.Action)
                {
                    case "IncomingConnection":
                        IncomingRequesterId = message.Username;
                        HasIncomingRequest = true;
                        ConnectionStatus = $"Incoming request from {message.Username}...";
                        BringWindowToFront();
                        break;

                    case "SessionStarted":
                        HasIncomingRequest = false;
                        IsInActiveSession = true;
                        ActivePartnerId = message.Username;
                        SessionRole = message.MessageText;
                        ConnectionStatus = $"Connected with {ActivePartnerId} ({SessionRole})";
                        break;

                    case "SessionEnded":
                        IsInActiveSession = false;
                        ActivePartnerId = string.Empty;
                        SessionRole = string.Empty;
                        ConnectionStatus = message.MessageText;
                        break;

                    case "Response":
                        if (message.MessageText == LocalId || message.MessageText == _networkService.LocalSessionId)
                        {
                            ConnectionStatus = "Ready to connect";
                            return;
                        }

                        ConnectionStatus = message.Success ? $"✅ {message.MessageText}" : $"❌ {message.MessageText}";
                        break;
                }
            });
        }
        catch
        {
            Dispatcher.UIThread.Post(() =>
            {
                ConnectionStatus = "Error reading server message.";
            });
        }
    }
}