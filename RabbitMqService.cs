using System.Text;
using System.Text.Json;
using RabbitMQ.Client;

namespace TaskApi;

public interface IMessagePublisher
{
    Task PublishTaskCompletedAsync(TaskItem task);
}

public class RabbitMqPublisher : IMessagePublisher, IAsyncDisposable
{
    private readonly ILogger<RabbitMqPublisher> _logger;
    private IConnection? _connection;
    private IChannel? _channel;

    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;

    private readonly string _host;
    private readonly string _exchange = "task.events";
    private readonly string _routingKey = "task.completed";

    public RabbitMqPublisher(IConfiguration config, ILogger<RabbitMqPublisher> logger)
    {
        _logger = logger;
        _host = config["RabbitMQ:Host"] ?? "localhost";
    }

    private async Task EnsureInitializedAsync()
    {
        if (_initialized) return;

        await _initLock.WaitAsync();
        try
        {
            if (_initialized) return;

            var factory = new ConnectionFactory { HostName = _host };
            _connection = await factory.CreateConnectionAsync();
            _channel = await _connection.CreateChannelAsync();

            await _channel.ExchangeDeclareAsync(
                exchange: _exchange,
                type: ExchangeType.Topic,
                durable: true);

            _initialized = true;
            _logger.LogInformation("RabbitMQ подключён к {Host}", _host);
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task PublishTaskCompletedAsync(TaskItem task)
    {
        try
        {
            await EnsureInitializedAsync();

            var message = new
            {
                taskId = task.Id,
                title = task.Title,
                completedAt = task.CompletedAt,
                priority = task.Priority.ToString()
            };

            var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message));

            var props = new BasicProperties
            {
                ContentType = "application/json",
                DeliveryMode = DeliveryModes.Persistent
            };

            await _channel!.BasicPublishAsync(
                exchange: _exchange,
                routingKey: _routingKey,
                mandatory: false,
                basicProperties: props,
                body: body);

            _logger.LogInformation("Сообщение отправлено в RabbitMQ: taskId={TaskId}", task.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to publish message to RabbitMQ for taskId={TaskId}", task.Id);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_channel is not null)
        {
            await _channel.CloseAsync();
            await _channel.DisposeAsync();
        }

        if (_connection is not null)
        {
            await _connection.CloseAsync();
            await _connection.DisposeAsync();
        }

        _initLock.Dispose();
    }
}
