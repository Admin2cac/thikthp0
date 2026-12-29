using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore.Storage;
using BulkNotification.Shared;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:Default configuration.");

builder.Services.AddDbContext<NotificationDbContext>(options =>
    options.UseNpgsql(connectionString));

var rabbitOptions = builder.Configuration.GetSection("RabbitMq").Get<RabbitMqOptions>() ?? new RabbitMqOptions();
builder.Services.AddSingleton(rabbitOptions);
builder.Services.AddSingleton<RabbitMqPublisher>();

const int MaxDeliveryAttempts = 3;

var app = builder.Build();

// Ensure database schema exists and seed sample recipients (with retry when PostgreSQL is starting).
await InitializeDatabaseAsync(app.Services, app.Logger);

app.MapGet("/", () => Results.Ok(new
{
    service = "Campaign.Api",
    status = "running",
    time = DateTimeOffset.UtcNow
}));

app.MapGet("/health", async (
    NotificationDbContext db,
    RabbitMqPublisher publisher,
    CancellationToken ct) =>
{
    var databaseConnected = false;
    var rabbitMqConnected = false;

    try
    {
        databaseConnected = await db.Database.CanConnectAsync(ct);
    }
    catch
    {
        databaseConnected = false;
    }

    try
    {
        rabbitMqConnected = await publisher.CheckConnectionAsync(ct);
    }
    catch
    {
        rabbitMqConnected = false;
    }

    var healthy = databaseConnected && rabbitMqConnected;
    var response = new
    {
        status = healthy ? "Healthy" : "Unhealthy",
        database = databaseConnected ? "Connected" : "Disconnected",
        rabbitmq = rabbitMqConnected ? "Connected" : "Disconnected"
    };

    return healthy
        ? Results.Ok(response)
        : Results.Json(response, statusCode: 503);
});

// Recipients helper endpoints (so Admin Client can pick from saved recipients or add new ones).
app.MapGet("/recipients", async (NotificationDbContext db, CancellationToken ct) =>
{
    var recipients = await db.Recipients
        .AsNoTracking()
        .OrderBy(r => r.Id)
        .ToListAsync(ct);
    return Results.Ok(recipients);
});

app.MapPost("/recipients", async (CreateRecipientRequest request, NotificationDbContext db, CancellationToken ct) =>
{
    var fullName = request.FullName?.Trim() ?? "";
    var email = request.Email?.Trim() ?? "";
    var phoneNumber = request.PhoneNumber?.Trim() ?? "";

    if (string.IsNullOrWhiteSpace(fullName) || string.IsNullOrWhiteSpace(email))
    {
        return Results.BadRequest(new ApiError("INVALID_RECIPIENT", "FullName va Email la bat buoc."));
    }

    if (fullName.Length > 150)
    {
        return Results.BadRequest(new ApiError("FULL_NAME_TOO_LONG", "FullName khong duoc vuot qua 150 ky tu."));
    }

    if (email.Length > 200 || !IsValidEmailAddress(email))
    {
        return Results.BadRequest(new ApiError("INVALID_EMAIL", "Email khong hop le hoac vuot qua 200 ky tu."));
    }

    if (phoneNumber.Length > 30 || (!string.IsNullOrWhiteSpace(phoneNumber) && !IsValidPhoneNumber(phoneNumber)))
    {
        return Results.BadRequest(new ApiError("INVALID_PHONE", "PhoneNumber khong hop le hoac vuot qua 30 ky tu."));
    }

    var normalizedEmail = email.ToLowerInvariant();

    // Serialize duplicate checks for the same normalized email across API instances.
    await using var transaction = await db.Database.BeginTransactionAsync(ct);
    await AcquireRecipientEmailLockAsync(db, normalizedEmail, ct);

    var emailExists = await db.Recipients.AnyAsync(r => r.Email.ToLower() == normalizedEmail, ct);
    if (emailExists)
    {
        return Results.Conflict(new ApiError("RECIPIENT_EMAIL_EXISTS", "Email da duoc su dung."));
    }

    var recipient = new Recipient
    {
        FullName = fullName,
        Email = normalizedEmail,
        PhoneNumber = phoneNumber,
        IsActive = true
    };

    db.Recipients.Add(recipient);
    await db.SaveChangesAsync(ct);
    await transaction.CommitAsync(ct);
    return Results.Created($"/recipients/{recipient.Id}", recipient);
});

