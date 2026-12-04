using System.IO;
using Mqtt.Client;
using Mqtt.Core;
using Mqtt.Core.ReasonCode;

namespace Battleship.Core.Network
{
    public interface IMqttLobbyConnection
    {
        event Action<string, string>? MessageReceived;
        event Action? ConnectionLost;
        Task ConnectAsync(string clientId);
        Task SubscribeAsync(string topic);
        Task PublishAsync(string topic, string payload);
        Task DisconnectAsync();
    }

    /// <summary>
    /// Adapts the MQTT client's event-based failures to awaitable operations.
    /// </summary>
    public sealed class MqttLobbyConnection : IMqttLobbyConnection
    {
        public event Action<string, string>? MessageReceived;
        public event Action? ConnectionLost;

        private readonly MqttClient client;
        private readonly string address;
        private readonly int port;
        private TaskCompletionSource<Exception> failure = NewFailure();
        private bool disconnecting;

        public MqttLobbyConnection(string address = "broker-cn.emqx.io", int port = 1883)
        {
            this.address = address;
            this.port = port;
            client = new MqttClient(new MqttOption
            {
                Version = MqttVersion.MQTT_3_1_1,
                CleanSession = true,
                WillRetain = false,
                KeepAlive = 20,
            });
            client.OnMessageReceived += (topic, message, _, _) => MessageReceived?.Invoke(topic, message);
            client.OnError += (_, message) => failure.TrySetResult(new IOException(message));
            client.OnConnectionFailed += message => failure.TrySetResult(new IOException(message));
            client.OnConnectionEstablished += (_, code) =>
            {
                if (code != ConnectReturnCode.SUCCESS)
                    failure.TrySetResult(new IOException("The MQTT broker rejected the connection."));
            };
            client.OnConnectionLost += HandleConnectionLost;
            client.OnDisconnected += _ => HandleConnectionLost();
        }

        private static TaskCompletionSource<Exception> NewFailure() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private void HandleConnectionLost()
        {
            if (disconnecting)
                return;
            failure.TrySetResult(new IOException("The MQTT connection was lost."));
            ConnectionLost?.Invoke();
        }

        private async Task RunAsync(Func<Task> operation)
        {
            // The library performs synchronous DNS validation before its first await.
            Task work = Task.Run(operation);
            await Task.WhenAny(work, failure.Task).ConfigureAwait(false);
            if (failure.Task.IsCompleted)
                throw await failure.Task.ConfigureAwait(false);
            await work.ConfigureAwait(false);
        }

        public Task ConnectAsync(string clientId)
        {
            disconnecting = false;
            failure = NewFailure();
            return RunAsync(() => client.Connect(address, port, clientId));
        }

        public Task SubscribeAsync(string topic) =>
            RunAsync(() => client.SubscribeAsync(topic, QualityOfService.AT_LEAST_ONCE));

        public Task PublishAsync(string topic, string payload) =>
            RunAsync(() => client.PublishAsync(topic, payload, QualityOfService.AT_LEAST_ONCE));

        public Task DisconnectAsync()
        {
            disconnecting = true;
            return Task.Run(client.Disconnect);
        }
    }
}
