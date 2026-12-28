using System.Data;
using Application.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence.Interceptors;
using Modules.System.Identity.Web.Endpoints;

namespace Modules.System.Identity.Web.Util;

/// <summary>
/// FR-17C-2A. Creates server-priced pending orders and supports a
/// System-superadmin's explicit external-receipt attestation.
/// Supports zero-total coupon activation; no gateway callback or direct RBAC grants.
/// </summary>
public sealed class TenantPlanCheckoutService(
    IdentityDbContext db,
    IReadOnlyCollection<ResourceContract>? resources = null,
    IReadOnlyCollection<CapabilityContract>? capabilities = null)
{
    private readonly IReadOnlyCollection<ResourceContract> resources =
        resources ?? ModuleResourceContracts.Current();
    private readonly IReadOnlyCollection<CapabilityContract> capabilities =
        capabilities ?? [];

    public sealed record CreateOrder(Guid PlanVersionId, string BillingCycle, string IdempotencyKey, string? CouponCode = null)
    {
        public override string ToString() => "CreateOrder { CouponCode = [REDACTED] }";
    }
    public sealed record OrderView(Guid Id, Guid TenantId, Guid PlanVersionId,
        string Status, string BillingCycle, string Currency,
        decimal GrossAmount, decimal DiscountAmount, decimal NetAmount,
        DateTime QuotedAtUtc, DateTime? SettledAtUtc,
        string? SettlementKind, string? SettlementReference);
    // History is a read projection: no receipt reference, coupon/prepaid code
    // or other settlement credential is exposed by this contract.
    public sealed record OrderHistoryView(Guid Id, Guid TenantId, Guid PlanVersionId,
        string PlanTitle, string Status, string BillingCycle, string Currency,
        decimal GrossAmount, decimal DiscountAmount, decimal NetAmount,
        DateTime QuotedAtUtc, DateTime? SettledAtUtc, string? SettlementKind);
    public sealed record OrderResult(bool Ok, string Code, OrderView? Order = null,
        Guid? SubscriptionId = null);
    public sealed record ManualAttestation(string ReceiptReference, bool PaymentVerified)
    {
        public override string ToString() => $"ManualAttestation {{ ReceiptReference = [REDACTED], PaymentVerified = {PaymentVerified} }}";
    }

    private static OrderView View(TenantPlanOrder x) => new(
        x.Id, x.TenantId, x.PlanVersionId, x.Status,
        x.BillingCycle, x.Currency, x.GrossAmount, x.DiscountAmount,
        x.NetAmount, x.QuotedAtUtc, x.SettledAtUtc,
        x.SettlementKind, x.SettlementReference);

    /// <summary>
    /// The caller must have been checked as a live Tenant Owner at HTTP
    /// boundary. The Tenant identifier comes from session, not request.
    /// </summary>
    public async Task<OrderResult> CreatePendingAsync(
        Guid tenantId, CreateOrder request, DateTime nowUtc, CancellationToken ct)
    {
        try
        {
            return await CreatePendingCoreAsync(tenantId, request, nowUtc, ct);
        }
        catch (Exception ex) when (IsCheckoutConflict(ex))
        {
            // EF Core's non-retrying provider strategy can wrap a deadlock
            // in InvalidOperationException. Only known concurrency failures
            // are eligible for a reconciled retry; other failures propagate.
            db.ChangeTracker.Clear();
            return new(false, "order_concurrent_retry");
        }
    }

    private static bool IsCheckoutConflict(Exception error) => error switch
    {
        Microsoft.Data.SqlClient.SqlException sql => sql.Number is 1205 or 3960 or 2601 or 2627,
        Npgsql.PostgresException pg => pg.SqlState is "40001" or "40P01" or "23505",
        DbUpdateException { InnerException: { } inner } => IsCheckoutConflict(inner),
        InvalidOperationException { InnerException: { } inner } => IsCheckoutConflict(inner),
        _ => false
    };

    /// <summary>
    /// Cancel only an unpaid order in the live local Owner's own tenant.
    /// No refund, subscription mutation, or coupon/code redemption is allowed.
    /// Settlement and cancellation serialize on the same persisted order.
    /// </summary>
    public async Task<OrderResult> CancelPendingAsync(
        ITenantContext actor, Guid orderId, DateTime nowUtc, CancellationToken ct)
    {
        if (orderId == Guid.Empty || nowUtc.Kind != DateTimeKind.Utc)
            return new(false, "invalid_request");
        if (!db.Database.IsSqlServer() && !db.Database.IsNpgsql())
            return new(false, "unsupported_provider");

        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                if (!await TenantWorkspace.CanCancelOrderAsync(actor, db, ct) ||
                    actor.ActiveTenantId is not Guid tenantId || actor.UserId is not Guid userId)
                    return new OrderResult(false, "order_cancel_forbidden");

                var order = await db.TenantPlanOrders.SingleOrDefaultAsync(
                    x => x.TenantId == tenantId && x.Id == orderId, ct);
                if (order is null) return new OrderResult(false, "order_not_found");
                if (order.Status is not ("Pending" or "Cancelled") || order.NetAmount <= 0 ||
                    order.SettledAtUtc.HasValue || order.SettlementKind is not null ||
                    order.SettlementReference is not null || order.QuotedAtUtc > nowUtc ||
                    await db.TenantSubscriptions.AsNoTracking().AnyAsync(x =>
                        x.TenantId == tenantId && x.SourceOrderId == order.Id, ct) ||
                    await db.CatalogCouponRedemptions.AsNoTracking().AnyAsync(x =>
                        x.TenantId == tenantId && x.OrderId == order.Id, ct) ||
                    await db.CatalogPaymentCodes.AsNoTracking().AnyAsync(x => x.RedeemedOrderId == order.Id, ct))
                    return new OrderResult(false, "order_not_cancellable");

                if (order.Status == "Cancelled")
                    return new OrderResult(true, "already_cancelled", View(order));

                order.Status = "Cancelled";
                order.LastModifiedBy = userId;
                order.LastModifiedAt = nowUtc;
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return new OrderResult(true, "order_cancelled", View(order));
            });
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException || IsCheckoutConflict(ex))
        {
            db.ChangeTracker.Clear();
            return new(false, "order_concurrent_retry");
        }
    }

    private async Task<OrderResult> CreatePendingCoreAsync(
        Guid tenantId, CreateOrder request, DateTime nowUtc, CancellationToken ct)
    {
        if (tenantId == Guid.Empty || request is null ||
            request.PlanVersionId == Guid.Empty ||
            (request.CouponCode is not null &&
             (request.CouponCode.Trim().Length != 24 ||
              request.CouponCode.Any(c => !Uri.IsHexDigit(c)))) ||
            request.BillingCycle is not ("monthly" or "yearly") ||
            string.IsNullOrWhiteSpace(request.IdempotencyKey) ||
            request.IdempotencyKey.Length is > 100 or < 16 ||
            request.IdempotencyKey.Any(x => !char.IsAsciiLetterOrDigit(x) &&
                                             x is not ('-' or '_')))
            return new(false, "invalid_request");
        // Ordinary pending orders and zero-total coupon activation use the
        // same serializable transaction on both supported providers.
        if (!db.Database.IsSqlServer() && !db.Database.IsNpgsql())
            return new(false, "sql_server_required");

        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            // A provider retry must not replay tracked writes from an aborted transaction.
            db.ChangeTracker.Clear();
            await using var transaction =
                await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (!await db.Tenants.AsNoTracking()
                .AnyAsync(x => x.Id == tenantId && x.IsActive, ct))
                return new OrderResult(false, "tenant_inactive");

            var existing = await db.TenantPlanOrders
                .SingleOrDefaultAsync(x => x.TenantId == tenantId &&
                    x.IdempotencyKey == request.IdempotencyKey, ct);
            if (existing is not null)
            {
                if (existing.PlanVersionId != request.PlanVersionId ||
                    existing.BillingCycle != request.BillingCycle ||
                    !await MatchesCouponAsync(existing.CouponId, request.CouponCode, ct))
                    return new OrderResult(false, "idempotency_conflict");
                return new OrderResult(true, "existing_order", View(existing));
            }
            // A lost HTTP response or a refreshed browser must not create
            // duplicate unpaid quotes for the same Tenant.
            var pending = await db.TenantPlanOrders.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.Status == "Pending")
                .OrderByDescending(x => x.QuotedAtUtc).FirstOrDefaultAsync(ct);
            if (pending is not null)
                return pending.PlanVersionId == request.PlanVersionId &&
                       pending.BillingCycle == request.BillingCycle &&
                       await MatchesCouponAsync(pending.CouponId, request.CouponCode, ct)
                    ? new OrderResult(true, "existing_pending", View(pending))
                    : new OrderResult(false, "pending_order_exists");

            var previous = await db.TenantSubscriptions.SingleOrDefaultAsync(x =>
                x.TenantId == tenantId && x.Status == "Active", ct);
            if (previous is not null && previous.EndsAtUtc > nowUtc)
                return new OrderResult(false, "active_subscription_exists");

            ResolvedCatalogPlan plan;
            try
            {
                plan = await new PublishedPlanCatalogReader(db).ReadAsync(
                    request.PlanVersionId, resources, capabilities, nowUtc, ct);
            }
            catch (InvalidOperationException)
            {
                return new OrderResult(false, "plan_not_saleable");
            }

            // No code-owned business implementation => no checkout.
            if (plan.ModuleCodes.Count == 0)
                return new OrderResult(false, "no_commercial_modules");

            var price = plan.Prices.SingleOrDefault(x =>
                x.BillingCycle == request.BillingCycle && x.Currency == "IRR");
            if (price is null || price.Amount < 0)
                return new OrderResult(false, "offer_unavailable");

            // A zero-price offer is not a verified 100% discount coupon.
            if (price.Amount == 0)
                return new OrderResult(false, "zero_total_requires_coupon_checkout");

            CatalogDiscountCoupon? coupon = null;
            var discount = 0m;
            if (request.CouponCode is not null)
            {
                var result = await CatalogCouponRules.CheckAsync(db,
                    request.CouponCode, tenantId, request.PlanVersionId,
                    price.Amount, nowUtc, forSettlement: true, ct);
                if (result.Coupon is null)
                    return new OrderResult(false, result.Error);
                coupon = result.Coupon;
                discount = CatalogCouponRules.Discount(coupon, price.Amount);
            }
            var net = price.Amount - discount;
            var zeroTotal = net == 0m;
            var order = new TenantPlanOrder
            {
                TenantId = tenantId, PlanVersionId = request.PlanVersionId,
                CouponId = coupon?.Id,
                Status = zeroTotal ? "Settled" : "Pending",
                BillingCycle = request.BillingCycle, Currency = "IRR",
                GrossAmount = price.Amount, DiscountAmount = discount,
                NetAmount = net, QuotedAtUtc = nowUtc,
                IdempotencyKey = request.IdempotencyKey,
                SettledAtUtc = zeroTotal ? nowUtc : null,
                SettlementKind = zeroTotal ? "ZeroTotalCoupon" : null
            };
            TenantSubscription? activated = null;
            if (zeroTotal)
            {
                // Retire the ended period before the new Active insert, within
                // the same transaction (the filtered unique index permits one).
                await RetireEndedPeriodAsync(previous, nowUtc, ct);
                // The receipt refers to the server-created order itself, not
                // a customer-provided payment / external bank transaction.
                order.SettlementReference = "coupon:" + order.Id.ToString("N");
                db.CatalogCouponRedemptions.Add(new CatalogCouponRedemption
                {
                    CouponId = coupon!.Id, TenantId = tenantId, OrderId = order.Id,
                    DiscountAmount = discount, RedeemedAtUtc = nowUtc
                });
                activated = new TenantSubscription
                {
                    TenantId = tenantId, PlanVersionId = request.PlanVersionId,
                    SourceOrderId = order.Id, Status = "Active",
                    StartsAtUtc = nowUtc,
                    EndsAtUtc = request.BillingCycle == "yearly"
                        ? nowUtc.AddYears(1) : nowUtc.AddMonths(1),
                    ActivatedAtUtc = nowUtc
                };
                db.TenantSubscriptions.Add(activated);
            }
            db.TenantPlanOrders.Add(order);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new OrderResult(true,
                zeroTotal ? "zero_total_settled_and_activated" : "created_pending",
                View(order), activated?.Id);
        });
    }

    // Caller holds a serializable transaction and has validated the quote.
    // Save the old row first; if settlement fails, the whole transaction rolls back.
    private async Task RetireEndedPeriodAsync(TenantSubscription? previous,
        DateTime nowUtc, CancellationToken ct, Guid? actorId = null)
    {
        if (previous is null) return;
        if (previous.Status != "Active" || previous.EndsAtUtc > nowUtc)
            throw new InvalidOperationException("Only an ended active subscription can be retired.");
        previous.Status = "Expired";
        if (actorId.HasValue)
        {
            previous.LastModifiedBy = actorId;
            previous.LastModifiedAt = nowUtc;
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task<bool> MatchesCouponAsync(
        Guid? existingCouponId, string? suppliedCode, CancellationToken ct)
    {
        if (existingCouponId is null) return suppliedCode is null;
        if (suppliedCode is null) return false;
        var hash = CatalogCouponRules.Fingerprint(suppliedCode);
        return await db.CatalogDiscountCoupons.AsNoTracking()
            .AnyAsync(x => x.Id == existingCouponId && x.CodeHash == hash, ct);
    }

    public async Task<IReadOnlyList<OrderView>> ListForTenantAsync(
        Guid tenantId, CancellationToken ct)
    {
        var rows = await db.TenantPlanOrders.AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .OrderByDescending(x => x.Status == "Pending")
            .ThenByDescending(x => x.QuotedAtUtc).ThenByDescending(x => x.Id).Take(50).ToArrayAsync(ct);
        return rows.Select(View).ToArray();
    }

    public static bool ValidHistoryPage(int pageNumber, int pageSize) =>
        pageSize is >= 1 and <= 50 && pageNumber >= 1 && pageNumber <= int.MaxValue / pageSize;

    public async Task<PagedList<OrderHistoryView>> ListHistoryAsync(Guid tenantId,
        int pageNumber, int pageSize, CancellationToken ct)
    {
        if (tenantId == Guid.Empty || !ValidHistoryPage(pageNumber, pageSize))
            throw new ArgumentOutOfRangeException(nameof(pageNumber));

        // Explicit Tenant predicate plus the ordinary scoped filter; no
        // cross-tenant read override. Count and page are read-only and may
        // reflect concurrent new orders; a subsequent refresh reconciles.
        var orders = db.TenantPlanOrders.AsNoTracking().Where(x => x.TenantId == tenantId);
        var count = await orders.CountAsync(ct);
        var page = await (from order in orders
                          join version in db.CatalogPlanVersions.AsNoTracking()
                            on order.PlanVersionId equals version.Id
                          orderby order.QuotedAtUtc descending, order.Id descending
                          select new OrderHistoryView(order.Id, order.TenantId, order.PlanVersionId,
                              version.DisplayTitle, order.Status, order.BillingCycle, order.Currency,
                              order.GrossAmount, order.DiscountAmount, order.NetAmount,
                              order.QuotedAtUtc, order.SettledAtUtc, order.SettlementKind))
            .Skip((pageNumber - 1) * pageSize).Take(pageSize).ToArrayAsync(ct);
        return new PagedList<OrderHistoryView>(page, count, pageNumber, pageSize);
    }

    public async Task<IReadOnlyList<OrderView>> ListForSystemAsync(
        string status, CancellationToken ct)
    {
        if (status is not ("Pending" or "Settled" or "Cancelled"))
            return [];
        var rows = await db.TenantPlanOrders.IgnoreQueryFilters(["tenant"])
            .AsNoTracking().Where(x => x.Status == status)
            .OrderByDescending(x => x.QuotedAtUtc).Take(100).ToArrayAsync(ct);
        return rows.Select(View).ToArray();
    }

    /// <summary>
    /// SYSTEM ADMIN operation, AFTER independent out-of-band receipt review.
    /// This is an explicit attestation, not automatic confirmation from a
    /// payment provider. Always quote a positive IRR amount first.
    /// </summary>
    public async Task<OrderResult> AttestExternalSettlementAsync(
        Guid orderId, Guid verifiedBySystemUserId,
        ManualAttestation request, DateTime nowUtc, CancellationToken ct,
        ITenantContext? actor = null, TrustedTenantWriteScope? writes = null)
    {
        if (actor is null || writes is null || !actor.IsSystemContext ||
            !actor.IsSuperAdmin || actor.UserId != verifiedBySystemUserId)
            return new(false, "settlement_scope_required");
        try
        {
            return await SettleCoreAsync(orderId, verifiedBySystemUserId, request, nowUtc, ct, actor, writes);
        }
        catch (Exception ex) when (IsCheckoutConflict(ex))
        {
            db.ChangeTracker.Clear();
            return new(false, "settlement_concurrent_retry");
        }
    }

    /// <summary>
    /// Redeem prepaid value against the exact positive net amount of an existing
    /// order. The order and code are locked/revalidated within one transaction.
    /// No client-provided tenant, amount, settlement reference or paid flag.
    /// </summary>
    public async Task<OrderResult> RedeemPaymentCodeAsync(
        ITenantContext actor, TrustedTenantWriteScope writes, Guid orderId, string? paymentCode,
        DateTime nowUtc, CancellationToken ct)
    {
        if (orderId == Guid.Empty || nowUtc.Kind != DateTimeKind.Utc ||
            !SystemPaymentCodeCatalogService.TryFingerprint(paymentCode, out var hash))
            return new(false, "invalid_payment_code");
        if (!db.Database.IsSqlServer() && !db.Database.IsNpgsql())
            return new(false, "unsupported_provider");

        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                // Only the live, local, writable Tenant Owner with order authority.
                if (!await TenantWorkspace.CanCreateOrderAsync(actor, db, ct) ||
                    actor.ActiveTenantId is not Guid tenantId || actor.UserId is not Guid userId)
                    return new OrderResult(false, "payment_code_forbidden");

                var order = await db.TenantPlanOrders.SingleOrDefaultAsync(
                    x => x.TenantId == tenantId && x.Id == orderId, ct);
                if (order is null) return new OrderResult(false, "order_not_found");

                if (db.Database.IsNpgsql())
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT 1 FROM \"CatalogPaymentCodes\" WHERE \"CodeHash\" = {hash} FOR UPDATE", ct);
                var code = db.Database.IsSqlServer()
                    ? await db.CatalogPaymentCodes.FromSqlInterpolated(
                        $"SELECT * FROM dbo.CatalogPaymentCodes WITH (UPDLOCK,HOLDLOCK) WHERE CodeHash = {hash}")
                        .SingleOrDefaultAsync(ct)
                    : await db.CatalogPaymentCodes.SingleOrDefaultAsync(x => x.CodeHash == hash, ct);
                if (code is null) return new OrderResult(false, "payment_code_invalid_or_unavailable");
                var reference = "payment-code:" + code.Id.ToString("N");

                if (order.Status == "Settled")
                {
                    var existing = await db.TenantSubscriptions.AsNoTracking().SingleOrDefaultAsync(
                        x => x.TenantId == tenantId && x.SourceOrderId == order.Id, ct);
                    return order.SettlementKind == "PaymentCode" && order.SettlementReference == reference &&
                           code.RedeemedOrderId == order.Id && code.RedeemedAtUtc.HasValue && existing is not null
                        ? new OrderResult(true, "already_settled", View(order), existing.Id)
                        : new OrderResult(false, "already_settled_conflict");
                }
                if (order.Status != "Pending" || order.NetAmount <= 0m || order.Currency != "IRR" ||
                    order.QuotedAtUtc > nowUtc || order.GrossAmount != order.NetAmount + order.DiscountAmount ||
                    (order.CouponId is null && order.DiscountAmount != 0m))
                    return new OrderResult(false, "order_not_payable");
                if (!code.IsActive || code.RedeemedOrderId.HasValue || code.RedeemedAtUtc.HasValue ||
                    nowUtc < code.StartsAtUtc || nowUtc >= code.EndsAtUtc || code.Currency != order.Currency)
                    return new OrderResult(false, "payment_code_invalid_or_unavailable");
                if (code.Amount != order.NetAmount)
                    return new OrderResult(false, "payment_code_amount_mismatch");
                var previous = await db.TenantSubscriptions.SingleOrDefaultAsync(
                    x => x.TenantId == tenantId && x.Status == "Active", ct);
                if (previous is not null && previous.EndsAtUtc > nowUtc)
                    return new OrderResult(false, "active_subscription_exists");

                try
                {
                    var plan = await new PublishedPlanCatalogReader(db).ReadAsync(
                        order.PlanVersionId, resources, capabilities, nowUtc, ct);
                    if (plan.ModuleCodes.Count == 0 || !plan.Prices.Any(x =>
                        x.BillingCycle == order.BillingCycle && x.Currency == order.Currency && x.Amount == order.GrossAmount))
                        return new OrderResult(false, "plan_offer_unavailable");
                }
                catch (InvalidOperationException)
                {
                    return new OrderResult(false, "plan_not_saleable");
                }

                CatalogCouponRedemption? redemption = null;
                if (order.CouponId is Guid couponId)
                {
                    var check = await CatalogCouponRules.CheckAsync(db, couponId.ToString("D"),
                        tenantId, order.PlanVersionId, order.GrossAmount, nowUtc, forSettlement: true, ct, isId: true);
                    if (check.Coupon is null) return new OrderResult(false, check.Error);
                    if (CatalogCouponRules.Discount(check.Coupon, order.GrossAmount) != order.DiscountAmount)
                        return new OrderResult(false, "coupon_quote_changed");
                    redemption = new CatalogCouponRedemption
                    {
                        TenantId = tenantId, CouponId = couponId, OrderId = order.Id,
                        DiscountAmount = order.DiscountAmount, RedeemedAtUtc = nowUtc
                    };
                }

                using var intent = writes.BeginPaymentCodeRedemption(actor, order, code, reference, previous, nowUtc);
                await RetireEndedPeriodAsync(previous, nowUtc, ct, userId);
                if (redemption is not null) db.CatalogCouponRedemptions.Add(redemption);
                code.RedeemedOrderId = order.Id;
                code.RedeemedAtUtc = nowUtc;
                order.Status = "Settled";
                order.SettledAtUtc = nowUtc;
                order.SettlementKind = "PaymentCode";
                order.SettlementReference = reference;
                order.LastModifiedBy = userId;
                order.LastModifiedAt = nowUtc;
                var subscription = new TenantSubscription
                {
                    TenantId = tenantId, PlanVersionId = order.PlanVersionId, SourceOrderId = order.Id,
                    Status = "Active", StartsAtUtc = nowUtc, ActivatedAtUtc = nowUtc,
                    EndsAtUtc = order.BillingCycle == "yearly" ? nowUtc.AddYears(1) : nowUtc.AddMonths(1)
                };
                db.TenantSubscriptions.Add(subscription);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return new OrderResult(true, "payment_code_settled_and_activated", View(order), subscription.Id);
            });
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException || IsCheckoutConflict(ex))
        {
            db.ChangeTracker.Clear();
            return new(false, "payment_code_concurrent_retry");
        }
    }

    private async Task<OrderResult> SettleCoreAsync(
        Guid orderId, Guid verifiedBySystemUserId, ManualAttestation request,
        DateTime nowUtc, CancellationToken ct, ITenantContext actor, TrustedTenantWriteScope writes)
    {
        if (orderId == Guid.Empty || verifiedBySystemUserId == Guid.Empty ||
            request is null || !request.PaymentVerified ||
            string.IsNullOrWhiteSpace(request.ReceiptReference) ||
            request.ReceiptReference.Trim().Length is < 6 or > 160 ||
            request.ReceiptReference.Any(char.IsControl))
            return new(false, "invalid_receipt_attestation");
        if (!db.Database.IsSqlServer() && !db.Database.IsNpgsql()) return new(false, "sql_server_required");

        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction =
                await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            // Revalidate live permission inside the settlement transaction.
            if (!await PlanCatalog.CanPerformBillingAsync(actor, db, "PLAN-CATALOG.SETTLE", ct))
                return new OrderResult(false, "settlement_forbidden");
            var order = await db.TenantPlanOrders.IgnoreQueryFilters(["tenant"])
                .SingleOrDefaultAsync(x => x.Id == orderId, ct);
            if (order is null) return new OrderResult(false, "order_not_found");
            var reference = request.ReceiptReference.Trim();

            if (order.Status == "Settled")
            {
                var existing = await db.TenantSubscriptions.IgnoreQueryFilters(["tenant"])
                    .AsNoTracking().SingleOrDefaultAsync(x => x.SourceOrderId == order.Id, ct);
                return order.SettlementKind == "ExternalManual" &&
                       order.SettlementReference == reference && existing is not null
                    ? new OrderResult(true, "already_settled", View(order), existing.Id)
                    : new OrderResult(false, "already_settled_conflict");
            }
            if (order.Status != "Pending" || order.NetAmount <= 0 ||
                order.Currency != "IRR" || order.QuotedAtUtc > nowUtc ||
                order.GrossAmount != order.NetAmount + order.DiscountAmount ||
                (order.CouponId is null && order.DiscountAmount != 0))
                return new OrderResult(false, "order_not_payable");

            if (!await db.Tenants.IgnoreQueryFilters(["tenant"]).AsNoTracking()
                .AnyAsync(x => x.Id == order.TenantId && x.IsActive, ct))
                return new OrderResult(false, "tenant_inactive");

            var previous = await db.TenantSubscriptions.IgnoreQueryFilters(["tenant"])
                .SingleOrDefaultAsync(x => x.TenantId == order.TenantId && x.Status == "Active", ct);
            if (previous is not null && previous.EndsAtUtc > nowUtc)
                return new OrderResult(false, "active_subscription_exists");

            if (await db.TenantPlanOrders.IgnoreQueryFilters(["tenant"])
                .AsNoTracking().AnyAsync(x =>
                    x.Id != order.Id && x.Status == "Settled" &&
                    x.SettlementKind == "ExternalManual" &&
                    x.SettlementReference == reference, ct))
                return new OrderResult(false, "receipt_reference_already_used");

            try
            {
                var plan = await new PublishedPlanCatalogReader(db).ReadAsync(
                    order.PlanVersionId, resources, capabilities, nowUtc, ct);
                if (plan.ModuleCodes.Count == 0 ||
                    !plan.Prices.Any(x => x.BillingCycle == order.BillingCycle &&
                        x.Currency == order.Currency && x.Amount == order.GrossAmount))
                    return new OrderResult(false, "plan_offer_unavailable");
            }
            catch (InvalidOperationException)
            {
                return new OrderResult(false, "plan_not_saleable");
            }

            CatalogCouponRedemption? redemption = null;
            if (order.CouponId is Guid couponId)
            {
                var check = await CatalogCouponRules.CheckAsync(db,
                    couponId.ToString("D"), order.TenantId, order.PlanVersionId,
                    order.GrossAmount, nowUtc, forSettlement: true, ct, isId: true);
                if (check.Coupon is null)
                    return new OrderResult(false, check.Error);
                if (CatalogCouponRules.Discount(check.Coupon, order.GrossAmount)
                    != order.DiscountAmount)
                    return new OrderResult(false, "coupon_quote_changed");
                redemption = new CatalogCouponRedemption
                {
                    TenantId = order.TenantId, CouponId = couponId,
                    OrderId = order.Id, DiscountAmount = order.DiscountAmount,
                    RedeemedAtUtc = nowUtc
                };
            }

            using var settlementScope = writes.BeginSettlementWrite(actor, verifiedBySystemUserId, order, reference, previous, nowUtc);
            await RetireEndedPeriodAsync(previous, nowUtc, ct, verifiedBySystemUserId);
            if (redemption is not null) db.CatalogCouponRedemptions.Add(redemption);
            var end = order.BillingCycle == "yearly"
                ? nowUtc.AddYears(1)
                : nowUtc.AddMonths(1);
            order.Status = "Settled";
            order.SettledAtUtc = nowUtc;
            order.SettlementKind = "ExternalManual";
            order.SettlementReference = reference;
            order.LastModifiedBy = verifiedBySystemUserId;
            order.LastModifiedAt = nowUtc;
            var subscription = new TenantSubscription
            {
                TenantId = order.TenantId, PlanVersionId = order.PlanVersionId,
                SourceOrderId = order.Id, Status = "Active",
                StartsAtUtc = nowUtc, EndsAtUtc = end,
                ActivatedAtUtc = nowUtc
            };
            db.TenantSubscriptions.Add(subscription);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new OrderResult(true, "settled_and_activated",
                View(order), subscription.Id);
        });
    }
}
