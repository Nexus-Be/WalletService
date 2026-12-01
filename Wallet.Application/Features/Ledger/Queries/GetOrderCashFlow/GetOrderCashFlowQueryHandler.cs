namespace Wallet.Application.Features.Ledger.Queries.GetOrderCashFlow;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Wallet.Application.Common;
using Wallet.Application.Common.Models;
using Wallet.Application.Interfaces;
using Wallet.Domain.Entities;
using Wallet.Domain.Enums;
using Wallet.Domain.Exceptions;

internal sealed class GetOrderCashFlowQueryHandler(IWalletDbContext context)
    : IRequestHandler<GetOrderCashFlowQuery, OrderCashFlowResult>
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    public async Task<OrderCashFlowResult> Handle(GetOrderCashFlowQuery request, CancellationToken ct)
    {
        var from = request.FromDate.ToUniversalTime();
        var to = request.ToDate.ToUniversalTime();
        if (from.Year < 2000 || to.Year > 9998 || from >= to || (to - from).TotalDays > 36600 ||
            request.Bucket is not ("day" or "month" or "quarter" or "year"))
        {
            throw InvalidRange();
        }

        var periods = new List<DateOnly>();
        for (var period = StartOfPeriod(from.ToOffset(VietnamOffset).DateTime, request.Bucket);
             new DateTimeOffset(period.ToDateTime(TimeOnly.MinValue), VietnamOffset) < to;
             period = NextPeriod(period, request.Bucket))
        {
            if (periods.Count == 400) throw InvalidRange();
            periods.Add(period);
        }

        var (page, pageSize) = PaginationConstants.Normalize(request.Page, request.PageSize);
        var platformWallet = context.Wallets.AsNoTracking().Where(w => w.UserId == PlatformRevenueAccount.UserId);
        var transactions = context.WalletTransactions.AsNoTracking().Where(t =>
            t.Status == TransactionStatus.Success && t.ReferenceId != null &&
            (t.Type == WalletTransactionType.PurchaseDebit ||
             t.Type == WalletTransactionType.DirectGatewayPayment ||
             t.Type == WalletTransactionType.OrderPaymentAdjustmentDebit ||
             t.Type == WalletTransactionType.OrderPaymentAdjustmentRefund ||
             t.Type == WalletTransactionType.EscrowCancellationRefund ||
             t.Type == WalletTransactionType.RefundCredit ||
             t.Type == WalletTransactionType.RefundFundRefund ||
             t.Type == WalletTransactionType.EscrowRelease ||
             t.Type == WalletTransactionType.PlatformSubsidyCredit ||
             (t.Type == WalletTransactionType.PlatformFeeCredit && platformWallet.Any(w => w.Id == t.WalletId))));
        var settlements = context.OrderSettlements.AsNoTracking().Where(s => s.CreatedAt >= from && s.CreatedAt < to);

        var data = transactions.Select(t => new
        {
            t.Id, CreatedAt = t.Type == WalletTransactionType.DirectGatewayPayment ? t.UpdatedAt : t.CreatedAt,
            Type = (int)t.Type, OrderId = (Guid?)null, SubOrderId = (Guid?)null,
            t.ReferenceId, t.Amount, Before = (decimal?)t.BalanceBefore, After = (decimal?)t.BalanceAfter,
            Seller = 0m, Fee = 0m, Shipping = 0m, Voucher = 0m
        }).Where(t => t.CreatedAt >= from && t.CreatedAt < to).Concat(settlements.Select(s => new
        {
            s.Id, s.CreatedAt, Type = -1, OrderId = (Guid?)s.ParentOrderId, SubOrderId = (Guid?)s.SubOrderId,
            ReferenceId = (Guid?)null, Amount = s.OrderEscrowAmount + s.DepositEscrowAmount,
            Before = (decimal?)null, After = (decimal?)null, Seller = s.SellerReceiveAmount,
            Fee = s.PlatformFeeAmount, Shipping = s.ShippingAmount, Voucher = s.SubsidyAmount
        }));

        var count = await data.CountAsync(ct);
        var offset = (long)(page - 1) * pageSize;
        var rows = offset >= count ? [] : await data
            .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).ThenBy(e => e.Type)
            .Skip((int)offset).Take(pageSize).ToListAsync(ct);
        var settlementIds = rows.Where(e => e.Type == -1).Select(e => e.Id.ToString()).ToArray();
        var audit = settlementIds.Length == 0 ? [] : await context.AuditLogs.AsNoTracking()
            .Where(a => a.Action == AuditAction.OrderSettlement && a.EntityName == nameof(OrderSettlement)
                && settlementIds.Contains(a.EntityId))
            .OrderByDescending(a => a.CreatedAt).Select(a => new { a.EntityId, a.OldValues, a.NewValues }).ToListAsync(ct);
        var settlementAudit = audit.ToLookup(a => a.EntityId);
        var entries = rows.Select(e =>
        {
            var type = (WalletTransactionType)e.Type;
            var order = type is WalletTransactionType.PurchaseDebit or WalletTransactionType.DirectGatewayPayment
                or WalletTransactionType.OrderPaymentAdjustmentDebit or WalletTransactionType.OrderPaymentAdjustmentRefund
                or WalletTransactionType.EscrowCancellationRefund;
            var subOrder = type is WalletTransactionType.EscrowRelease or WalletTransactionType.PlatformFeeCredit
                or WalletTransactionType.PlatformSubsidyCredit;
            var snapshot = settlementAudit[e.Id.ToString()].FirstOrDefault();
            var payment = type is WalletTransactionType.PurchaseDebit or WalletTransactionType.DirectGatewayPayment;
            return new CashFlowEntry(e.Id, e.Type < 0 ? "OrderAllocation" : type.ToString(),
                e.OrderId ?? (order ? e.ReferenceId : null), e.SubOrderId ?? (subOrder ? e.ReferenceId : null),
                e.ReferenceId, e.Amount, e.Before, e.After, e.Seller, e.Fee, e.Shipping, e.Voucher, e.CreatedAt,
                payment ? 0m : ReadEscrow(snapshot?.OldValues),
                payment ? e.Amount : ReadEscrow(snapshot?.NewValues));
        }).ToArray();

        var aggregates = await data
            .GroupBy(e => new
            {
                Year = e.CreatedAt.UtcDateTime.AddHours(7).Year,
                Month = request.Bucket == "year" ? 1 : e.CreatedAt.UtcDateTime.AddHours(7).Month,
                Day = request.Bucket == "day" ? e.CreatedAt.UtcDateTime.AddHours(7).Day : 1,
                e.Type
            })
            .Select(g => new { g.Key, Amount = g.Sum(e => e.Type == -1 ? e.Shipping : e.Amount), Voucher = g.Sum(e => e.Voucher) })
            .ToListAsync(ct);

        var groups = aggregates.ToLookup(e => StartOfPeriod(new DateTime(e.Key.Year, e.Key.Month, e.Key.Day), request.Bucket));
        var points = periods.Select(period =>
        {
            var values = groups[period].ToLookup(e => e.Key.Type, e => e.Amount);
            decimal Sum(WalletTransactionType type) => values[(int)type].Sum();
            var voucher = groups[period].Sum(e => e.Voucher);
            return new CashFlowPoint(period, new CashFlowAmounts(
                Sum(WalletTransactionType.PurchaseDebit) + Sum(WalletTransactionType.DirectGatewayPayment)
                    + Sum(WalletTransactionType.OrderPaymentAdjustmentDebit),
                Sum(WalletTransactionType.EscrowRelease) + Sum(WalletTransactionType.PlatformSubsidyCredit),
                Sum(WalletTransactionType.OrderPaymentAdjustmentRefund) + Sum(WalletTransactionType.EscrowCancellationRefund)
                    + Sum(WalletTransactionType.RefundCredit) + Sum(WalletTransactionType.RefundFundRefund),
                Sum(WalletTransactionType.PlatformFeeCredit), values[-1].Sum(), voucher));
        }).ToArray();

        var totals = new CashFlowAmounts(
            points.Sum(p => p.Amounts.BuyerReceipts), points.Sum(p => p.Amounts.SellerCredits),
            points.Sum(p => p.Amounts.BuyerRefunds), points.Sum(p => p.Amounts.PlatformFees),
            points.Sum(p => p.Amounts.SimulatedShipping), points.Sum(p => p.Amounts.VoucherFunding));
        var balance = await context.OrderEscrows.AsNoTracking()
            .SumAsync(e => (decimal?)e.RemainingAmount, ct) ?? 0m;
        var platformBalance = await platformWallet.Select(w => (decimal?)w.Balance).FirstOrDefaultAsync(ct);
        var platformNetRevenueBalance = await transactions
            .Where(t => t.Type == WalletTransactionType.PlatformFeeCredit)
            .Select(t => (decimal?)t.Amount)
            .Concat(context.OrderSettlements.AsNoTracking().Select(s => (decimal?)-s.SubsidyAmount))
            .SumAsync(ct) ?? 0m;
        return new OrderCashFlowResult(balance, platformBalance, platformNetRevenueBalance, totals, points,
            new PagedData<CashFlowEntry>(entries, PaginationMetadata.Create(page, pageSize, count)));
    }

    private static decimal? ReadEscrow(string? values)
    {
        if (string.IsNullOrEmpty(values)) return null;
        using var document = JsonDocument.Parse(values);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Name.Equals("OrderEscrowRemaining", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetDecimal(out var amount))
            {
                return amount;
            }
        }
        return null;
    }

    private static DateOnly StartOfPeriod(DateTime date, string bucket) => bucket switch
    {
        "day" => DateOnly.FromDateTime(date),
        "month" => new(date.Year, date.Month, 1),
        "quarter" => new(date.Year, (date.Month - 1) / 3 * 3 + 1, 1),
        _ => new(date.Year, 1, 1)
    };

    private static DateOnly NextPeriod(DateOnly date, string bucket) => bucket switch
    {
        "day" => date.AddDays(1),
        "month" => date.AddMonths(1),
        "quarter" => date.AddMonths(3),
        _ => date.AddYears(1)
    };

    private static BusinessRuleValidationException InvalidRange() =>
        new("VAL_INVALID_ARGUMENT", "Select a valid date range with at most 400 periods.", 400);
}
