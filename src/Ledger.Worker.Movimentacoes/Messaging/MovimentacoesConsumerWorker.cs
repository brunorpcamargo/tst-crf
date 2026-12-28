using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Ledger.Contracts.V1;
using Ledger.Infrastructure.Correlation;
using Ledger.Infrastructure.Options;
using Ledger.Infrastructure.Outbox;
using Ledger.Infrastructure.RabbitMq;
using Ledger.Worker.Movimentacoes.Data;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Ledger.Worker.Movimentacoes.Messaging;

public sealed class MovimentacoesConsumerWorker : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly RabbitMqOptions _rabbitOptions;
    private readonly ResilienceOptions _resilienceOptions;
    private readonly TransferService _transferService;
    private readonly ReservaService _reservaService;
    private readonly RabbitMqPublisher _retryPublisher;
    private readonly ILogger<MovimentacoesConsumerWorker> _logger;
    private readonly SemaphoreSlim _concurrencyLimiter;
    private readonly ConcurrentDictionary<Task, byte> _inflight = new();
    private readonly object _channelLock = new();
    private readonly int _prefetch;
    private IConnection? _connection;
    private IModel? _channel;
    private CancellationToken _stoppingToken;

    public MovimentacoesConsumerWorker(
        IOptions<RabbitMqOptions> rabbitOptions,
        IOptions<ResilienceOptions> resilienceOptions,
        IConfiguration configuration,
        TransferService transferService,
        ReservaService reservaService,
        RabbitMqPublisher retryPublisher,
        ILogger<MovimentacoesConsumerWorker> logger)
    {
        _rabbitOptions = rabbitOptions.Value;
        _resilienceOptions = resilienceOptions.Value;
        _transferService = transferService;
        _reservaService = reservaService;
        _retryPublisher = retryPublisher;
        _logger = logger;
        var concurrency = Math.Max(1, configuration.GetValue<int?>("WORKER_CONCURRENCY") ?? 2);
        _prefetch = Math.Max(1, configuration.GetValue<int?>("WORKER_PREFETCH") ?? 4);
        _concurrencyLimiter = new SemaphoreSlim(concurrency, concurrency);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stoppingToken = stoppingToken;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var factory = RabbitMqConnectionFactory.Create(_rabbitOptions);
                _connection = factory.CreateConnection("ledger-worker-movimentacoes");
                _channel = _connection.CreateModel();
                RabbitMqTopology.Declare(_channel);
                _channel.BasicQos(prefetchSize: 0, prefetchCount: (ushort)_prefetch, global: false);

                var consumer = new EventingBasicConsumer(_channel);
                consumer.Received += OnReceived;
                _channel.BasicConsume(RabbitMqTopology.Queue, autoAck: false, consumer);

                _logger.LogInformation(
                    "Consumindo fila {Queue} com prefetch {Prefetch} e concorrencia {Concurrency}.",
                    RabbitMqTopology.Queue,
                    _prefetch,
                    _concurrencyLimiter.CurrentCount);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    // Encerramento gracioso.
                }

                break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Falha ao conectar/consumir o RabbitMQ; nova tentativa em 2s.");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        await DrainAsync().ConfigureAwait(false);
    }

    private void OnReceived(object? model, BasicDeliverEventArgs args)
    {
        // O buffer de Body pertence ao RabbitMQ.Client e pode ser reutilizado apos o callback retornar.
        // Como o processamento roda em background, copiamos o payload antes de sair do callback.
        var body = args.Body.ToArray();
        var task = ProcessMessageAsync(args, body);
        _inflight.TryAdd(task, 0);
        _ = task.ContinueWith(
            completed => _inflight.TryRemove(completed, out _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task ProcessMessageAsync(BasicDeliverEventArgs args, byte[] body)
    {
        try
        {
            await _concurrencyLimiter.WaitAsync(_stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Nack(args.DeliveryTag, requeue: true);
            return;
        }

        try
        {
            var retryCount = ReadIntHeader(args.BasicProperties.Headers, "x-retry-count");
            var correlationId = ReadStringHeader(args.BasicProperties.Headers, "x-correlation-id")
                ?? args.BasicProperties.CorrelationId
                ?? string.Empty;

            using (_logger.BeginScope(new Dictionary<string, object>
            {
                ["correlationId"] = correlationId,
                ["messageId"] = args.BasicProperties.MessageId ?? string.Empty,
                ["retryCount"] = retryCount,
                ["workerRole"] = "movimentacoes",
            }))
            {
                var attempt = retryCount + 1;
                MovimentacaoSolicitada? message;
                try
                {
                    message = JsonSerializer.Deserialize<MovimentacaoSolicitada>(body, JsonOptions);
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "Mensagem com JSON invalido; enviando para DLQ.");
                    DeadLetter(
                        args,
                        body,
                        reason: "invalid_json",
                        errorCode: "JSON_INVALIDO",
                        attempt: attempt,
                        correlationId: correlationId,
                        errorMessage: $"{ex.GetType().Name}: {ex.Message}",
                        exception: ex);
                    return;
                }

                if (message is null)
                {
                    DeadLetter(
                        args,
                        body,
                        reason: "invalid_payload",
                        errorCode: "PAYLOAD_NULO",
                        attempt: attempt,
                        correlationId: correlationId,
                        errorMessage: "Payload JSON nulo.",
                        exception: null);
                    return;
                }

                try
                {
                    var outcome = await ApplyAsync(message, _stoppingToken).ConfigureAwait(false);
                    switch (outcome.Kind)
                    {
                        case TransferOutcomeKind.Applied:
                            Ack(args.DeliveryTag);
                            _logger.LogInformation("Movimentacao aplicada com sucesso.");
                            break;
                        case TransferOutcomeKind.AlreadyProcessed:
                            Ack(args.DeliveryTag);
                            _logger.LogInformation("Mensagem duplicada detectada; operacao ja processada.");
                            break;
                        case TransferOutcomeKind.BusinessFailure:
                            Ack(args.DeliveryTag);
                            _logger.LogWarning("Movimentacao rejeitada por regra de negocio: {ErrorCode}.", outcome.ErrorCode);
                            break;
                        case TransferOutcomeKind.Conflict:
                            _logger.LogWarning("Conflito ao processar mensagem: {ErrorCode}; enviando para DLQ.", outcome.ErrorCode);
                            DeadLetter(
                                args,
                                body,
                                reason: "conflict",
                                errorCode: outcome.ErrorCode ?? "CONFLITO",
                                attempt: attempt,
                                correlationId: correlationId,
                                errorMessage: null,
                                exception: null,
                                fallbackMessageId: message.OperationId);
                            break;
                        default:
                            _logger.LogWarning("Mensagem invalida: {ErrorCode}; enviando para DLQ.", outcome.ErrorCode);
                            DeadLetter(
                                args,
                                body,
                                reason: "invalid_message",
                                errorCode: outcome.ErrorCode ?? "MENSAGEM_INVALIDA",
                                attempt: attempt,
                                correlationId: correlationId,
                                errorMessage: null,
                                exception: null,
                                fallbackMessageId: message.OperationId);
                            break;
                    }
                }
                catch (OperationCanceledException) when (_stoppingToken.IsCancellationRequested)
                {
                    Nack(args.DeliveryTag, requeue: true);
                }
                catch (Exception ex)
                {
                    RetryOrDeadLetter(args, body, message, retryCount, correlationId, ex);
                }
            }
        }
        finally
        {
            _concurrencyLimiter.Release();
        }
    }

    private Task<TransferOutcome> ApplyAsync(MovimentacaoSolicitada message, CancellationToken cancellationToken)
    {
        var tipo = string.IsNullOrWhiteSpace(message.Tipo) ? MovimentacaoTipo.Transferencia : message.Tipo;
        return tipo == MovimentacaoTipo.Credito
            ? _transferService.ApplyAsync(message, cancellationToken)
            : ApplyViaReservaAsync(message, tipo, cancellationToken);
    }

    private async Task<TransferOutcome> ApplyViaReservaAsync(MovimentacaoSolicitada message, string tipo, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(message.OperationId, out var reservaId) || reservaId == Guid.Empty ||
            !Guid.TryParse(message.ContaOrigemId, out var contaId) || contaId == Guid.Empty)
        {
            return new TransferOutcome(TransferOutcomeKind.InvalidMessage, "MENSAGEM_INVALIDA");
        }

        var destinoId = tipo == MovimentacaoTipo.Transferencia && Guid.TryParse(message.ContaDestinoId, out var d) && d != Guid.Empty
            ? d
            : (Guid?)null;

        var payloadHash = PayloadHash.ComputeReserva(contaId.ToString(), message.ValorCentavos);
        var reservaSolicitada = new ReservaSolicitada(
            reservaId.ToString(),
            contaId.ToString(),
            message.ValorCentavos,
            message.IdempotencyKey,
            payloadHash,
            message.CorrelationId,
            DateTime.UtcNow.AddMinutes(30),
            tipo,
            destinoId?.ToString());

        // Fase 1 — hold.
        var reservaOutcome = await _reservaService.ReservarAsync(reservaSolicitada, cancellationToken).ConfigureAwait(false);
        if (reservaOutcome.Kind == ReservaOutcomeKind.Efetivada)
        {
            PublishReservaEvent(
                RabbitMqTopology.ReservaRoutingEfetivada,
                new ReservaEfetivada(reservaId.ToString(), contaId.ToString(), message.ValorCentavos, message.CorrelationId),
                message.CorrelationId,
                reservaId.ToString());
        }
        else if (reservaOutcome.Kind is ReservaOutcomeKind.SaldoInsuficiente or ReservaOutcomeKind.ContaNaoEncontrada)
        {
            return new TransferOutcome(TransferOutcomeKind.BusinessFailure, reservaOutcome.ErrorCode);
        }
        else if (reservaOutcome.Kind != ReservaOutcomeKind.JaEfetivada)
        {
            return new TransferOutcome(TransferOutcomeKind.InvalidMessage, reservaOutcome.ErrorCode);
        }

        // Fase 2 — liquidação.
        var confirmOutcome = await _reservaService.ConfirmarAsync(
            new ReservaConfirmar(reservaId.ToString(), message.IdempotencyKey, message.CorrelationId),
            cancellationToken).ConfigureAwait(false);

        if (confirmOutcome.Kind == ReservaOutcomeKind.Confirmada)
        {
            PublishReservaEvent(
                RabbitMqTopology.ReservaRoutingConfirmada,
                new ReservaConfirmada(reservaId.ToString(), contaId.ToString(), message.ValorCentavos, message.CorrelationId),
                message.CorrelationId,
                reservaId.ToString());
            return new TransferOutcome(TransferOutcomeKind.Applied);
        }

        if (confirmOutcome.Kind == ReservaOutcomeKind.JaConfirmada)
        {
            return new TransferOutcome(TransferOutcomeKind.AlreadyProcessed);
        }

        // Falha na liquidação — compensação (libera o hold).
        await _reservaService.LiberarAsync(
            new ReservaLiberar(reservaId.ToString(), "falha_confirmacao", message.IdempotencyKey, message.CorrelationId),
            cancellationToken).ConfigureAwait(false);

        return new TransferOutcome(TransferOutcomeKind.BusinessFailure, confirmOutcome.ErrorCode);
    }

    private void PublishReservaEvent(string routingKey, object payload, string correlationId, string messageId)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        var headers = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["x-correlation-id"] = Encoding.UTF8.GetBytes(correlationId),
        };

        _retryPublisher.Publish(
            body,
            messageId,
            correlationId,
            null,
            headers,
            exchange: RabbitMqTopology.ReservaExchange,
            routingKey: routingKey,
            retryQueue: RabbitMqTopology.RetryQueue);
    }

    private void RetryOrDeadLetter(
        BasicDeliverEventArgs args,
        byte[] body,
        MovimentacaoSolicitada message,
        int retryCount,
        string correlationId,
        Exception exception)
    {
        var maxAttempts = Math.Max(1, _resilienceOptions.Retry.MaxAttempts);
        if (retryCount + 1 >= maxAttempts)
        {
            _logger.LogError(exception, "Tentativas esgotadas ({Attempts}); enviando para DLQ.", retryCount + 1);
            DeadLetter(
                args,
                body,
                reason: "retries_exhausted",
                errorCode: "TENTATIVAS_ESGOTADAS",
                attempt: retryCount + 1,
                correlationId: correlationId,
                errorMessage: $"{exception.GetType().Name}: {exception.Message}",
                exception: exception,
                fallbackMessageId: message.OperationId);
            return;
        }

        var nextRetry = retryCount + 1;
        var delay = OutboxBackoff.Calculate(nextRetry, _resilienceOptions.Retry);
        var headers = CloneHeaders(args.BasicProperties.Headers);
        headers["x-retry-count"] = Encoding.UTF8.GetBytes(nextRetry.ToString(CultureInfo.InvariantCulture));

        try
        {
            _retryPublisher.Publish(
                body,
                args.BasicProperties.MessageId ?? message.OperationId,
                correlationId,
                ReadStringHeader(args.BasicProperties.Headers, CorrelationHeaders.TraceParent),
                headers,
                ((long)Math.Max(1, delay.TotalMilliseconds)).ToString(CultureInfo.InvariantCulture));
            Ack(args.DeliveryTag);
            _logger.LogWarning(exception, "Falha transiente; mensagem reagendada para retry {Retry} em {DelayMs}ms.", nextRetry, delay.TotalMilliseconds);
        }
        catch (Exception publishException)
        {
            _logger.LogError(publishException, "Falha ao republicar mensagem na fila de retry; devolvendo para a fila principal.");
            Nack(args.DeliveryTag, requeue: true);
        }
    }

    private void DeadLetter(
        BasicDeliverEventArgs args,
        byte[] body,
        string reason,
        string errorCode,
        int attempt,
        string correlationId,
        string? errorMessage,
        Exception? exception,
        string? fallbackMessageId = null)
    {
        var headers = CloneHeaders(args.BasicProperties.Headers);
        // Remove metadados de passagens anteriores pela DLQ para nao confundir a triagem.
        foreach (var key in headers.Keys
                     .Where(static key =>
                         key.Equals("x-death", StringComparison.Ordinal) ||
                         key.StartsWith("x-first-death-", StringComparison.Ordinal) ||
                         key.StartsWith("x-last-death-", StringComparison.Ordinal) ||
                         key.Equals("x-dlq-reason", StringComparison.Ordinal) ||
                         key.Equals("x-error-code", StringComparison.Ordinal) ||
                         key.Equals("x-failed-at", StringComparison.Ordinal) ||
                         key.Equals("x-error-message", StringComparison.Ordinal))
                     .ToArray())
        {
            headers.Remove(key);
        }

        headers["x-dlq-reason"] = Encoding.UTF8.GetBytes(reason);
        headers["x-error-code"] = Encoding.UTF8.GetBytes(errorCode);
        headers["x-attempt"] = Encoding.UTF8.GetBytes(attempt.ToString(CultureInfo.InvariantCulture));
        headers["x-failed-at"] = Encoding.UTF8.GetBytes(DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            var truncated = errorMessage.Length <= 500 ? errorMessage : errorMessage[..500];
            headers["x-error-message"] = Encoding.UTF8.GetBytes(truncated);
        }

        try
        {
            // Publica explicitamente na DLX (com publisher confirm) antes de confirmar a entrega original.
            _retryPublisher.Publish(
                body,
                args.BasicProperties.MessageId ?? fallbackMessageId ?? "desconhecido",
                correlationId,
                ReadStringHeader(args.BasicProperties.Headers, CorrelationHeaders.TraceParent),
                headers,
                exchange: RabbitMqTopology.DeadLetterExchange,
                routingKey: RabbitMqTopology.DeadLetterRoutingKey);
            Ack(args.DeliveryTag);
            _logger.LogWarning(
                exception,
                "Mensagem enviada para DLQ (reason={Reason}, errorCode={ErrorCode}, attempt={Attempt}).",
                reason,
                errorCode,
                attempt);
        }
        catch (Exception publishException)
        {
            _logger.LogError(
                publishException,
                "Falha ao publicar mensagem na DLQ; devolvendo para a fila principal (reason={Reason}, errorCode={ErrorCode}).",
                reason,
                errorCode);
            Nack(args.DeliveryTag, requeue: true);
        }
    }

    private async Task DrainAsync()
    {
        var pending = _inflight.Keys.ToArray();
        if (pending.Length > 0)
        {
            try
            {
                await Task.WhenAll(pending).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Falha ao aguardar mensagens em andamento no shutdown.");
            }
        }

        lock (_channelLock)
        {
            try
            {
                _channel?.Close();
                _channel?.Dispose();
            }
            catch (Exception)
            {
                // Canal ja encerrado.
            }

            try
            {
                _connection?.Close();
                _connection?.Dispose();
            }
            catch (Exception)
            {
                // Conexao ja encerrada.
            }

            _channel = null;
            _connection = null;
        }
    }

    private void Ack(ulong deliveryTag)
    {
        lock (_channelLock)
        {
            if (_channel is not { IsOpen: true })
            {
                return;
            }

            try
            {
                _channel.BasicAck(deliveryTag, multiple: false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Falha ao confirmar ack da entrega {DeliveryTag}.", deliveryTag);
            }
        }
    }

    private void Nack(ulong deliveryTag, bool requeue)
    {
        lock (_channelLock)
        {
            if (_channel is not { IsOpen: true })
            {
                return;
            }

            try
            {
                _channel.BasicNack(deliveryTag, multiple: false, requeue: requeue);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Falha ao confirmar nack da entrega {DeliveryTag}.", deliveryTag);
            }
        }
    }

    private static Dictionary<string, object> CloneHeaders(IDictionary<string, object>? source)
    {
        var copy = new Dictionary<string, object>(StringComparer.Ordinal);
        if (source is null)
        {
            return copy;
        }

        foreach (var pair in source)
        {
            copy[pair.Key] = pair.Value;
        }

        return copy;
    }

    private static int ReadIntHeader(IDictionary<string, object>? headers, string key)
    {
        var value = ReadStringHeader(headers, key);
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0
            ? parsed
            : 0;
    }

    private static string? ReadStringHeader(IDictionary<string, object>? headers, string key)
    {
        if (headers is null || !headers.TryGetValue(key, out var raw) || raw is null)
        {
            return null;
        }

        return raw switch
        {
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            string text => text,
            _ => Convert.ToString(raw, CultureInfo.InvariantCulture),
        };
    }
}