// 1. POST /campaigns - Create a notification campaign with recipients.
app.MapPost("/campaigns", async (CreateCampaignRequest request, NotificationDbContext db, ILogger<Program> logger) =>
{
    var title = request.Title?.Trim() ?? "";
    var message = request.Message?.Trim() ?? "";

    if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(message))
    {
        return Results.BadRequest(new ApiError("INVALID_CAMPAIGN", "Title va Message la bat buoc."));
    }

    if (title.Length > 200)
    {
        return Results.BadRequest(new ApiError("TITLE_TOO_LONG", "Title khong duoc vuot qua 200 ky tu."));
    }

    if (message.Length > 2000)
    {
        return Results.BadRequest(new ApiError("MESSAGE_TOO_LONG", "Message khong duoc vuot qua 2000 ky tu."));
    }

    var channel = NormalizeChannel(request.Channel);
    if (channel is null)
    {
        return Results.BadRequest(new ApiError("INVALID_CHANNEL", "Channel chi nhan 'Email' hoac 'Sms'."));
    }

    var targets = new List<(string Name, string Address)>();

    if (request.Recipients is { Count: > 0 })
    {
        foreach (var item in request.Recipients)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Address))
            {
                continue;
            }
            var name = string.IsNullOrWhiteSpace(item.Name) ? item.Address.Trim() : item.Name.Trim();
            targets.Add((name, item.Address.Trim()));
        }
    }
    else if (request.RecipientIds is { Count: > 0 })
    {
        var requestedIds = request.RecipientIds.Distinct().ToList();
        var dbRecipients = await db.Recipients
            .Where(r => requestedIds.Contains(r.Id))
            .OrderBy(r => r.Id)
            .ToListAsync();

        var missingIds = requestedIds.Except(dbRecipients.Select(r => r.Id)).ToList();
        if (missingIds.Count > 0)
        {
            return Results.BadRequest(new ApiError(
                "RECIPIENT_IDS_NOT_FOUND",
                $"RecipientIds khong ton tai: {string.Join(", ", missingIds)}."));
        }

        var inactiveIds = dbRecipients.Where(r => !r.IsActive).Select(r => r.Id).ToList();
        if (inactiveIds.Count > 0)
        {
            return Results.BadRequest(new ApiError(
                "RECIPIENTS_INACTIVE",
                $"Recipients khong hoat dong: {string.Join(", ", inactiveIds)}."));
        }

        foreach (var r in dbRecipients)
        {
            var addr = channel == NotificationChannels.Sms ? r.PhoneNumber : r.Email;
            if (!string.IsNullOrWhiteSpace(addr))
            {
                targets.Add((r.FullName, addr));
            }
        }
    }
    else if (request.UseAllActiveRecipients)
    {
        var dbRecipients = await db.Recipients
            .Where(r => r.IsActive)
            .OrderBy(r => r.Id)
            .ToListAsync();

        foreach (var r in dbRecipients)
        {
            var addr = channel == NotificationChannels.Sms ? r.PhoneNumber : r.Email;
            if (!string.IsNullOrWhiteSpace(addr))
            {
                targets.Add((r.FullName, addr));
            }
        }
    }

    // One campaign must create at most one delivery for each destination.
    targets = targets
        .GroupBy(t => t.Address.Trim(), StringComparer.OrdinalIgnoreCase)
        .Select(g => g.First())
        .ToList();

    foreach (var target in targets)
    {
        if (target.Name.Length > 150 || target.Address.Length > 200)
        {
            return Results.BadRequest(new ApiError(
                "RECIPIENT_FIELD_TOO_LONG",
                "RecipientName toi da 150 ky tu va RecipientAddress toi da 200 ky tu."));
        }

        var validAddress = channel == NotificationChannels.Email
            ? IsValidEmailAddress(target.Address)
            : IsValidPhoneNumber(target.Address);

        if (!validAddress)
        {
            return Results.BadRequest(new ApiError(
                "INVALID_RECIPIENT_ADDRESS",
                channel == NotificationChannels.Email
                    ? "Dia chi nguoi nhan phai la email hop le."
                    : "Dia chi nguoi nhan phai la so dien thoai hop le."));
        }
    }

    if (targets.Count == 0)
    {
        return Results.BadRequest(new ApiError(
            "EMPTY_RECIPIENTS",
            "Can cung cap Recipients, RecipientIds hoac UseAllActiveRecipients=true."));
    }

    var now = DateTimeOffset.UtcNow;
    var campaign = new Campaign
    {
        Id = Guid.NewGuid(),
        Title = title,
        Message = message,
        Channel = channel,
        Status = CampaignStatuses.Draft,
        TotalRecipients = targets.Count,
        CreatedAt = now
    };

    var deliveries = targets.Select(t => new Delivery
    {
        Id = Guid.NewGuid(),
        CampaignId = campaign.Id,
        RecipientName = t.Name,
        RecipientAddress = t.Address,
        Channel = channel,
        Status = DeliveryStatuses.Pending,
        AttemptCount = 0,
        CorrelationId = $"cmp-{campaign.Id:N}"[..12] + "-" + Guid.NewGuid().ToString("N")[..8],
        CreatedAt = now,
        UpdatedAt = now
    }).ToList();

    db.Campaigns.Add(campaign);
    db.Deliveries.AddRange(deliveries);
    await db.SaveChangesAsync();

    logger.LogInformation(
        "Created campaign {CampaignId} '{Title}' via {Channel} with {Count} recipients.",
        campaign.Id, campaign.Title, campaign.Channel, deliveries.Count);

    var summary = await BuildCampaignSummaryAsync(campaign, db);
    return Results.Created($"/campaigns/{campaign.Id}", summary);
});

