using FinancialAppApi.Database;
using FinancialAppApi.Models;
using Microsoft.EntityFrameworkCore;

namespace FinancialAppApi.Services;

internal static class VariableBills
{
    internal static IQueryable<BillSample> Recent(AppDbContext db, string id) =>
        db.RecurringPaymentOccurrences.AsNoTracking()
            .Where(x => x.RecurringPaymentId == id && x.Status == RecurringOccurrenceStatus.Paid && x.ScheduledAmount > 0)
            .OrderByDescending(x => x.OccurrenceDate).Take(3)
            .Select(x => new BillSample(x.OccurrenceDate, x.ScheduledAmount!.Value));

    internal static async Task RefreshAsync(AppDbContext db, RecurringPayment bill, CancellationToken token)
    {
        if (bill.AmountMode == RecurringPaymentAmountMode.Fixed) return;
        var samples = await Recent(db, bill.Id).ToListAsync(token);
        if (samples.Count > 0 && bill.AmountMode is RecurringPaymentAmountMode.Last or RecurringPaymentAmountMode.Average)
        {
            var estimate = bill.AmountMode == RecurringPaymentAmountMode.Last ? samples[0].Amount
                : Math.Round(samples.Average(x => x.Amount), 2, MidpointRounding.AwayFromZero);
            bill.Amount = Math.Sign(bill.Amount) * estimate;
        }
        var pending = await db.RecurringPaymentOccurrences.Where(x => x.RecurringPaymentId == bill.Id
            && x.Status == RecurringOccurrenceStatus.Pending).ToListAsync(token);
        foreach (var row in pending.Where(x => db.Entry(x).State != EntityState.Deleted))
            row.ScheduledAmount = Math.Abs(bill.Amount);
    }
}
