using System.Net;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using Battelship.UI.Lobby;
using Battleship.Core.Global;
using Battleship.Core.Network;
using Battleship.UI.Navi;
using Battleship.UI.Resources.Components;

namespace Battleship.UI.Lobby
{
    /// <summary>
    /// Lists available MQTT sessions and hands a paired transport to the game pages.
    /// </summary>
    public partial class OnlinePage : Page
    {
        private ExchangeHandler? exchangeHandler;
        private MqttLobbyService? lobbyService;
        private CancellationTokenSource? operationCancellation;
        private Task cleanupTask = Task.CompletedTask;
        private bool isBusy;
        private bool isActive;
        private bool transportTransferred;
        private static OnlinePage? instance;

        public static OnlinePage Instance => instance ??= new OnlinePage();

        private OnlinePage()
        {
            InitializeComponent();
        }

        private async void Page_Loaded(object sender, RoutedEventArgs e)
        {
            isActive = true;
            transportTransferred = false;
            await cleanupTask;
            if (isActive && PublicRadioButton.IsChecked == true)
                await StartLobbyAsync();
            UpdateButtons();
        }

        private async void Page_Unloaded(object sender, RoutedEventArgs e)
        {
            isActive = false;
            operationCancellation?.Cancel();
            cleanupTask = ReleaseConnectionAsync(transportTransferred);
            await cleanupTask;
        }

        private async Task StartLobbyAsync()
        {
            if (lobbyService != null || !isActive)
                return;

            isBusy = true;
            StatusText.Text = "Verbindung zum MQTT-Broker wird aufgebaut …";
            UpdateButtons();
            var service = new MqttLobbyService(Variables.Username, VerifySecurityCodeAsync);
            lobbyService = service;
            service.SessionsChanged += HandleSessionsChanged;
            service.PeerJoined += HandlePeerJoined;
            service.ConnectionLost += HandleBrokerDisconnect;
            service.SecurityVerificationFailed += HandleSecurityVerificationFailed;
            try
            {
                await service.ConnectLobbyAsync();
                if (lobbyService != service || !isActive)
                    return;
                StatusText.Text = "Session starten oder ein offenes Spiel auswählen und beitreten.";
                RefreshSessions();
            }
            catch (Exception)
            {
                if (lobbyService == service && isActive)
                {
                    await ReleaseConnectionAsync(false);
                    StatusText.Text = "Der MQTT-Broker ist nicht erreichbar. Erneut verbinden oder später versuchen.";
                }
            }
            finally
            {
                isBusy = false;
                UpdateButtons();
            }
        }

