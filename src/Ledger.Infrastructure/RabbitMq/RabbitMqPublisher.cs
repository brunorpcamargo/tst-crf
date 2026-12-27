using System.Text;
using Ledger.Infrastructure.Options;
using RabbitMQ.Client;

namespace Ledger.Infrastructure.RabbitMq;

public sealed class RabbitMqPublisher : IDisposable
{
    private readonly ConnectionFactory _factory;
    private readonly object _sync = new();
    private IConnection? _connection;
    private IModel? _channel;

    public RabbitMqPublisher(RabbitMqOptions options)
    {
        _factory = RabbitMqConnectionFactory.Create(options);
    }

    public void Publish(
        byte[] body,
        string messageId,
        string correlationId,
        string? traceParent,
        IDictionary<string, object> headers,
        string? expirationMs = null,
        string exchange = RabbitMqTopology.Exchange,
        string routingKey = RabbitMqTopology.RoutingKey,
        string retryQueue = RabbitMqTopology.RetryQueue)
    {
        lock (_sync)
        {
            var channel = EnsureChannel();
            var properties = channel.CreateBasicProperties();
            properties.Persistent = true;
            properties.MessageId = messageId;
            properties.CorrelationId = correlationId;
            properties.ContentType = "application/json";
            properties.ContentEncoding = "utf-8";
            properties.Headers = new Dictionary<string, object>(headers, StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(traceParent))
            {
                properties.Headers["traceparent"] = Encoding.UTF8.GetBytes(traceParent);
            }

            if (!string.IsNullOrWhiteSpace(expirationMs))
            {
                properties.Expiration = expirationMs;
            }

            channel.BasicPublish(
                exchange: expirationMs is null ? exchange : string.Empty,
                routingKey: expirationMs is null ? routingKey : retryQueue,
                mandatory: false,
                basicProperties: properties,
                body: body);

            channel.WaitForConfirmsOrDie(TimeSpan.FromSeconds(5));
        }
    }

    private IModel EnsureChannel()
    {
        if (_connection is { IsOpen: true } && _channel is { IsOpen: true })
        {
            return _channel;
        }

        DisposeChannel();
        _connection = _factory.CreateConnection("ledger-outbox");
        _channel = _connection.CreateModel();
        RabbitMqTopology.Declare(_channel);
        _channel.ConfirmSelect();
        return _channel;
    }

    private void DisposeChannel()
    {
        try
        {
            _channel?.Dispose();
        }
        catch (Exception)
        {
            // Conexao em recuperacao; descarta o canal e reconecta.
        }

        try
        {
            _connection?.Dispose();
        }
        catch (Exception)
        {
            // Conexao em recuperacao; descarta e reconecta.
        }

        _channel = null;
        _connection = null;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            DisposeChannel();
        }
    }
}
