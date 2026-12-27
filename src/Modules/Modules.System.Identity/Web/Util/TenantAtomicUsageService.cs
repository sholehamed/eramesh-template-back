using Infrastructure.Shared.Observability;
using System.Data;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Infrastructure.Persistence.Contexts;
using Modules.System.Identity.Infrastructure.Persistence;
using static Modules.System.Identity.Infrastructure.Persistence.TenantUsageCommands;

namespace Modules.System.Identity.Web.Util;

/// <summary>
/// Result of SQL-backed usage decisions. A successful meter write is still
/// UNCOMMITTED until the caller commits its authoritative business transaction.
/// </summary>
public sealed record TenantUsageResult(bool Ok, string Code,
    long? Consumed = null, long? Remaining = null);

/// <summary>
/// FR-17D-2: atomic, tenant-scoped PeriodQuota consumption and CountLimit
/// guards using transaction-owned database locks.
/// IMPORTANT: this is infrastructure, NOT a user authorization/entitlement
/// endpoint. Callers MUST validate active paid entitlement and delegated
/// permission before calling, and mutate business data in the SAME serializable
/// DbContext transaction. No HTTP request may supply tenant or usage values.
/// </summary>
public sealed class TenantAtomicUsageService(
    IdentityDbContext db, ITenantContext tenantContext)
{
    private readonly TenantUsageCommands storage = new(db);

    private TenantUsageResult? ValidateTransaction(out Guid tenantId, out Guid actor)
    {
        tenantId = Guid.Empty;
        actor = Guid.Empty;
        if (tenantContext.IsSystemContext ||
            tenantContext.ActiveTenantId is not Guid current ||
            current == Guid.Empty ||
            !tenantContext.WritableTenantIds.Contains(current) ||
            !tenantContext.ReadableTenantIds.Contains(current) ||
            tenantContext.UserId is not Guid user || user == Guid.Empty)
            return new(false, "current_writable_tenant_required");

        tenantId = current;
        actor = user;
        if (!storage.HasSerializableTransaction)
            return new(false, "serializable_sql_transaction_required");
        return null;
    }

    private static bool ValidBinding(
        ResourceOperationContract operation, CapabilityContract definition,
        CapabilityKind expected)
    {
        return operation.RequiredCapabilities is { Count: > 0 } &&
               definition.Kind == expected &&
               definition.ValueKind == CapabilityValueKind.Integer &&
               !string.IsNullOrWhiteSpace(definition.Code) &&
               definition.Code.Length <= 150 &&
               operation.RequiredCapabilities.Contains(
                   definition.Code, StringComparer.OrdinalIgnoreCase) &&
               string.Equals(operation.ModuleCode, definition.ModuleCode,
                   StringComparison.OrdinalIgnoreCase) &&
               (definition.ResourceCode is null ||
                string.Equals(operation.ResourceCode, definition.ResourceCode,
                    StringComparison.OrdinalIgnoreCase));
    }

    private static bool ValidAllowance(ResolvedCatalogCapability allowance,
        string code)
    {
        return string.Equals(allowance.Code, code, StringComparison.OrdinalIgnoreCase) &&
               allowance.BooleanValue is null &&
               (allowance.Modes?.Count ?? 0) == 0 &&
               (allowance.IsUnlimited ? allowance.IntegerValue is null :
                   allowance.IntegerValue is >= 0);
    }

    private async Task<bool> TenantIsActiveAsync(Guid tenantId, CancellationToken ct)
        => await db.Tenants.AsNoTracking()
            .AnyAsync(x => x.Id == tenantId && x.IsActive, ct);

    /// <summary>
    /// Only a code-owned domain adapter may call this with an authoritative
    /// active-row COUNT callback. This obtains a transaction-owned lock before
    /// reading, and the caller MUST write the domain change before committing
    /// that SAME transaction. All competing writers must use this same key.
    /// </summary>
    public async Task<TenantUsageResult> CheckCountWithinTransactionAsync(
        ResourceOperationContract operation, CapabilityContract definition,
        ResolvedCatalogCapability allowance, long delta,
        Func<CancellationToken, Task<long>> readAuthoritativeCount,
        CancellationToken ct = default)
    {
        var invalid = ValidateTransaction(out var tenantId, out _);
        if (invalid is not null) return invalid;
        if (!ValidBinding(operation, definition, CapabilityKind.CountLimit) ||
            !ValidAllowance(allowance, definition.Code) ||
            readAuthoritativeCount is null)
            return new(false, "invalid_count_contract");
        if (!await TenantIsActiveAsync(tenantId, ct))
            return new(false, "tenant_inactive");
        if (!await storage.LockAsync(tenantId, definition.Code, null, ct))
            return new(false, "count_lock_unavailable");

        // The callback must query authoritative business state through the
        // caller's same DbContext/connection/serializable transaction.
        var current = await readAuthoritativeCount(ct);
        // Meter one bound capability; other required Features/Modes and
        // the effective permission are evaluated by the higher-level gate.
        var scoped = operation with { RequiredCapabilities = [definition.Code] };
        var decision = OperationLimitPolicy.Evaluate(scoped, [definition],
            [allowance], [new(definition.Code, current, delta)]);
        if (!decision.Permitted)
            return new(false, decision.Code, current);
        return new(true, "within_count_limit", current);
    }

    /// <summary>
    /// Consume quota in the caller's active SERIALIZABLE SQL transaction. Do
    /// domain writes before committing that same transaction. SQL rollback
    /// reverses both quota and business mutations automatically.
    /// The period boundaries must come from trusted subscription policy,
    /// NEVER from client input.
    /// </summary>
    public async Task<TenantUsageResult> ConsumeWithinTransactionAsync(
        ResourceOperationContract operation, CapabilityContract definition,
        ResolvedCatalogCapability allowance, DateTime periodStartUtc,
        DateTime periodEndUtc, string operationKey, long units,
        CancellationToken ct = default)
    {
        var invalid = ValidateTransaction(out var tenantId, out var actor);
        if (invalid is not null) return invalid;
        if (!ValidBinding(operation, definition, CapabilityKind.PeriodQuota) ||
            !ValidAllowance(allowance, definition.Code))
            return new(false, "invalid_quota_contract");
        if (units <= 0 || string.IsNullOrWhiteSpace(operationKey) ||
            operationKey.Length is < 8 or > 128 ||
            operationKey.Any(char.IsControl))
            return new(false, "invalid_usage_operation");

        var now = DateTime.UtcNow;
        if (periodStartUtc.Kind != DateTimeKind.Utc ||
            periodEndUtc.Kind != DateTimeKind.Utc ||
            periodStartUtc > now || periodEndUtc <= now ||
            periodEndUtc <= periodStartUtc ||
            !storage.SupportsPeriodPrecision(periodStartUtc) || !storage.SupportsPeriodPrecision(periodEndUtc))
            return new(false, "invalid_current_period");
        if (!await TenantIsActiveAsync(tenantId, ct))
            return new(false, "tenant_inactive");
        if (!await storage.LockAsync(tenantId, definition.Code, periodStartUtc, ct))
            return new(false, "quota_lock_unavailable");

        await using (var replay = storage.Command(TenantUsageCommands.Operation.ReadEvents, tenantId, definition.Code, periodStartUtc, operationKey))
        {
            var consumed = (long?)null;
            var reversed = false;
            await using var reader = await SourceOwnedSqlTrace.ExecuteReaderAsync(replay, ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.GetString(0) == "Consume") consumed = reader.GetInt64(1);
                if (reader.GetString(0) == "Reverse") reversed = true;
            }
            if (consumed.HasValue)
            {
                if (consumed.Value != units)
                    return new(false, "idempotency_conflict");
                return reversed
                    ? new(false, "already_reversed")
                    : new(true, "already_consumed");
            }
            if (reversed) return new(false, "invalid_usage_history");
        }

        long used = 0;
        DateTime? storedEnd = null;
        await using (var balance = storage.Command(TenantUsageCommands.Operation.ReadBalance, tenantId, definition.Code, periodStartUtc))
        {
            await using var reader = await SourceOwnedSqlTrace.ExecuteReaderAsync(balance, ct);
            if (await reader.ReadAsync(ct))
            {
                used = reader.GetInt64(0);
                storedEnd = reader.GetDateTime(1);
            }
        }
        if (storedEnd.HasValue && storedEnd.Value != periodEndUtc)
            return new(false, "period_definition_conflict");

        var scoped = operation with { RequiredCapabilities = [definition.Code] };
        var decision = OperationLimitPolicy.Evaluate(scoped,
            [definition], [allowance],
            [new(definition.Code, used, units)]);
        if (!decision.Permitted)
            return new(false, decision.Code, used,
                allowance.IsUnlimited ? null :
                Math.Max(0, allowance.IntegerValue!.Value - used));

        long next;
        try { next = checked(used + units); }
        catch (OverflowException) { return new(false, "usage_overflow"); }

        if (storedEnd is null)
        {
            await using var create = storage.Command(TenantUsageCommands.Operation.CreateBalance, tenantId, definition.Code, periodStartUtc);
            Add(create, "@end", DbType.DateTime2, periodEndUtc);
            Add(create, "@next", DbType.Int64, next);
            if (await SourceOwnedSqlTrace.ExecuteNonQueryAsync(create, ct) != 1)
                return new(false, "usage_balance_missing");
        }
        else
        {
            await using var update = storage.Command(TenantUsageCommands.Operation.UpdateBalance, tenantId, definition.Code, periodStartUtc);
            Add(update, "@next", DbType.Int64, next);
            if (await SourceOwnedSqlTrace.ExecuteNonQueryAsync(update, ct) != 1)
                return new(false, "usage_balance_missing");
        }
        await using (var write = storage.Command(TenantUsageCommands.Operation.AppendConsume, tenantId, definition.Code, periodStartUtc, operationKey))
        {
            Add(write, "@units", DbType.Int64, units);
            Add(write, "@actor", DbType.Guid, actor);
            await SourceOwnedSqlTrace.ExecuteNonQueryAsync(write, ct);
        }
        return new(true, "consumed", next,
            allowance.IsUnlimited ? null : allowance.IntegerValue!.Value - next);
    }

    /// <summary>
    /// Append one reversal for exactly the amount of an existing Consume event.
    /// Never trust a client-supplied reversal amount. Historical period
    /// correction is allowed, without implicitly reopening that period.
    /// </summary>
    public async Task<TenantUsageResult> ReverseWithinTransactionAsync(
        string capabilityCode, DateTime periodStartUtc, string operationKey,
        CancellationToken ct = default)
    {
        var invalid = ValidateTransaction(out var tenantId, out var actor);
        if (invalid is not null) return invalid;
        if (string.IsNullOrWhiteSpace(capabilityCode) ||
            capabilityCode.Length > 150 ||
            periodStartUtc.Kind != DateTimeKind.Utc ||
            !storage.SupportsPeriodPrecision(periodStartUtc) ||
            string.IsNullOrWhiteSpace(operationKey) ||
            operationKey.Length is < 8 or > 128)
            return new(false, "invalid_reversal");
        if (!await TenantIsActiveAsync(tenantId, ct))
            return new(false, "tenant_inactive");
        if (!await storage.LockAsync(tenantId, capabilityCode, periodStartUtc, ct))
            return new(false, "quota_lock_unavailable");

        long? consumed = null;
        var reversed = false;
        await using (var read = storage.Command(TenantUsageCommands.Operation.ReadEvents, tenantId, capabilityCode, periodStartUtc, operationKey))
        {
            await using var reader = await SourceOwnedSqlTrace.ExecuteReaderAsync(read, ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.GetString(0) == "Consume") consumed = reader.GetInt64(1);
                if (reader.GetString(0) == "Reverse") reversed = true;
            }
        }
        if (!consumed.HasValue) return new(false, "consume_event_missing");
        if (reversed) return new(true, "already_reversed");

        await using (var update = storage.Command(TenantUsageCommands.Operation.ReverseBalance, tenantId, capabilityCode, periodStartUtc))
        {
            Add(update, "@units", DbType.Int64, consumed.Value);
            if (await SourceOwnedSqlTrace.ExecuteNonQueryAsync(update, ct) != 1)
                return new(false, "usage_balance_inconsistent");
        }
        await using (var write = storage.Command(TenantUsageCommands.Operation.AppendReverse, tenantId, capabilityCode, periodStartUtc, operationKey))
        {
            Add(write, "@units", DbType.Int64, consumed.Value);
            Add(write, "@actor", DbType.Guid, actor);
            await SourceOwnedSqlTrace.ExecuteNonQueryAsync(write, ct);
        }
        return new(true, "reversed");
    }
}
