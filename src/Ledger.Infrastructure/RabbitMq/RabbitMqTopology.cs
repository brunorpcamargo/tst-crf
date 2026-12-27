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

    // Eventos de desfecho da saga de reserva (observabilidade/coreografia interna).
    public const string ReservaExchange = "ledger.reservas";
    public const string ReservaRoutingEfetivada = "reserva.efetivada";
    public const string ReservaRoutingConfirmada = "reserva.confirmada";
    public const string ReservaRoutingLiberada = "reserva.liberada";
    public const string ReservaEventosQueue = "ledger.reservas.eventos";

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

        DeclareReservas(channel);
    }

    private static void DeclareReservas(IModel channel)
    {
        channel.ExchangeDeclare(ReservaExchange, ExchangeType.Direct, durable: true, autoDelete: false);

        // Fila durável para os eventos de desfecho da saga (observabilidade/coreografia).
        channel.QueueDeclare(ReservaEventosQueue, durable: true, exclusive: false, autoDelete: false);
        channel.QueueBind(ReservaEventosQueue, ReservaExchange, ReservaRoutingEfetivada);
        channel.QueueBind(ReservaEventosQueue, ReservaExchange, ReservaRoutingConfirmada);
        channel.QueueBind(ReservaEventosQueue, ReservaExchange, ReservaRoutingLiberada);
    }
}