// 2. GET /campaigns - List campaigns with Pending/Sent/Failed counts.
app.MapGet("/campaigns", async (NotificationDbContext db, CancellationToken ct) =>
{
    var campaigns = await db.Campaigns
        .AsNoTracking()
        .OrderByDescending(c => c.CreatedAt)
        .ToListAsync(ct);

    var counts = await db.Deliveries
        .AsNoTracking()
        .GroupBy(d => new { d.CampaignId, d.Status })
        .Select(g => new { g.Key.CampaignId, g.Key.Status, Count = g.Count() })
        .ToListAsync(ct);

    var lookup = counts
        .GroupBy(x => x.CampaignId)
        .ToDictionary(
            g => g.Key,
            g => g.ToDictionary(x => x.Status, x => x.Count));

    var result = campaigns.Select(c =>
    {
        lookup.TryGetValue(c.Id, out var statusMap);
        var pending = statusMap?.GetValueOrDefault(DeliveryStatuses.Pending) ?? 0;
        var sent = statusMap?.GetValueOrDefault(DeliveryStatuses.Sent) ?? 0;
        var failed = statusMap?.GetValueOrDefault(DeliveryStatuses.Failed) ?? 0;

        return ToCampaignSummary(c, pending, sent, failed);
    }).ToList();

    return Results.Ok(result);
});

// 3. GET /campaigns/{id} - Campaign detail with live counts.
app.MapGet("/campaigns/{id:guid}", async (Guid id, NotificationDbContext db, CancellationToken ct) =>
{
    var campaign = await db.Campaigns
        .AsNoTracking()
        .FirstOrDefaultAsync(c => c.Id == id, ct);
    if (campaign is null)
    {
        return Results.NotFound(new ApiError("CAMPAIGN_NOT_FOUND", "Khong tim thay chien dich."));
    }

    var summary = await BuildCampaignSummaryAsync(campaign, db);
    return Results.Ok(summary);
});

