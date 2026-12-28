using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence.Interceptors;
using Modules.System.Identity.Web.Endpoints;

namespace Modules.System.Identity.Web.Util;

/// <summary>
/// Prepaid fixed IRR value. Not a coupon or a balance.
/// Only live authorized system administrators can issue or disable codes.
/// </summary>
public sealed class SystemPaymentCodeCatalogService(IdentityDbContext db, ITenantContext actor, TrustedTenantWriteScope writes)
{
    public sealed record IssuePaymentCode(string Title, decimal Amount, DateTime StartsAtUtc, DateTime EndsAtUtc);
    public sealed record PaymentCodeView(Guid Id, string Title, decimal Amount, string Currency,
        DateTime StartsAtUtc, DateTime EndsAtUtc, bool IsActive, Guid? RedeemedOrderId, DateTime? RedeemedAtUtc);
    public sealed record IssueResult(bool Ok, string Code, PaymentCodeView? PaymentCode = null, string? SecretCode = null)
    {
        public override string ToString() => $"IssueResult {{ Ok = {Ok}, Code = {Code}, SecretCode = [REDACTED] }}";
    }
    public sealed record ListResult(bool Ok, IReadOnlyList<PaymentCodeView> Items);
    public sealed record DisableResult(bool Ok, string Code);

    // Independent namespace and 128 bits of entropy. Coupon codes are not accepted.
    public static bool TryFingerprint(string? code, out string hash)
    {
        hash = "";
        var normalized = code?.Trim().ToUpperInvariant();
        if (normalized is null || normalized.Length != 36 ||
            !normalized.StartsWith("PAY-", StringComparison.Ordinal) ||
            normalized.Skip(4).Any(c => !Uri.IsHexDigit(c)))
            return false;
        hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("Foundation.PaymentCode.v1:" + normalized)));
        return true;
    }

    private static PaymentCodeView View(CatalogPaymentCode x) => new(x.Id, x.Title, x.Amount,
        x.Currency, x.StartsAtUtc, x.EndsAtUtc, x.IsActive, x.RedeemedOrderId, x.RedeemedAtUtc);

    private Task<bool> IsAuthorizedAsync(CancellationToken ct) =>
        PlanCatalog.CanPerformBillingAsync(actor, db, "PLAN-CATALOG.SETTLE", ct);

    public async Task<ListResult> ListAsync(CancellationToken ct)
    {
        if (!await IsAuthorizedAsync(ct)) return new(false, []);
        var rows = await db.CatalogPaymentCodes.AsNoTracking().OrderByDescending(x => x.CreatedAt)
            .Take(200).ToArrayAsync(ct);
        return new(true, rows.Select(View).ToArray());
    }

    public async Task<IssueResult> IssueAsync(IssuePaymentCode request, DateTime nowUtc, CancellationToken ct)
    {
        if (!await IsAuthorizedAsync(ct)) return new(false, "payment_code_forbidden");
        if ((!db.Database.IsSqlServer() && !db.Database.IsNpgsql()) ||
            request is null || string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 120 ||
            request.Amount <= 0m || request.Amount > 99_999_999_999_999_999m ||
            decimal.Truncate(request.Amount) != request.Amount ||
            nowUtc.Kind != DateTimeKind.Utc ||
            request.StartsAtUtc.Kind != DateTimeKind.Utc || request.EndsAtUtc.Kind != DateTimeKind.Utc ||
            request.StartsAtUtc >= request.EndsAtUtc || request.EndsAtUtc <= nowUtc)
            return new(false, "invalid_payment_code_fields");

        var secret = "PAY-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        _ = TryFingerprint(secret, out var hash);
        var row = new CatalogPaymentCode
        {
            Title = request.Title.Trim(), CodeHash = hash, Amount = request.Amount, Currency = "IRR",
            StartsAtUtc = request.StartsAtUtc, EndsAtUtc = request.EndsAtUtc, IsActive = true
        };
        using var intent = writes.BeginPaymentCodeAdministration(actor, row.Id, disable: false);
        db.CatalogPaymentCodes.Add(row);
        await db.SaveChangesAsync(ct);
        return new(true, "payment_code_issued", View(row), secret);
    }

    public async Task<DisableResult> DisableAsync(Guid id, CancellationToken ct)
    {
        if (!await IsAuthorizedAsync(ct)) return new(false, "payment_code_forbidden");
        var row = await db.CatalogPaymentCodes.SingleOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return new(false, "payment_code_not_found");
        if (row.RedeemedOrderId.HasValue) return new(false, "payment_code_already_redeemed");
        if (!row.IsActive) return new(true, "payment_code_already_disabled");
        using var intent = writes.BeginPaymentCodeAdministration(actor, row.Id, disable: true);
        row.IsActive = false;
        try
        {
            await db.SaveChangesAsync(ct);
            return new(true, "payment_code_disabled");
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return new(false, "payment_code_changed_retry");
        }
    }
}
