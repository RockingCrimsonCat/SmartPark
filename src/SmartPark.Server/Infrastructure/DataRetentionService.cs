using Microsoft.EntityFrameworkCore;
using SmartPark.Data;
using SmartPark.Data.Models;

namespace SmartPark.Server.Infrastructure;

/// <summary>
/// Фонове очищення службових таблиць, які інакше ростуть необмежено (EX-04):
/// оброблені події Outbox, записи ідемпотентності, телеметрія сенсорів, видані й прострочені
/// команди пристроям, прочитані сповіщення. Журнал аудиту не очищується (історія змін, UC18).
/// Строки зберігання задаються в секції Retention конфігурації (у днях).
/// </summary>
public class DataRetentionService : BackgroundService
{
    private static readonly TimeSpan Period = TimeSpan.FromHours(6);
    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _config;
    private readonly ILogger<DataRetentionService> _log;

    public DataRetentionService(IServiceScopeFactory scopes, IConfiguration config, ILogger<DataRetentionService> log)
    {
        _scopes = scopes;
        _config = config;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromMinutes(1), ct); // не навантажувати БД під час запуску
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await CleanAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Data retention failed");
            }
            await Task.Delay(Period, ct);
        }
    }

    private DateTime Before(string key, int defaultDays) =>
        DateTime.UtcNow.AddDays(-_config.GetValue($"Retention:{key}", defaultDays));

    public async Task CleanAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var outbox = Before("OutboxDays", 7);
        var processed = Before("ProcessedEventsDays", 30);
        var telemetry = Before("TelemetryDays", 90);
        var commands = Before("CommandsDays", 30);
        var notifications = Before("NotificationsDays", 90);

        var removed = new Dictionary<string, int>
        {
            ["outbox"] = await db.OutboxEvents.Where(e => e.ProcessedAt != null && e.ProcessedAt < outbox).ExecuteDeleteAsync(ct),
            ["processed"] = await db.ProcessedEvents.Where(e => e.ProcessedAt < processed).ExecuteDeleteAsync(ct),
            ["telemetry"] = await db.Telemetry.Where(t => t.Timestamp < telemetry).ExecuteDeleteAsync(ct),
            ["commands"] = await db.DeviceCommands.Where(c => c.Status != CommandStatus.Pending && c.CreatedAt < commands).ExecuteDeleteAsync(ct),
            ["notifications"] = await db.Notifications.Where(n => n.IsRead && n.CreatedAt < notifications).ExecuteDeleteAsync(ct)
        };
        if (removed.Values.Any(v => v > 0))
            _log.LogInformation("Data retention: {@Removed}", removed);
    }
}