// 4. POST /campaigns/{id}/start - Enqueue pending deliveries to RabbitMQ.
app.MapPost("/campaigns/{id:guid}/start", async (
    Guid id,
    NotificationDbContext db,
    RabbitMqPublisher publisher,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    await using var startTransaction = await db.Database.BeginTransactionAsync(ct);
    await AcquireCampaignLockAsync(db, id, ct);

    var campaign = await db.Campaigns.FindAsync([id], ct);
    if (campaign is null)
    {
        return Results.NotFound(new ApiError("CAMPAIGN_NOT_FOUND", "Khong tim thay chien dich."));
    }

    if (campaign.Status == CampaignStatuses.Processing && campaign.StartedAt is not null)
    {
        return Results.Conflict(new ApiError(
            "CAMPAIGN_START_IN_PROGRESS",
            "Chien dich da duoc tiep nhan khoi chay. Khong publish lai cung mot lo job."));
    }

    if (campaign.Status != CampaignStatuses.Draft && campaign.Status != CampaignStatuses.Processing)
    {
        return Results.Conflict(new ApiError(
            "CAMPAIGN_ALREADY_STARTED",
            $"Chien dich da ket thuc (trang thai: {campaign.Status}). Dung /retry-failed de chay lai job loi."));
    }

    // Persist Processing before publishing. If RabbitMQ fails part-way through,
    // another /start call can safely resume the remaining Pending deliveries.
    if (campaign.Status == CampaignStatuses.Draft)
    {
        campaign.Status = CampaignStatuses.Processing;
        campaign.StartedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    var pendingDeliveries = await db.Deliveries
        .Where(d => d.CampaignId == id && d.Status == DeliveryStatuses.Pending)
        .OrderBy(d => d.CreatedAt)
        .ToListAsync(ct);

    await startTransaction.CommitAsync(ct);

    if (pendingDeliveries.Count == 0)
    {
        return Results.Ok(new
        {
            campaignId = campaign.Id,
            status = campaign.Status,
            enqueuedJobs = 0,
            message = "Khong con job Pending. Dung /retry-failed neu can chay lai job Failed."
        });
    }

    var published = 0;
    try
    {
        foreach (var d in pendingDeliveries)
        {
            var job = new NotificationJobMessage(
                DeliveryId: d.Id,
                CampaignId: campaign.Id,
                Title: campaign.Title,
                Message: campaign.Message,
                Channel: campaign.Channel,
                RecipientName: d.RecipientName,
                RecipientAddress: d.RecipientAddress,
                CorrelationId: d.CorrelationId,
                AttemptNumber: d.AttemptCount + 1);

            await publisher.PublishJobAsync(job, ct);
            published++;
        }
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to publish jobs for campaign {CampaignId}. Published {Published}/{Total}.",
            campaign.Id, published, pendingDeliveries.Count);

        // Clear the start marker so a later request can resume Pending rows after
        // the broker recovers. A concurrent request sees the marker before this path.
        try
        {
            campaign.StartedAt = null;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception stateException)
        {
            logger.LogError(stateException, "Could not clear start marker for campaign {CampaignId}.", campaign.Id);
        }

        return Results.Json(
            new ApiError("BROKER_UNAVAILABLE", "Khong the ket noi RabbitMQ. Vui long thu lai sau."),
            statusCode: 503);
    }

    logger.LogInformation("Started/resumed campaign {CampaignId}: published {Count} jobs to queue {Queue}.",
        campaign.Id, published, RabbitMqTopology.JobsQueue);

    return Results.Accepted($"/campaigns/{campaign.Id}", new
    {
        campaignId = campaign.Id,
        status = campaign.Status,
        enqueuedJobs = published
    });
});

