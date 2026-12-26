using RabbitMQ.Client;

namespace Ledger.Infrastructure.RabbitMq;

public static class RabbitMqTopology
{
    public const string Exchange = "ledger.movimentacoes";
    public const string RoutingKey = "transferencia.solicitada";
    public const string Queue = "ledger.movimentacoes.processar";
    public const string RetryQueue = "ledger.movimentacoes.retry";
    public const string DeadLetterExchange = "ledger.movimentacoes.dlx";
    public const string DeadLetterRoutingKey = "dead";
    public const string DeadLetterQueue = "ledger.movimentacoes.dlq";

    public static void Declare(IModel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);

        channel.ExchangeDeclare(Exchange, ExchangeType.Direct, durable: true, autoDelete: false);
        channel.ExchangeDeclare(DeadLetterExchange, ExchangeType.Direct, durable: true, autoDelete: false);

        channel.QueueDeclare(
            Queue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: new Dictionary<string, object>
            {
                ["x-dead-letter-exchange"] = DeadLetterExchange,
                ["x-dead-letter-routing-key"] = DeadLetterRoutingKey,
            });
        channel.QueueBind(Queue, Exchange, RoutingKey);

        channel.QueueDeclare(
            RetryQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: new Dictionary<string, object>
            {
                ["x-dead-letter-exchange"] = Exchange,
                ["x-dead-letter-routing-key"] = RoutingKey,
            });

        channel.QueueDeclare(DeadLetterQueue, durable: true, exclusive: false, autoDelete: false);
        channel.QueueBind(DeadLetterQueue, DeadLetterExchange, DeadLetterRoutingKey);
    }
}
