using Microsoft.EntityFrameworkCore;
using SmartPark.Contracts;
using SmartPark.Data.Models;
using SmartPark.Server.Modules.Device;
using SmartPark.Server.Modules.Incident;
using Xunit;

namespace SmartPark.Tests;

/// <summary>Регресійні тести дефектів, виявлених під час дослідної експлуатації (EX-01…EX-03).</summary>
public class OperationDefectTests
{
    private static DeviceService Devices(TestHost h) => new(h.Db, h.Catalog, h.Outbox);

    /// <summary>EX-01. Команди, що накопичилися, поки edge-шлюз був офлайн, не виконуються після відновлення зв’язку.</summary>
    [Fact]
    public async Task EX01_StaleBarrierCommands_AreNotDelivered()
    {
        var h = new TestHost();
        h.Db.DeviceCommands.Add(new DeviceCommand { ParkingId = h.ParkingId, DeviceCode = "BAR-IN-1", Command = "open",
            Reason = "старий в’їзд", CreatedAt = DateTime.UtcNow.AddDays(-18) });
        h.Db.DeviceCommands.Add(new DeviceCommand { ParkingId = h.ParkingId, DeviceCode = "BAR-OUT-1", Command = "open",
            Reason = "поточний виїзд" });
        await h.Db.SaveChangesAsync();

        var delivered = await Devices(h).TakePendingCommandsAsync(h.ParkingId);

        Assert.Single(delivered);
        Assert.Equal("BAR-OUT-1", delivered[0].DeviceCode);
        Assert.Equal(1, await h.Db.DeviceCommands.CountAsync(c => c.Status == CommandStatus.Expired));
    }

    /// <summary>EX-01. Оператор одразу отримує відмову, якщо edge-шлюз паркінгу не на зв’язку.</summary>
    [Fact]
    public async Task EX01_ManualOpen_WhenGatewayOffline_IsRejected()
    {
        var h = new TestHost();
        var barrier = new Device { ParkingId = h.ParkingId, Code = "BAR-IN-1", Type = DeviceType.Barrier };
        h.Db.Devices.AddRange(barrier, new Device { ParkingId = h.ParkingId, Code = "GW-1", Type = DeviceType.Gateway,
            LastHeartbeat = DateTime.UtcNow.AddMinutes(-30) });
        await h.Db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Devices(h).OpenBarrierManuallyAsync(barrier.Id, "виклик через інтерком", "operator"));
        Assert.Equal(0, await h.Db.DeviceCommands.CountAsync());
    }

    /// <summary>EX-02, EX-03. Назва автоматичного інциденту містить паркінг; після відновлення зв’язку інцидент вирішується.</summary>
    [Fact]
    public async Task EX02_EX03_DeviceIncident_NamesParking_AndIsResolvedWhenBackOnline()
    {
        var h = new TestHost();
        var camera = new Device { ParkingId = h.ParkingId, Code = "CAM-IN-1", Type = DeviceType.Camera };
        h.Db.Devices.Add(camera);
        await h.Db.SaveChangesAsync();

        await new DeviceOfflineHandler(h.Db, h.Outbox).HandleAsync(new DeviceWentOffline(camera.Id, h.ParkingId, "CAM-IN-1"), default);
        await h.Db.SaveChangesAsync();
        var incident = await h.Db.Incidents.SingleAsync();
        Assert.StartsWith("Тестовий:", incident.Title);

        await new DeviceBackOnlineHandler(h.Db).HandleAsync(new DeviceBackOnline(camera.Id, h.ParkingId, "CAM-IN-1"), default);
        await h.Db.SaveChangesAsync();
        Assert.Equal(IncidentStatus.Resolved, (await h.Db.Incidents.SingleAsync()).Status);
        Assert.Equal(1, await h.Db.IncidentComments.CountAsync());
    }
}