// 5. GET /campaigns/{id}/deliveries - Detailed delivery statuses.
app.MapGet("/campaigns/{id:guid}/deliveries", async (Guid id, string? status, NotificationDbContext db, CancellationToken ct) =>
{
    var exists = await db.Campaigns.AsNoTracking().AnyAsync(c => c.Id == id, ct);
    if (!exists)
    {
        return Results.NotFound(new ApiError("CAMPAIGN_NOT_FOUND", "Khong tim thay chien dich."));
    }

    var query = db.Deliveries.AsNoTracking().Where(d => d.CampaignId == id);

    if (!string.IsNullOrWhiteSpace(status))
    {
        var validStatuses = new[]
        {
            DeliveryStatuses.Pending,
            DeliveryStatuses.Sent,
            DeliveryStatuses.Failed
        };
        var normalized = validStatuses.FirstOrDefault(
            candidate => string.Equals(candidate, status.Trim(), StringComparison.OrdinalIgnoreCase));

        if (normalized is null)
        {
            return Results.BadRequest(new ApiError(
                "INVALID_DELIVERY_STATUS",
                $"Status phai la mot trong cac gia tri: {string.Join(", ", validStatuses)}."));
        }

        // Compare the canonical stored value directly so PostgreSQL can use
        // the (CampaignId, Status) index instead of applying LOWER() to the column.
        query = query.Where(d => d.Status == normalized);
    }

    var deliveries = await query
        .OrderBy(d => d.CreatedAt)
        .Select(d => new DeliveryDto(
            d.Id,
            d.CampaignId,
            d.RecipientName,
            d.RecipientAddress,
            d.Channel,
            d.Status,
            d.AttemptCount,
            d.LastError,
            d.ProcessedBy,
            d.CorrelationId,
            d.SentAt,
            d.UpdatedAt))
        .ToListAsync(ct);

    return Results.Ok(deliveries);
});

// 6. POST /campaigns/{id}/retry-failed - Retry all failed deliveries in a campaign.
app.MapPost("/campaigns/{id:guid}/retry-failed", async (
    Guid id,
    NotificationDbContext db,
    RabbitMqPublisher publisher,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    var campaign = await db.Campaigns.FindAsync([id], ct);
    if (campaign is null)
    {
        return Results.NotFound(new ApiError("CAMPAIGN_NOT_FOUND", "Khong tim thay chien dich."));
    }

    // Lock every candidate delivery in a stable order. The Worker uses the same
    // PostgreSQL advisory lock, so a retry request cannot overwrite a result being saved.
    await using var retryTransaction = await db.Database.BeginTransactionAsync(ct);
    var candidateIds = await db.Deliveries
        .AsNoTracking()
        .Where(d => d.CampaignId == id &&
            (d.Status == DeliveryStatuses.Failed || d.Status == DeliveryStatuses.Pending) &&
            d.AttemptCount < MaxDeliveryAttempts)
        .OrderBy(d => d.Id)
        .Select(d => d.Id)
        .ToListAsync(ct);

    foreach (var deliveryId in candidateIds)
    {
        await AcquireDeliveryLockAsync(db, deliveryId, ct);
    }

    // Follow the same Delivery -> Campaign lock order as Worker processing.
    await AcquireCampaignLockAsync(db, id, ct);
    await db.Entry(campaign).ReloadAsync(ct);

    // A previous retry batch is already being dispatched. Do not publish it again
    // merely because another client double-clicked /retry-failed.
    if (campaign.Status == CampaignStatuses.Processing && campaign.CompletedAt is null)
    {
        return Results.Conflict(new ApiError(
            "RETRY_BATCH_IN_PROGRESS",
            "Mot lo retry cua chien dich dang duoc xu ly. Hay kiem tra trang thai truoc khi thu lai."));
    }

    // Re-read after obtaining locks: Worker state may have changed while locks were awaited.
    var retryableDeliveries = await db.Deliveries
        .Where(d => d.CampaignId == id &&
            (d.Status == DeliveryStatuses.Failed || d.Status == DeliveryStatuses.Pending) &&
            d.AttemptCount < MaxDeliveryAttempts)
        .OrderBy(d => d.CreatedAt)
        .ToListAsync(ct);

    var unresolvedCount = await db.Deliveries.CountAsync(d =>
        d.CampaignId == id &&
        (d.Status == DeliveryStatuses.Failed || d.Status == DeliveryStatuses.Pending), ct);
    var maxAttemptsReached = unresolvedCount - retryableDeliveries.Count;

    if (retryableDeliveries.Count == 0)
    {
        return Results.Ok(new
        {
            campaignId = campaign.Id,
            retriedJobs = 0,
            skippedMaxRetryCount = maxAttemptsReached,
            message = unresolvedCount == 0
                ? "Khong co job Pending hoac Failed de phat."
                : $"Tat ca job Pending/Failed da dat gioi han {MaxDeliveryAttempts} lan thu."
        });
    }

    // Persist the retry state before publishing. If the broker fails after only
    // some messages are published, the remaining Pending rows can be picked up again.
    var now = DateTimeOffset.UtcNow;
    foreach (var d in retryableDeliveries)
    {
        d.Status = DeliveryStatuses.Pending;
        d.LastError = null;
        d.UpdatedAt = now;
    }
    campaign.Status = CampaignStatuses.Processing;
    campaign.CompletedAt = null;
    await db.SaveChangesAsync(ct);
    await retryTransaction.CommitAsync(ct);

    var retried = 0;
    try
    {
        foreach (var d in retryableDeliveries)
        {
            var job = new NotificationJobMessage(
                DeliveryId: d.Id,
                CampaignId: campaign.Id,
                Title: campaign.Title,
                Message: campaign.Message,
                Channel: campaign.Channel,
                RecipientName: d.RecipientName,
                RecipientAddress: d.RecipientAddress,
                CorrelationId: d.CorrelationId,
                AttemptNumber: d.AttemptCount + 1);

            await publisher.PublishJobAsync(job, ct);
            retried++;
        }
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to republish failed jobs for campaign {CampaignId}.", campaign.Id);

        // Release the retry-batch marker on broker failure. Pending rows remain
        // recoverable by another /retry-failed request after RabbitMQ is healthy.
        try
        {
            campaign.CompletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception stateException)
        {
            logger.LogError(stateException, "Could not release retry marker for campaign {CampaignId}.", campaign.Id);
        }

        return Results.Json(
            new ApiError("BROKER_UNAVAILABLE", "Khong the ket noi RabbitMQ de chay lai job loi."),
            statusCode: 503);
    }

    logger.LogInformation("Published/resumed {Count} retry jobs for campaign {CampaignId}.", retried, campaign.Id);

    return Results.Accepted($"/campaigns/{campaign.Id}", new
    {
        campaignId = campaign.Id,
        status = campaign.Status,
        retriedJobs = retried,
        skippedMaxRetryCount = maxAttemptsReached,
        maxDeliveryAttempts = MaxDeliveryAttempts
    });
});

