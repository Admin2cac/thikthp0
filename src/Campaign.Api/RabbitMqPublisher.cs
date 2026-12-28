using System.Text;
using System.Text.Json;
using BulkNotification.Shared;
using RabbitMQ.Client;

public class RabbitMqOptions
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string Username { get; set; } = "notifyapp";
    public string Password { get; set; } = "notifyapp-dev-only-change-me";
    public string VirtualHost { get; set; } = "/";
}

public class RabbitMqPublisher : IAsyncDisposable
{
    private readonly RabbitMqOptions _options;
    private readonly ILogger<RabbitMqPublisher> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    // RabbitMQ.Client channels are not safe for concurrent publishing operations.
    private readonly SemaphoreSlim _publishLock = new(1, 1);
    private IConnection? _connection;
    private IChannel? _channel;

    public RabbitMqPublisher(RabbitMqOptions options, ILogger<RabbitMqPublisher> logger)
    {
        _options = options;
        _logger = logger;
    }

    private async Task<IChannel> EnsureChannelAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (_connection is not { IsOpen: true })
            {
                var factory = new ConnectionFactory
                {
                    HostName = _options.Host,
                    Port = _options.Port,
                    UserName = _options.Username,
                    Password = _options.Password,
                    VirtualHost = _options.VirtualHost,
                    AutomaticRecoveryEnabled = true
                };

                if (_channel is not null)
                {
                    await _channel.DisposeAsync();
                    _channel = null;
                }
                if (_connection is not null)
                {
                    await _connection.DisposeAsync();
                }

                _connection = await factory.CreateConnectionAsync(cancellationToken);
                _logger.LogInformation("Connected to RabbitMQ at {Host}:{Port}", _options.Host, _options.Port);
            }

            if (_channel is not { IsOpen: true })
            {
                // Confirm tracking makes BasicPublishAsync complete only after RabbitMQ
                // acknowledges the message, and surfaces unroutable mandatory messages.
                var channelOptions = new CreateChannelOptions(
                    publisherConfirmationsEnabled: true,
                    publisherConfirmationTrackingEnabled: true);

                if (_channel is not null)
                {
                    await _channel.DisposeAsync();
                }

                _channel = await _connection.CreateChannelAsync(channelOptions, cancellationToken);

                await _channel.ExchangeDeclareAsync(
                    exchange: RabbitMqTopology.DeadLetterExchange,
                    type: ExchangeType.Direct,
                    durable: true,
                    autoDelete: false,
                    cancellationToken: cancellationToken);

                await _channel.QueueDeclareAsync(
                    queue: RabbitMqTopology.DeadLetterQueue,
                    durable: true,
                    exclusive: false,
                    autoDelete: false,
                    cancellationToken: cancellationToken);

                await _channel.QueueBindAsync(
                    queue: RabbitMqTopology.DeadLetterQueue,
                    exchange: RabbitMqTopology.DeadLetterExchange,
                    routingKey: RabbitMqTopology.DeadLetterRoutingKey,
                    cancellationToken: cancellationToken);

                var args = new Dictionary<string, object?>
                {
                    ["x-dead-letter-exchange"] = RabbitMqTopology.DeadLetterExchange,
                    ["x-dead-letter-routing-key"] = RabbitMqTopology.DeadLetterRoutingKey
                };

                await _channel.QueueDeclareAsync(
                    queue: RabbitMqTopology.JobsQueue,
                    durable: true,
                    exclusive: false,
                    autoDelete: false,
                    arguments: args,
                    cancellationToken: cancellationToken);
            }

            return _channel;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> CheckConnectionAsync(CancellationToken cancellationToken = default)
    {
        await _publishLock.WaitAsync(cancellationToken);
        try
        {
            var channel = await EnsureChannelAsync(cancellationToken);
            if (_connection is not { IsOpen: true } || !channel.IsOpen)
            {
                return false;
            }

            // Check the broker with a round-trip; IsOpen alone may remain true briefly
            // while the automatic-recovery process is reconnecting.
            await channel.QueueDeclarePassiveAsync(
                queue: RabbitMqTopology.JobsQueue,
                cancellationToken: cancellationToken);
            return true;
        }
        finally
        {
            _publishLock.Release();
        }
    }

    public async Task PublishJobAsync(NotificationJobMessage message, CancellationToken cancellationToken = default)
    {
        await _publishLock.WaitAsync(cancellationToken);
        try
        {
            var channel = await EnsureChannelAsync(cancellationToken);
            var json = JsonSerializer.Serialize(message);
            var body = Encoding.UTF8.GetBytes(json);

            var properties = new BasicProperties
            {
                ContentType = "application/json",
                DeliveryMode = DeliveryModes.Persistent,
                CorrelationId = message.CorrelationId,
                MessageId = message.DeliveryId.ToString()
            };

            await channel.BasicPublishAsync(
                exchange: "",
                routingKey: RabbitMqTopology.JobsQueue,
                mandatory: true,
                basicProperties: properties,
                body: body,
                cancellationToken: cancellationToken);
        }
        finally
        {
            _publishLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _publishLock.WaitAsync();
        try
        {
            if (_channel is not null)
            {
                await _channel.DisposeAsync();
                _channel = null;
            }

            if (_connection is not null)
            {
                await _connection.DisposeAsync();
                _connection = null;
            }
        }
        finally
        {
            _publishLock.Release();
            _publishLock.Dispose();
            _lock.Dispose();
        }
    }
}
