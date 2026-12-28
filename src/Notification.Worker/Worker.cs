using System.Text;
using System.Text.Json;
using BulkNotification.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Notification.Worker;

public class Worker(
    IServiceScopeFactory scopeFactory,
    RabbitMqOptions rabbitOptions,
    WorkerOptions workerOptions,
    NotificationSender sender,
    ILogger<Worker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Notification Worker [{WorkerId}] starting...", workerOptions.WorkerId);

        while (!stoppingToken.IsCancellationRequested)
        {
            IConnection? connection = null;
            IChannel? channel = null;

            try
            {
                var factory = new ConnectionFactory
                {
                    HostName = rabbitOptions.Host,
                    Port = rabbitOptions.Port,
                    UserName = rabbitOptions.Username,
                    Password = rabbitOptions.Password,
                    VirtualHost = rabbitOptions.VirtualHost,
                    AutomaticRecoveryEnabled = true
                };

                connection = await factory.CreateConnectionAsync(stoppingToken);
                channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

                await DeclareTopologyAsync(channel, stoppingToken);

                // Prefetch = 1 so multiple workers share jobs evenly.
                await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 1, global: false, cancellationToken: stoppingToken);

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += async (_, ea) =>
                {
                    await HandleMessageAsync(channel, ea, stoppingToken);
                };

                await channel.BasicConsumeAsync(
                    queue: RabbitMqTopology.JobsQueue,
                    autoAck: false,
                    consumer: consumer,
                    cancellationToken: stoppingToken);

                logger.LogInformation(
                    "Worker [{WorkerId}] connected to RabbitMQ ({Host}:{Port}) and listening on queue '{Queue}'.",
                    workerOptions.WorkerId, rabbitOptions.Host, rabbitOptions.Port, RabbitMqTopology.JobsQueue);

                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Worker [{WorkerId}] lost connection to RabbitMQ. Retrying in 3s...",
                    workerOptions.WorkerId);

                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
            finally
            {
                if (channel is not null)
                {
                    await channel.DisposeAsync();
                }
                if (connection is not null)
                {
                    await connection.DisposeAsync();
                }
            }
        }

        logger.LogInformation("Notification Worker [{WorkerId}] stopped.", workerOptions.WorkerId);
    }

    private static async Task DeclareTopologyAsync(IChannel channel, CancellationToken ct)
    {
        await channel.ExchangeDeclareAsync(
            exchange: RabbitMqTopology.DeadLetterExchange,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            cancellationToken: ct);

        await channel.QueueDeclareAsync(
            queue: RabbitMqTopology.DeadLetterQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            cancellationToken: ct);

        await channel.QueueBindAsync(
            queue: RabbitMqTopology.DeadLetterQueue,
            exchange: RabbitMqTopology.DeadLetterExchange,
            routingKey: RabbitMqTopology.DeadLetterRoutingKey,
            cancellationToken: ct);

        var args = new Dictionary<string, object?>
        {
            ["x-dead-letter-exchange"] = RabbitMqTopology.DeadLetterExchange,
            ["x-dead-letter-routing-key"] = RabbitMqTopology.DeadLetterRoutingKey
        };

        await channel.QueueDeclareAsync(
            queue: RabbitMqTopology.JobsQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: args,
            cancellationToken: ct);
    }

    private async Task HandleMessageAsync(IChannel channel, BasicDeliverEventArgs ea, CancellationToken ct)
    {
        NotificationJobMessage? job;
        try
        {
            var raw = Encoding.UTF8.GetString(ea.Body.ToArray());
            job = JsonSerializer.Deserialize<NotificationJobMessage>(raw);
            if (job is null)
            {
                throw new InvalidOperationException("Deserialized message is null.");
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Worker [{WorkerId}] received invalid message. Sending to DLQ.", workerOptions.WorkerId);
            await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, cancellationToken: ct);
            return;
        }

        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();

            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await AcquireAdvisoryLockAsync(db, job.DeliveryId, 0x44454C4956455259L, ct);

            var delivery = await db.Deliveries.FirstOrDefaultAsync(d => d.Id == job.DeliveryId, ct);
            if (delivery is null)
            {
                logger.LogWarning(
                    "Worker [{WorkerId}] delivery {DeliveryId} not found in DB (CorrelationId={CorrelationId}). Acking to avoid loop.",
                    workerOptions.WorkerId, job.DeliveryId, job.CorrelationId);
                await transaction.CommitAsync(ct);
                await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: ct);
                return;
            }

            // A DB transaction-scoped advisory lock serializes duplicate jobs for this delivery
            // across all Worker instances, not just within one process.
            if (delivery.Status == DeliveryStatuses.Sent ||
                (delivery.Status == DeliveryStatuses.Failed && job.AttemptNumber <= delivery.AttemptCount))
            {
                logger.LogInformation(
                    "Worker [{WorkerId}] skipped duplicate or already completed delivery {DeliveryId} (status={Status}, attempt={Attempt}).",
                    workerOptions.WorkerId, job.DeliveryId, delivery.Status, job.AttemptNumber);
                await transaction.CommitAsync(ct);
                await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: ct);
                return;
            }

            logger.LogInformation(
                "Worker [{WorkerId}] processing delivery {DeliveryId} -> {Channel}:{Address} (Attempt #{Attempt}, CorrelationId={CorrelationId})",
                workerOptions.WorkerId, job.DeliveryId, job.Channel, job.RecipientAddress, job.AttemptNumber, job.CorrelationId);

            var result = await sender.SendAsync(job, ct);

            delivery.AttemptCount += 1;
            delivery.ProcessedBy = workerOptions.WorkerId;
            delivery.UpdatedAt = DateTimeOffset.UtcNow;

            if (result.Success)
            {
                delivery.Status = DeliveryStatuses.Sent;
                delivery.SentAt = DateTimeOffset.UtcNow;
                delivery.LastError = null;
                logger.LogInformation(
                    "Worker [{WorkerId}] SENT delivery {DeliveryId} to {Address} (Campaign={CampaignId}, CorrelationId={CorrelationId}).",
                    workerOptions.WorkerId, job.DeliveryId, job.RecipientAddress, job.CampaignId, job.CorrelationId);
            }
            else
            {
                delivery.Status = DeliveryStatuses.Failed;
                delivery.LastError = result.ErrorMessage;
                logger.LogWarning(
                    "Worker [{WorkerId}] FAILED delivery {DeliveryId} to {Address}: {Error} (Campaign={CampaignId}, CorrelationId={CorrelationId}).",
                    workerOptions.WorkerId, job.DeliveryId, job.RecipientAddress, result.ErrorMessage, job.CampaignId, job.CorrelationId);
            }

            await db.SaveChangesAsync(ct);
            await UpdateCampaignStatusIfDoneAsync(db, job.CampaignId, ct);
            await transaction.CommitAsync(ct);

            await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Worker [{WorkerId}] unexpected error while processing delivery {DeliveryId}. Sending to DLQ.",
                workerOptions.WorkerId, job.DeliveryId);
            // Do not requeue poison messages forever. The queue's DLX routes this
            // message to notification.dlq for inspection and controlled replay.
            await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, cancellationToken: CancellationToken.None);
        }
    }

    private static async Task AcquireAdvisoryLockAsync(
        NotificationDbContext db,
        Guid id,
        long lockNamespace,
        CancellationToken ct)
    {
        var lockKey = BitConverter.ToInt64(id.ToByteArray(), 0) ^ lockNamespace;
        var transaction = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("An active DB transaction is required for advisory locks.");

        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = "SELECT pg_advisory_xact_lock(@lockKey)";

        var parameter = command.CreateParameter();
        parameter.ParameterName = "lockKey";
        parameter.Value = lockKey;
        command.Parameters.Add(parameter);

        await command.ExecuteScalarAsync(ct);
    }

    private static async Task UpdateCampaignStatusIfDoneAsync(NotificationDbContext db, Guid campaignId, CancellationToken ct)
    {
        // Serialize completion checks for the same campaign so concurrent final jobs
        // cannot both observe stale Pending counts.
        await AcquireAdvisoryLockAsync(db, campaignId, 0x43414D504149474EL, ct);

        var pendingCount = await db.Deliveries
            .CountAsync(d => d.CampaignId == campaignId && d.Status == DeliveryStatuses.Pending, ct);

        if (pendingCount > 0)
        {
            return;
        }

        var failedCount = await db.Deliveries
            .CountAsync(d => d.CampaignId == campaignId && d.Status == DeliveryStatuses.Failed, ct);

        var campaign = await db.Campaigns.FindAsync([campaignId], ct);
        if (campaign is null)
        {
            return;
        }

        campaign.Status = failedCount > 0
            ? CampaignStatuses.CompletedWithErrors
            : CampaignStatuses.Completed;
        campaign.CompletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }
}