// 7. POST /deliveries/{deliveryId}/retry - Retry a single failed delivery.
app.MapPost("/deliveries/{deliveryId:guid}/retry", async (
    Guid deliveryId,
    NotificationDbContext db,
    RabbitMqPublisher publisher,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    await using var retryTransaction = await db.Database.BeginTransactionAsync(ct);
    await AcquireDeliveryLockAsync(db, deliveryId, ct);

    var delivery = await db.Deliveries
        .Include(d => d.Campaign)
        .FirstOrDefaultAsync(d => d.Id == deliveryId, ct);

    if (delivery is null || delivery.Campaign is null)
    {
        return Results.NotFound(new ApiError("DELIVERY_NOT_FOUND", "Khong tim thay job gui thong bao."));
    }

    await AcquireCampaignLockAsync(db, delivery.CampaignId, ct);
    await db.Entry(delivery.Campaign).ReloadAsync(ct);

    if (delivery.Status != DeliveryStatuses.Failed)
    {
        return Results.BadRequest(new ApiError(
            "NOT_FAILED",
            $"Chi cho phep chay lai job Failed (trang thai hien tai: {delivery.Status})."));
    }

    if (delivery.AttemptCount >= MaxDeliveryAttempts)
    {
        return Results.BadRequest(new ApiError(
            "MAX_RETRY_ATTEMPTS_REACHED",
            $"Job da dat gioi han {MaxDeliveryAttempts} lan thu."));
    }

    var job = new NotificationJobMessage(
        DeliveryId: delivery.Id,
        CampaignId: delivery.CampaignId,
        Title: delivery.Campaign.Title,
        Message: delivery.Campaign.Message,
        Channel: delivery.Channel,
        RecipientName: delivery.RecipientName,
        RecipientAddress: delivery.RecipientAddress,
        CorrelationId: delivery.CorrelationId,
        AttemptNumber: delivery.AttemptCount + 1);

    // Save Pending before publishing so the Worker cannot finish and then be
    // overwritten by this API request. A failed publish remains recoverable through
    // /campaigns/{id}/retry-failed, which also scans Pending rows.
    delivery.Status = DeliveryStatuses.Pending;
    delivery.LastError = null;
    delivery.UpdatedAt = DateTimeOffset.UtcNow;
    delivery.Campaign.Status = CampaignStatuses.Processing;
    delivery.Campaign.CompletedAt = null;
    await db.SaveChangesAsync(ct);
    await retryTransaction.CommitAsync(ct);

    try
    {
        await publisher.PublishJobAsync(job, ct);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to publish retry for delivery {DeliveryId}.", delivery.Id);

        // Release the in-progress marker even when the HTTP request was cancelled.
        // The delivery remains Pending and can be safely picked up by /retry-failed.
        try
        {
            delivery.Campaign.CompletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception stateException)
        {
            logger.LogError(stateException,
                "Could not release retry marker for campaign {CampaignId} after single-delivery publish failure.",
                delivery.CampaignId);
        }

        return Results.Json(
            new ApiError("BROKER_UNAVAILABLE", "Khong the ket noi RabbitMQ. Job van o Pending va co the duoc phat lai bang /retry-failed."),
            statusCode: 503);
    }

    return Results.Accepted($"/campaigns/{delivery.CampaignId}/deliveries", new
    {
        deliveryId = delivery.Id,
        status = delivery.Status
    });
});

