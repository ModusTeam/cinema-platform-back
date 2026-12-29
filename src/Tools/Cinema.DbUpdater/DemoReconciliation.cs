using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Enums;
using Cinema.Infrastructure.Persistence;
using Cinema.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Cinema.DbUpdater;

internal static class DemoReconciliation
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException($"Demo reconciliation failed: {detail}.");
    }

    public static async Task<(object Distributions, object Financials)> VerifyAsync(
        ApplicationDbContext db, MockSimulatorSnapshot snapshot, List<EntityId<Order>> ids,
        HashSet<EntityId<Order>> completed, Dictionary<Guid, S6CustomerSeedSpec> customers, DateTime reference,
        CancellationToken ct)
    {
        var orders = await db.Orders.AsNoTracking().Where(o => ids.Contains(o.Id)).ToDictionaryAsync(o => o.Id, ct);
        var tickets = await db.Tickets.AsNoTracking().Where(t => ids.Contains(t.OrderId)).ToListAsync(ct);
        var byOrder = tickets.ToLookup(t => t.OrderId);
        Require(orders.Count == 2000 && tickets.Count == 4500, "order/ticket count");
        foreach (var order in orders.Values)
        {
            var group = byOrder[order.Id].ToArray();
            Require(group.Length is >= 1 and <= 10 && group.Select(t => t.SeatId).Distinct().Count() == group.Length &&
                group.All(t => t.SessionId == order.SessionId) && group.Sum(t => t.PriceSnapshot) == order.TotalAmount && order.BookingDate <= reference &&
                order.BookingDate >= reference.AddDays(-customers[order.UserId].RegisteredDaysAgo), $"order {order.Id.Value}");
        }
        var sizes = orders.Keys.GroupBy(id => byOrder[id].Count()).ToDictionary(g => g.Key, g => g.Count());
        var states = tickets.GroupBy(t => t.TicketStatus.ToString()).ToDictionary(g => g.Key, g => g.Count());
        var classes = tickets.GroupBy(t => t.SeatClassSnapshot!).ToDictionary(g => g.Key, g => g.Count());
        var tiers = completed.GroupBy(id => customers[orders[id].UserId].TargetTier).ToDictionary(g => g.Key, g => g.Count());
        var distributions = new
        {
            sizes, tickets = states,
            classes = new[] { ("Standard",2925), ("Premium",1125), ("VIP",450) }
                .Select(x => new { name = x.Item1, target = x.Item2, actual = classes.GetValueOrDefault(x.Item1) }),
            completedByTargetTier = new[] { ("BRONZE",200), ("SILVER",300), ("GOLD",150) }
                .Select(x => new { name = x.Item1, target = x.Item2, actual = tiers.GetValueOrDefault(x.Item1) }),
            allocation = "Seat classes follow hall inventory and concentrated occupancy. Tiers are scenario targets pending Loyalty qualification."
        };

        var attempts = await db.CheckoutAttempts.AsNoTracking().Where(a => ids.Contains(a.OrderId)).ToListAsync(ct);
        var refunds = await db.RefundOperations.AsNoTracking().Where(r => ids.Contains(r.OrderId)).ToListAsync(ct);
        var refundIds = refunds.Select(r => r.Id).ToArray();
        var observations = await db.Set<RefundProviderObservation>().AsNoTracking()
            .Where(o => refundIds.Contains(o.OperationId)).ToDictionaryAsync(o => o.OperationId, ct);
        var charges = snapshot.Payments.ToDictionary(p => p.AttemptId);
        var returns = snapshot.Refunds.ToDictionary(r => r.OperationId);
        int confirmed = 0, declined = 0, open = 0, providerOnlySuccess = 0, providerOnlyDecline = 0, unavailable = 0;
        decimal gross = 0, returned = 0;
        Require(attempts.Count == 1430 && attempts.DistinctBy(a => a.OrderId).Count() == attempts.Count, "attempt count");
        foreach (var attempt in attempts)
        {
            var order = orders[attempt.OrderId];
            Require(attempt.UserId == order.UserId && attempt.SessionId == order.SessionId.Value &&
                attempt.AmountToPay == order.TotalAmount - order.PointsUsed && attempt.ChargeCurrency == "UAH" &&
                attempt.DebitPoints.GetValueOrDefault() == order.PointsUsed, $"attempt {attempt.Id}");
            bool pending = order.Status is OrderStatus.PaymentProcessing or OrderStatus.PaymentOutcomeUnknown;
            Require(pending == (attempt.ClosedAt == null), $"closure {attempt.Id}");
            if (pending) open++;
            if (!charges.TryGetValue(attempt.Id, out var charge))
            {
                Require(pending && attempt.PaymentKey!.EndsWith("-pay-08", StringComparison.Ordinal), $"missing charge {attempt.Id}");
                unavailable++;
                continue;
            }
            Require(charge.IdempotencyKey == attempt.PaymentKey && charge.Amount == attempt.AmountToPay &&
                charge.OccurredAtUtc == attempt.PaymentStartedAtUtc && charge.OccurredAtUtc <= reference &&
                charge.Currency == attempt.ChargeCurrency && charge.OrderReference == order.Id.Value.ToString("D"), $"charge {attempt.Id}");
            if (pending)
            {
                var expected = attempt.PaymentKey![^6..] switch
                {
                    "pay-01" or "pay-03" or "pay-04" => PaymentProviderStatus.Pending,
                    "pay-02" or "pay-05" => PaymentProviderStatus.RequiresAction,
                    "pay-06" => PaymentProviderStatus.Succeeded,
                    "pay-07" => PaymentProviderStatus.Declined,
                    "pay-09" or "pay-10" => PaymentProviderStatus.Unknown,
                    _ => throw new InvalidOperationException("Unexpected pending payment.")
                };
                Require(charge.Status == expected, $"PAY status {attempt.Id}");
                if (expected == PaymentProviderStatus.Succeeded) providerOnlySuccess++;
                if (expected == PaymentProviderStatus.Declined) providerOnlyDecline++;
            }
            else if (order.Status == OrderStatus.Failed)
            {
                Require(attempt.PaymentState == CheckoutPaymentState.Declined &&
                    charge.Status == PaymentProviderStatus.Declined, $"decline {attempt.Id}");
                declined++;
            }
            else
            {
                Require(order.Status is OrderStatus.Paid or OrderStatus.Cancelled &&
                    attempt.PaymentState == CheckoutPaymentState.Succeeded && charge.Status == PaymentProviderStatus.Succeeded &&
                    charge.ProviderPaymentId == order.PaymentTransactionId && charge.ProviderPaymentId == attempt.ProviderPaymentId &&
                    charge.Amount == order.PaidAmount && charge.Currency == order.PaidCurrency, $"payment {attempt.Id}");
                confirmed++;
                gross += charge.Amount;
            }
        }
        foreach (var refund in refunds)
        {
            var order = orders[refund.OrderId];
            Require(refund.State == RefundState.Succeeded && order.Status == OrderStatus.Cancelled &&
                order.PaidAmount == refund.Amount && order.PaymentTransactionId == refund.ChargeReference &&
                refund.ApprovedAtUtc <= reference && returns.TryGetValue(refund.Id, out var result) &&
                result.OccurredAtUtc == refund.DispatchStartedAtUtc && result.Status == PaymentProviderStatus.Succeeded && result.RefundIdempotencyKey == refund.ProviderKey &&
                result.Amount == refund.Amount && result.Currency == refund.Currency && result.ProviderPaymentId == refund.ChargeReference &&
                observations.TryGetValue(refund.Id, out var observation) && observation.Outcome == RefundState.Succeeded &&
                observation.ProviderReference == result.ProviderRefundId, $"refund {refund.Id}");
            returned += refund.Amount;
        }
        Require(confirmed == 1320 && refunds.Count == 120 && declined == 100 && open == 10 &&
            providerOnlySuccess == 1 && providerOnlyDecline == 1 && unavailable == 1 &&
            gross - returned == orders.Values.Where(o => o.Status == OrderStatus.Paid).Sum(o => o.PaidAmount), "financial totals");
        return (distributions, new
        {
            attempts = attempts.Count, confirmed, declined, open, refunds = refunds.Count,
            gross, returned, net = gross - returned, currency = "UAH", providerOnlySuccess, providerOnlyDecline, unavailable,
            paymentMethods = attempts.Where(a => a.PaymentState == CheckoutPaymentState.Succeeded)
                .GroupBy(a => (a.ApplyGoldUpgrade, a.UseLoyaltyPoints))
                .OrderBy(g => g.Key).Select(g => new
                {
                    gold = g.Key.ApplyGoldUpgrade, points = g.Key.UseLoyaltyPoints, count = g.Count(),
                    refunded = g.Count(a => orders[a.OrderId].Status == OrderStatus.Cancelled)
                }),
            refundReasons = refunds.GroupBy(r => r.Reason).ToDictionary(g => g.Key, g => g.Count()),
            declineReasons = snapshot.Payments.Where(p => p.Behavior == MockPaymentBehavior.Decline)
                .GroupBy(p => p.ErrorCode!).ToDictionary(g => g.Key, g => g.Count()),
            unverifiedDebits = attempts.Count(a => a.DebitState == CheckoutDebitState.Pending),
            scope = "Platform and mock cash only", loyaltyVerified = false
        });
    }
}
