using BulkNotification.Shared;

namespace Notification.Worker;

public class WorkerOptions
{
    public string WorkerId { get; set; } = Environment.MachineName;
    public int ProcessingDelayMs { get; set; } = 600;
    public double SimulatedFailureRate { get; set; } = 0.25;
}

public class RabbitMqOptions
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string Username { get; set; } = "notifyapp";
    public string Password { get; set; } = "notifyapp-dev-only-change-me";
    public string VirtualHost { get; set; } = "/";
}

public record SendResult(bool Success, string? ErrorMessage = null);

public class NotificationSender(WorkerOptions options)
{
    public async Task<SendResult> SendAsync(NotificationJobMessage job, CancellationToken cancellationToken)
    {
        if (options.ProcessingDelayMs > 0)
        {
            await Task.Delay(options.ProcessingDelayMs, cancellationToken);
        }

        // Deterministic failure for demo/testing if address contains "fail" or "invalid".
        if (job.RecipientAddress.Contains("fail", StringComparison.OrdinalIgnoreCase) ||
            job.RecipientAddress.Contains("invalid", StringComparison.OrdinalIgnoreCase))
        {
            return new SendResult(false, "Dia chi nguoi nhan khong hop le (mo phong loi co chu dich).");
        }

        // If this is a retry, give a higher chance of success to make retry demo clear.
        var effectiveFailureRate = job.AttemptNumber > 1
            ? Math.Min(options.SimulatedFailureRate * 0.35, 0.1)
            : options.SimulatedFailureRate;

        if (effectiveFailureRate > 0 && Random.Shared.NextDouble() < effectiveFailureRate)
        {
            return new SendResult(false, $"Gateway {job.Channel} tam thoi timeout (attempt #{job.AttemptNumber}).");
        }

        return new SendResult(true);
    }
}
