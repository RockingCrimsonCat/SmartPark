using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SmartPark.Contracts;
using SmartPark.Data.Models;
using SmartPark.Server.Modules.Booking;
using Xunit;

namespace SmartPark.Tests;

/// <summary>
/// Тести етапу тестування (звіт про дефекти BR-01…BR-07). Кожен тест відтворює сценарій
/// з картки дефекту і перевіряє очікуваний результат. Після виправлення залишаються
/// як регресійні.
/// </summary>
public class DefectRegressionTests
{
    private static VehicleDetectedRequest Lane(TestHost h, string plate, string lane, DateTime at) =>
        new(Guid.NewGuid(), h.ParkingId, plate, 0.95, lane, at);

    /// <summary>BR-01. Гість оплатив за QR, але виїхав пізніше ніж через 15 хв – доплата лише за додатковий час.</summary>
    [Fact]
    public async Task BR01_LateExitAfterQrPayment_ChargesOnlyExtraTime()
    {
        var h = new TestHost();
        var entry = DateTime.UtcNow.AddHours(-3).AddMinutes(-40);
        var decision = await h.Sessions.ProcessEntryAsync(Lane(h, "BC1234BC", "BAR-IN-1", entry));
        var sessionId = decision.SessionId!.Value;

        // Оплата за QR 40 хвилин тому (за 3 години), після чого водій затримався.
        await h.PaymentsApi().PaySession(sessionId);
        var paidAt = entry.AddHours(3);
        var paid = await h.Pricing.CalculateAsync(h.ParkingId, entry, paidAt);
        var session = await h.Db.Sessions.SingleAsync(s => s.Id == sessionId);
        var payment = await h.Db.Payments.SingleAsync(p => p.ReferenceId == sessionId);
        session.PaidAt = paidAt;
        session.Amount = payment.Amount = paid;
        await h.Db.SaveChangesAsync();

        var exit = await h.Sessions.ProcessExitAsync(Lane(h, "BC1234BC", "BAR-OUT-1", DateTime.UtcNow));

        var total = await h.Pricing.CalculateAsync(h.ParkingId, entry, DateTime.UtcNow);
        Assert.Equal(GateDecisionType.PaymentRequired, exit.Decision);
        Assert.Equal(total - paid, exit.Amount);                  // до сплати лише різниця
    }

    /// <summary>BR-02. Сторінка оплати за QR не враховує бронювання: водій з оплаченим бронюванням бачить повну суму.</summary>
    [Fact]
    public async Task BR02_QrPaymentPage_RespectsBooking()
    {
        var h = new TestHost();
        var start = DateTime.UtcNow.AddHours(-1);
        h.Db.Bookings.Add(new Booking
        {
            UserId = h.DriverId, ParkingId = h.ParkingId, Plate = TestHost.DriverPlate, Status = BookingStatus.Confirmed,
            StartTime = start, EndTime = start.AddHours(4), Price = 170
        });
        await h.Db.SaveChangesAsync();
        var decision = await h.Sessions.ProcessEntryAsync(Lane(h, TestHost.DriverPlate, "BAR-IN-1", start.AddMinutes(5)));

        var page = (OkObjectResult)await h.PaymentsApi().SessionToPay(decision.SessionId!.Value);

        var amount = (decimal)page.Value!.GetType().GetProperty("amount")!.GetValue(page.Value)!;
        Assert.Equal(0m, amount);
    }

    /// <summary>BR-03. Бронювання місця типу, якого на паркінгу немає (зарядка для електромобіля).</summary>
    [Fact]
    public async Task BR03_BookingOfMissingSpotType_IsRejected()
    {
        var h = new TestHost();
        var start = DateTime.UtcNow.AddHours(2);
        var result = await h.Bookings().Create(new CreateBookingRequest(h.ParkingId, TestHost.DriverPlate,
            start, start.AddHours(2), SpotType.Electric));

        Assert.IsType<ConflictObjectResult>(result);
    }

