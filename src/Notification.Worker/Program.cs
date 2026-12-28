using BulkNotification.Shared;
using Microsoft.EntityFrameworkCore;
using Notification.Worker;

var builder = Host.CreateApplicationBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("Missing ConnectionStrings:Default configuration.");

builder.Services.AddDbContext<NotificationDbContext>(options =>
    options.UseNpgsql(connectionString));

var rabbitOptions = builder.Configuration.GetSection("RabbitMq").Get<RabbitMqOptions>() ?? new RabbitMqOptions();
var workerOptions = builder.Configuration.GetSection("Worker").Get<WorkerOptions>() ?? new WorkerOptions();

builder.Services.AddSingleton(rabbitOptions);
builder.Services.AddSingleton(workerOptions);
builder.Services.AddSingleton<NotificationSender>();
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();