app.Run();

static async Task AcquireCampaignLockAsync(
    NotificationDbContext db,
    Guid campaignId,
    CancellationToken ct)
{
    // Must match the lock key used by Notification.Worker.Worker.
    var lockKey = BitConverter.ToInt64(campaignId.ToByteArray(), 0) ^ 0x43414D504149474EL;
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

static async Task AcquireDeliveryLockAsync(
    NotificationDbContext db,
    Guid deliveryId,
    CancellationToken ct)
{
    // Must match the lock key used by Notification.Worker.Worker.
    var lockKey = BitConverter.ToInt64(deliveryId.ToByteArray(), 0) ^ 0x44454C4956455259L;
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

static async Task AcquireRecipientEmailLockAsync(
    NotificationDbContext db,
    string normalizedEmail,
    CancellationToken ct)
{
    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedEmail));
    var lockKey = BitConverter.ToInt64(hash, 0);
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

static bool IsValidEmailAddress(string input)
{
    if (string.IsNullOrWhiteSpace(input) || input.Length > 200)
    {
        return false;
    }

    try
    {
        var address = new MailAddress(input);
        return string.Equals(address.Address, input, StringComparison.OrdinalIgnoreCase);
    }
    catch (FormatException)
    {
        return false;
    }
}

static bool IsValidPhoneNumber(string input)
{
    if (string.IsNullOrWhiteSpace(input) || input.Length > 30)
    {
        return false;
    }

    if (input.Any(ch => !char.IsDigit(ch) && ch is not '+' and not '-' and not '(' and not ')' and not ' '))
    {
        return false;
    }

    var plusCount = input.Count(ch => ch == '+');
    if (plusCount > 1 || (plusCount == 1 && !input.StartsWith('+')))
    {
        return false;
    }

    var digitCount = input.Count(char.IsDigit);
    return digitCount is >= 7 and <= 15;
}

static string? NormalizeChannel(string? input)
{
    if (string.IsNullOrWhiteSpace(input))
    {
        return NotificationChannels.Email;
    }

    return input.Trim().ToLowerInvariant() switch
    {
        "email" => NotificationChannels.Email,
        "sms" => NotificationChannels.Sms,
        _ => null
    };
}

static async Task<CampaignSummaryDto> BuildCampaignSummaryAsync(Campaign campaign, NotificationDbContext db)
{
    var counts = await db.Deliveries
        .Where(d => d.CampaignId == campaign.Id)
        .GroupBy(d => d.Status)
        .Select(g => new { Status = g.Key, Count = g.Count() })
        .ToDictionaryAsync(x => x.Status, x => x.Count);

    var pending = counts.GetValueOrDefault(DeliveryStatuses.Pending);
    var sent = counts.GetValueOrDefault(DeliveryStatuses.Sent);
    var failed = counts.GetValueOrDefault(DeliveryStatuses.Failed);

    return ToCampaignSummary(campaign, pending, sent, failed);
}

static CampaignSummaryDto ToCampaignSummary(Campaign c, int pending, int sent, int failed)
{
    var effectiveStatus = c.Status;
    if (c.Status == CampaignStatuses.Processing && pending == 0 && (sent + failed) > 0)
    {
        effectiveStatus = failed > 0
            ? CampaignStatuses.CompletedWithErrors
            : CampaignStatuses.Completed;
    }

    return new CampaignSummaryDto(
        c.Id,
        c.Title,
        c.Message,
        c.Channel,
        effectiveStatus,
        c.TotalRecipients,
        pending,
        sent,
        failed,
        c.CreatedAt,
        c.StartedAt,
        c.CompletedAt);
}

static async Task InitializeDatabaseAsync(IServiceProvider services, ILogger logger)
{
    const int maxRetries = 10;
    for (var attempt = 1; attempt <= maxRetries; attempt++)
    {
        try
        {
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<NotificationDbContext>();
            await db.Database.EnsureCreatedAsync();

            // Serialize the seed check so multiple API instances cannot insert the sample set twice.
            await using var seedTransaction = await db.Database.BeginTransactionAsync();
            await AcquireRecipientEmailLockAsync(db, "__system-seed-recipients__", CancellationToken.None);

            if (!await db.Recipients.AnyAsync())
            {
                db.Recipients.AddRange(
                    new Recipient { FullName = "Nguyen Van An", Email = "an.nguyen@example.com", PhoneNumber = "0901000001" },
                    new Recipient { FullName = "Tran Thi Binh", Email = "binh.tran@example.com", PhoneNumber = "0901000002" },
                    new Recipient { FullName = "Le Van Cuong", Email = "cuong.le@example.com", PhoneNumber = "0901000003" },
                    new Recipient { FullName = "Pham Thi Dung", Email = "dung.pham@example.com", PhoneNumber = "0901000004" },
                    new Recipient { FullName = "Hoang Van Em", Email = "em.hoang@example.com", PhoneNumber = "0901000005" },
                    new Recipient { FullName = "Vo Thi Phuong", Email = "phuong.vo@example.com", PhoneNumber = "0901000006" },
                    new Recipient { FullName = "Do Van Giang", Email = "giang.do@example.com", PhoneNumber = "0901000007" },
                    new Recipient { FullName = "Bui Thi Hoa", Email = "hoa.bui@example.com", PhoneNumber = "0901000008" }
                );
                await db.SaveChangesAsync();
                logger.LogInformation("Seeded 8 sample recipients into database.");
            }

            await seedTransaction.CommitAsync();
            logger.LogInformation("Database initialized successfully.");
            return;
        }
        catch (Exception ex) when (attempt < maxRetries)
        {
            logger.LogWarning(ex, "Database initialization attempt {Attempt}/{Max} failed. Retrying in 2s...", attempt, maxRetries);
            await Task.Delay(2000);
        }
    }
}

record ApiError(string Code, string Message);

record CreateRecipientRequest(string FullName, string Email, string? PhoneNumber);

record RecipientInput(string? Name, string Address);

record CreateCampaignRequest(
    string Title,
    string Message,
    string? Channel,
    List<RecipientInput>? Recipients,
    List<int>? RecipientIds,
    bool UseAllActiveRecipients = false);

record CampaignSummaryDto(
    Guid Id,
    string Title,
    string Message,
    string Channel,
    string Status,
    int TotalRecipients,
    int PendingCount,
    int SentCount,
    int FailedCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt);

record DeliveryDto(
    Guid Id,
    Guid CampaignId,
    string RecipientName,
    string RecipientAddress,
    string Channel,
    string Status,
    int AttemptCount,
    string? LastError,
    string? ProcessedBy,
    string CorrelationId,
    DateTimeOffset? SentAt,
    DateTimeOffset UpdatedAt);