    /// <summary>BR-04. Продовження бронювання не перевіряє наявність місць на новий інтервал.</summary>
    [Fact]
    public async Task BR04_ExtendBooking_ChecksCapacity()
    {
        var h = new TestHost(regularSpots: 2);                     // під бронювання – 1 місце
        var start = DateTime.UtcNow.AddHours(2);
        var mine = (OkObjectResult)await h.Bookings().Create(new CreateBookingRequest(h.ParkingId,
            TestHost.DriverPlate, start, start.AddHours(1), SpotType.Regular));
        h.Db.Bookings.Add(new Booking
        {
            UserId = Guid.NewGuid(), ParkingId = h.ParkingId, Plate = "KA0002KA", Status = BookingStatus.Confirmed,
            StartTime = start.AddHours(1), EndTime = start.AddHours(3), Price = 90
        });
        await h.Db.SaveChangesAsync();

        var result = await h.Bookings().Extend(((Booking)mine.Value!).Id, new ExtendBookingRequest(start.AddHours(3)));

        Assert.IsType<ConflictObjectResult>(result);
    }

    /// <summary>BR-05. Скасування продовженого бронювання: повернення не може перевищувати суму платежу.</summary>
    [Fact]
    public async Task BR05_CancelAfterExtension_RefundsEachPaymentWithinItsAmount()
    {
        var h = new TestHost();
        var start = DateTime.UtcNow.AddHours(5);
        var created = (OkObjectResult)await h.Bookings().Create(new CreateBookingRequest(h.ParkingId,
            TestHost.DriverPlate, start, start.AddHours(1), SpotType.Regular));
        var id = ((Booking)created.Value!).Id;
        await h.Bookings().Extend(id, new ExtendBookingRequest(start.AddHours(3)));

        await h.Bookings().Cancel(id);

        var payments = await h.Db.Payments.Where(p => p.ReferenceId == id && p.Amount > 0).ToListAsync();
        var refunds = await h.Db.Refunds.ToListAsync();
        Assert.Equal(2, payments.Count);
        foreach (var p in payments)
            Assert.True(refunds.Where(r => r.PaymentId == p.Id).Sum(r => r.Amount) <= p.Amount);
        Assert.Equal(payments.Sum(p => p.Amount), refunds.Sum(r => r.Amount));
    }

    /// <summary>BR-06. Повторне спрацювання камери в’їзду, поки сесія очікує оплати, відкриває другу сесію.</summary>
    [Fact]
    public async Task BR06_EntryWhileAwaitingPayment_IsDenied()
    {
        var h = new TestHost();
        await h.Sessions.ProcessEntryAsync(Lane(h, "BI5555BI", "BAR-IN-1", DateTime.UtcNow.AddHours(-2)));
        var exit = await h.Sessions.ProcessExitAsync(Lane(h, "BI5555BI", "BAR-OUT-1", DateTime.UtcNow));
        Assert.Equal(GateDecisionType.PaymentRequired, exit.Decision);

        var again = await h.Sessions.ProcessEntryAsync(Lane(h, "BI5555BI", "BAR-IN-1", DateTime.UtcNow));

        Assert.Equal(GateDecisionType.Deny, again.Decision);
        Assert.Equal(1, await h.Db.Sessions.CountAsync());
    }

    /// <summary>BR-07. Перехід на зимовий час (25.10.2026, 04:00 → 03:00): 4 фактичні нічні години.</summary>
    [Fact]
    public async Task BR07_DaylightSavingTransition_ChargesRealHours()
    {
        var h = new TestHost();
        var from = new DateTime(2026, 10, 24, 23, 0, 0, DateTimeKind.Utc);   // 02:00 за Києвом (літній час)
        var to = new DateTime(2026, 10, 25, 3, 0, 0, DateTimeKind.Utc);      // 05:00 за Києвом (зимовий час)

        var amount = await h.Pricing.CalculateAsync(h.ParkingId, from, to);

        Assert.Equal(4 * 20m, amount);
    }
}
