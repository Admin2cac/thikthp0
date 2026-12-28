namespace BulkNotification.Shared;

public static class RabbitMqTopology
{
    public const string JobsQueue = "notification.jobs";
    public const string DeadLetterExchange = "notification.dlx";
    public const string DeadLetterQueue = "notification.dlq";
    public const string DeadLetterRoutingKey = "notification.dead";
}

public record NotificationJobMessage(
    Guid DeliveryId,
    Guid CampaignId,
    string Title,
    string Message,
    string Channel,
    string RecipientName,
    string RecipientAddress,
    string CorrelationId,
    int AttemptNumber
);