        private void HandleSessionsChanged()
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                if (isActive)
                    RefreshSessions();
            });
        }

        private async Task<bool> VerifySecurityCodeAsync(string code, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Dialog? verificationDialog = null;
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (!isActive || lobbyService == null || cancellationToken.IsCancellationRequested)
                {
                    completion.TrySetCanceled(cancellationToken);
                    return;
                }
                StatusText.Text = "Sicherheitscode mit dem Mitspieler vergleichen …";
                verificationDialog = Dialog.Show(Dialog.DialogType.Warning, Dialog.ButtonType.YesNo,
                    "Sicherheitscode vergleichen",
                    code + "\nVergleicht alle Gruppen telefonisch oder persönlich, nicht im Spiel."
                    + "\nSind beide Codes identisch? Sonst Nein wählen.",
                    result =>
                    {
                        if (!isActive || cancellationToken.IsCancellationRequested)
                        {
                            completion.TrySetCanceled(cancellationToken);
                            return;
                        }
                        bool confirmed = result == Dialog.Result.Yes;
                        StatusText.Text = confirmed
                            ? "Sicherheitscode bestätigt. Warte auf die Bestätigung des Mitspielers …"
                            : "Sicherheitsprüfung abgebrochen. Es werden keine Spieldaten übertragen.";
                        completion.TrySetResult(confirmed);
                    });
            });
            using var registration = cancellationToken.Register(() =>
            {
                completion.TrySetCanceled(cancellationToken);
                _ = Application.Current.Dispatcher.InvokeAsync(() => verificationDialog?.Close());
            });
            try
            {
                return await completion.Task.ConfigureAwait(false);
            }
            finally
            {
                // Close only this prompt so a timed-out handshake cannot block the page.
                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    verificationDialog?.Close();
                    if (isActive && cancellationToken.IsCancellationRequested)
                        StatusText.Text = "Sicherheitsprüfung abgebrochen oder Zeitlimit erreicht.";
                });
            }
        }

        private void RefreshSessions()
        {
            string? selectedId = (SessionList.SelectedItem as OnlineSession)?.SessionId;
            SessionList.ItemsSource = lobbyService?.Sessions;
            SessionList.SelectedItem = lobbyService?.Sessions.FirstOrDefault(s => s.SessionId == selectedId);
            EmptySessionsText.Visibility = SessionList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateButtons();
        }

        private void HandlePeerJoined()
        {
            // Install the exchange handler before the first authenticated CONNECT is delivered.
            Application.Current.Dispatcher.Invoke(() =>
            {
                if (!isActive || lobbyService == null)
                    return;
                AttachExchangeHandler(new ExchangeHandler(lobbyService, Variables.Username, true));
                StatusText.Text = "Mitspieler verbindet sich …";
                UpdateButtons();
            });
        }

        private void AttachExchangeHandler(ExchangeHandler handler)
        {
            exchangeHandler = handler;
            handler.OnConnect += HandleConnect;
            handler.OnConnectAck += HandleConnAck;
            handler.OnSettings += HandleSettings;
            handler.OnTimeout += HandleTimeout;
            handler.OnDisconnect += HandleDisconnect;
        }

        private void DetachExchangeHandler()
        {
            if (exchangeHandler == null)
                return;
            exchangeHandler.OnConnect -= HandleConnect;
            exchangeHandler.OnConnectAck -= HandleConnAck;
            exchangeHandler.OnSettings -= HandleSettings;
            exchangeHandler.OnTimeout -= HandleTimeout;
            exchangeHandler.OnDisconnect -= HandleDisconnect;
        }

        private void HandleConnect()
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                if (!isActive || exchangeHandler == null)
                    return;
                var handler = exchangeHandler;
                DetachExchangeHandler();
                transportTransferred = true;
                Navigation.NavigateTo(new GameSettingsPage(handler));
            });
        }

        private void HandleConnAck()
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                StatusText.Text = "Verbunden. Der Host legt die Spieleinstellungen fest …";
                UpdateButtons();
            });
        }

        private void HandleSettings(int size, bool hitBonus, bool restrictedArea,
            int carrierAmount, int battleshipAmount, int cruiserAmount,
            int submarineAmount, int destroyerAmount)
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                if (!isActive || exchangeHandler == null)
                    return;
                GameSetting gameSetting = new(GameSetting.Mode.PlayerVsPlayer, size, null,
                    hitBonus, restrictedArea, battleshipAmount, cruiserAmount,
                    submarineAmount, destroyerAmount, carrierAmount: carrierAmount);
                var handler = exchangeHandler;
                DetachExchangeHandler();
                transportTransferred = true;
                Navigation.NavigateTo(new FleetManagerPage(gameSetting, handler));
            });
        }

        private void HandleBrokerDisconnect() => HandleConnectionFailure("Die Verbindung zum MQTT-Broker wurde unterbrochen.");
        private void HandleDisconnect() => HandleConnectionFailure("Der Gegner hat das Spiel verlassen.");
        private void HandleTimeout() => HandleConnectionFailure("Der Gegner antwortet nicht mehr.");

        private void HandleSecurityVerificationFailed()
        {
            Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (!isActive || transportTransferred)
                    return;
                StatusText.Text = "Sicherheitsprüfung abgebrochen oder Zeitlimit erreicht. Die Spielverbindung wurde nicht freigegeben.";
                UpdateButtons();
            });
        }

        private void HandleConnectionFailure(string message)
        {
            Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                if (!isActive || transportTransferred)
                    return;
                await ReleaseConnectionAsync(false);
                StatusText.Text = message;
                UpdateButtons();
                Dialog.Show(Dialog.DialogType.Info, Dialog.ButtonType.Ok, "Verbindung beendet", message);
            });
        }

        private void UpdateButtons()
        {
            if (ConnectButton == null)
                return;
            bool online = PublicRadioButton.IsChecked == true;
            bool paired = exchangeHandler != null || lobbyService?.IsPaired == true;
            bool hosting = lobbyService?.IsHosting == true;
            ConnectButton.Content = online ? (lobbyService == null ? "Erneut verbinden" : "Beitreten") : "Verbinden";
            ConnectButton.IsEnabled = !isBusy && !paired && (!online || lobbyService == null || (!hosting && SessionList.SelectedItem != null));
            PrivateGameButton.Content = online ? (hosting ? "Session beenden" : "Session starten") : "Spiel erstellen";
            PrivateGameButton.IsEnabled = !isBusy && !paired && (!online || lobbyService != null);
            SessionList.IsEnabled = !isBusy && !paired && !hosting;
            PublicRadioButton.IsEnabled = !isBusy && !paired && !hosting;
            PrivateRadioButton.IsEnabled = !isBusy && !paired && !hosting;
        }

        private async void OnlineModusClick(object sender, RoutedEventArgs e)
        {
            if (PublicSettings == null)
                return;
            bool online = PublicRadioButton.IsChecked == true;
            PublicSettings.Visibility = online ? Visibility.Visible : Visibility.Collapsed;
            PrivateSettings.Visibility = online ? Visibility.Collapsed : Visibility.Visible;
            await ReleaseConnectionAsync(false);
            if (online && isActive)
                await StartLobbyAsync();
            else
                StatusText.Text = "Lokales Spiel über IP-Adresse und Port.";
            UpdateButtons();
        }

        private bool TryGetLocalEndpoint(out IPAddress? address, out int port)
        {
            bool validAddress = IPAddress.TryParse(IPAddressInput.Text, out address);
            bool validPort = int.TryParse(PortInput.Text, out port) && port >= 1024 && port <= 65535;
            if (!validAddress || !validPort)
                Dialog.Show(Dialog.DialogType.Error, Dialog.ButtonType.Ok, "Ungültige Verbindung",
                    "Bitte eine gültige IP-Adresse und einen Port zwischen 1024 und 65535 eingeben.");
            return validAddress && validPort;
        }

        private async void ConnectButtonClick(object sender, RoutedEventArgs e)
        {
            if (PublicRadioButton.IsChecked == true && lobbyService == null)
            {
                await StartLobbyAsync();
                return;
            }

            isBusy = true;
            operationCancellation = new CancellationTokenSource();
            UpdateButtons();
            try
            {
                if (PublicRadioButton.IsChecked == true)
                {
                    if (SessionList.SelectedItem is not OnlineSession session || lobbyService == null)
                        return;
                    var service = lobbyService;
                    StatusText.Text = $"Beitritt zu {session.HostName} …";
                    await service.JoinAsync(session, operationCancellation.Token);
                    if (!isActive || lobbyService != service)
                        return;
                    AttachExchangeHandler(new ExchangeHandler(service, Variables.Username, false));
                }
                else
                {
                    if (!TryGetLocalEndpoint(out var address, out int port))
                        return;
                    AttachExchangeHandler(new ExchangeHandler(address!, port, Variables.Username, false));
                }
                StatusText.Text = "Verbindung zum Host wird hergestellt …";
                await exchangeHandler!.Connect();
            }
            catch (OperationCanceledException)
            {
                if (isActive)
                    StatusText.Text = "Beitritt abgebrochen.";
            }
            catch (CryptographicException)
            {
                if (isActive)
                {
                    await ReleaseConnectionAsync(false);
                    if (PublicRadioButton.IsChecked == true)
                        await StartLobbyAsync();
                    StatusText.Text = "Sicherheitsprüfung fehlgeschlagen oder abgebrochen. Bitte erneut beitreten.";
                    Dialog.Show(Dialog.DialogType.Warning, Dialog.ButtonType.Ok, "Sicherheitsprüfung abgebrochen",
                        "Beide Spieler müssen denselben vollständigen Sicherheitscode unabhängig vergleichen und bestätigen. Die Spielverbindung wurde nicht freigegeben.");
                }
            }
            catch (TimeoutException)
            {
                if (isActive)
                {
                    await ReleaseConnectionAsync(false);
                    if (PublicRadioButton.IsChecked == true)
                        await StartLobbyAsync();
                    StatusText.Text = "Beitritt oder Sicherheitsprüfung hat zu lange gedauert. Bitte erneut versuchen.";
                }
            }
            catch (Exception)
            {
                if (isActive)
                {
                    await ReleaseConnectionAsync(false);
                    StatusText.Text = "Beitritt fehlgeschlagen. Die Session ist eventuell bereits belegt oder nicht mehr erreichbar.";
                    if (PublicRadioButton.IsChecked == true)
                        await StartLobbyAsync();
                    Dialog.Show(Dialog.DialogType.Info, Dialog.ButtonType.Ok, "Beitritt fehlgeschlagen",
                        "Die Session ist eventuell bereits belegt oder nicht mehr erreichbar. Bitte erneut auswählen.");
                }
            }
            finally
            {
                operationCancellation?.Dispose();
                operationCancellation = null;
                isBusy = false;
                UpdateButtons();
            }
        }

        private async void PrivateGameButton_Click(object sender, RoutedEventArgs e)
        {
            isBusy = true;
            UpdateButtons();
            try
            {
                if (PublicRadioButton.IsChecked == true)
                {
                    if (lobbyService == null)
                        return;
                    if (lobbyService.IsHosting)
                    {
                        await lobbyService.StopHostingAsync();
                        StatusText.Text = "Session beendet. Du kannst erneut hosten oder einem Spiel beitreten.";
                    }
                    else
                    {
                        await lobbyService.HostAsync();
                        StatusText.Text = "Deine Session ist sichtbar. Warte auf einen Mitspieler …";
                    }
                }
                else
                {
                    if (!TryGetLocalEndpoint(out var address, out int port))
                        return;
                    AttachExchangeHandler(new ExchangeHandler(address!, port, Variables.Username, true));
                    StatusText.Text = "Warte auf einen lokalen Mitspieler …";
                    await exchangeHandler.Connect();
                }
            }
            catch (Exception)
            {
                await ReleaseConnectionAsync(false);
                StatusText.Text = "Die Session konnte nicht gestartet werden. Bitte erneut verbinden.";
            }
            finally
            {
                isBusy = false;
                UpdateButtons();
            }
        }

        private void SessionList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

        private async Task ReleaseConnectionAsync(bool transfer)
        {
            var handler = exchangeHandler;
            var service = lobbyService;
            DetachExchangeHandler();
            exchangeHandler = null;
            lobbyService = null;
            if (service != null)
            {
                service.SessionsChanged -= HandleSessionsChanged;
                service.PeerJoined -= HandlePeerJoined;
                service.ConnectionLost -= HandleBrokerDisconnect;
                service.SecurityVerificationFailed -= HandleSecurityVerificationFailed;
            }
            if (!transfer)
            {
                try
                {
                    if (handler != null)
                        await handler.Close();
                    else if (service != null)
                        await service.Disconnect();
                }
                catch (Exception)
                {
                    // The page can still be left when the broker is unavailable.
                }
            }
            SessionList.ItemsSource = null;
        }

        private async void BackButton_Click(object sender, RoutedEventArgs e)
        {
            operationCancellation?.Cancel();
            if (exchangeHandler != null)
            {
                try { await exchangeHandler.SendDisconnect(); }
                catch (Exception) { }
            }
            await ReleaseConnectionAsync(false);
            Navigation.NavigateBack();
        }
    }
}
