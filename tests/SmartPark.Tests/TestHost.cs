using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using SmartPark.Data;
using SmartPark.Data.Models;
using SmartPark.Server.Infrastructure.Events;
using SmartPark.Server.Modules.Booking;
using SmartPark.Server.Modules.Catalog;
using SmartPark.Server.Modules.Payment;
using SmartPark.Server.Modules.Pricing;
using SmartPark.Server.Modules.Session;

namespace SmartPark.Tests;

/// <summary>
/// Спільне тестове оточення: БД у пам’яті, паркінг на 4 звичайних місця з тарифом
/// 40/20 грн за годину, водій з авто, сервіси модулів і контролери.
/// </summary>
public sealed class TestHost
{
    public readonly AppDbContext Db;
    public readonly SessionService Sessions;
    public readonly PricingService Pricing;
    public readonly PaymentService Payments;
    public readonly Outbox Outbox;
    public readonly CatalogService Catalog;
    public readonly IConfiguration Config;
    public readonly Guid ParkingId = Guid.NewGuid();
    public readonly Guid DriverId = Guid.NewGuid();
    public const string DriverPlate = "AA7777AA";

    public TestHost(int regularSpots = 4)
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        QuestPDF.Settings.CheckIfAllTextGlyphsAreAvailable = false;

        Db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            // InMemory не підтримує транзакції – для тестів логіки це допустимо.
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Payment:FailureRate"] = "0",
            ["Storage:ReceiptsPath"] = Path.Combine(Path.GetTempPath(), "sp-tests")
        }).Build();

        Outbox = new Outbox(Db);
        Catalog = new CatalogService(Db, new MemoryCache(new MemoryCacheOptions()), Outbox);
        Pricing = new PricingService(Db);
        Payments = new PaymentService(Db, new FakePaymentProvider(Config), new ReceiptService(Config), Outbox);
        Sessions = new SessionService(Db, Catalog, Pricing, Payments, Outbox, Config);

        var parking = new Parking { Id = ParkingId, Name = "Тестовий", Status = ParkingStatus.Active };
        var level = new Level { ParkingId = ParkingId, Name = "1", Number = 1 };
        for (var i = 1; i <= regularSpots; i++)
            level.Spots.Add(new Spot { ParkingId = ParkingId, Code = $"1-{i:00}" });
        parking.Levels.Add(level);
        Db.Parkings.Add(parking);

        var tariff = new Tariff { ParkingId = ParkingId, Name = "Базовий" };
        tariff.Versions.Add(new TariffVersion
        {
            TariffId = tariff.Id, ValidFrom = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            DayRate = 40, NightRate = 20, NightStartHour = 22, NightEndHour = 7, FreeMinutes = 15, DailyMax = 400
        });
        Db.Tariffs.Add(tariff);
        Db.Vehicles.Add(new Vehicle { OwnerId = DriverId, Plate = DriverPlate });
        Db.SaveChanges();
    }

    public BookingsController Bookings() => WithUser(new BookingsController(Db, Pricing, Payments, Catalog, Outbox));

    public PaymentsController PaymentsApi() => WithUser(new PaymentsController(Db, Payments, Sessions));

    private T WithUser<T>(T controller) where T : ControllerBase
    {
        var identity = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, DriverId.ToString()),
            new Claim(ClaimTypes.Name, "driver@test")
        }, "test");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
        };
        return controller;
    }
}
