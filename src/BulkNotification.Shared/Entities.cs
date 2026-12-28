namespace BulkNotification.Shared;

public static class CampaignStatuses
{
    public const string Draft = "Draft";
    public const string Processing = "Processing";
    public const string Completed = "Completed";
    public const string CompletedWithErrors = "CompletedWithErrors";
}

public static class DeliveryStatuses
{
    public const string Pending = "Pending";
    public const string Sent = "Sent";
    public const string Failed = "Failed";
}

public static class NotificationChannels
{
    public const string Email = "Email";
    public const string Sms = "Sms";
}

public class Recipient
{
    public int Id { get; set; }
    public string FullName { get; set; } = "";
    public string Email { get; set; } = "";
    public string PhoneNumber { get; set; } = "";
    public bool IsActive { get; set; } = true;
}

public class Campaign
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public string Message { get; set; } = "";
    public string Channel { get; set; } = NotificationChannels.Email;
    public string Status { get; set; } = CampaignStatuses.Draft;
    public int TotalRecipients { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    public List<Delivery> Deliveries { get; set; } = new();
}

public class Delivery
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CampaignId { get; set; }
    public Campaign? Campaign { get; set; }

    public string RecipientName { get; set; } = "";
    public string RecipientAddress { get; set; } = ""; // Email hoặc số điện thoại
    public string Channel { get; set; } = NotificationChannels.Email;
    public string Status { get; set; } = DeliveryStatuses.Pending;
    public int AttemptCount { get; set; }
    public string? LastError { get; set; }
    public string? ProcessedBy { get; set; }
    public string CorrelationId { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? SentAt { get; set; }
}


public class IdempotencyRecord
{
    public string Key { get; set; } = "";
    public string RequestHash { get; set; } = "";
    public Guid CampaignId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
