using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Metering;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Metering;

/// <summary>
/// Reads a tenant's usage of the current UTC month and enforces the optional hard stop (ADR 0027). Every query runs on
/// the request's <see cref="DemoAgentDb"/>, so row-level security limits it to the caller's tenant.
/// </summary>
public sealed class UsageQuota(PlanAllowances plans, TimeProvider clock)
{
    public DateOnly CurrentMonth() => UsageMath.MonthOf(clock.GetUtcNow());

    public async Task<UsageStatus> StatusAsync(DemoAgentDb db, Tenant tenant, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(tenant);
        var month = CurrentMonth();
        var row = await db.UsageMonthly.AsNoTracking().FirstOrDefaultAsync(u => u.TenantId == tenant.Id && u.Month == month, ct)
            .ConfigureAwait(false);
        return new UsageStatus(month, tenant.Plan, row?.Minutes ?? 0m, plans.For(tenant.Plan, tenant.MonthlyMinutesAllowance),
            row?.Sessions ?? 0, row?.CostUsd ?? 0m, tenant.HardStopAtAllowance, row?.Alert80SentAt, row?.Alert100SentAt);
    }

    /// <summary>Throws 402 <c>quota_exceeded</c> when the tenant has the hard stop on and its allowance is used up.</summary>
    public async Task EnsureCanStartAsync(DemoAgentDb db, Tenant tenant, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        if (!tenant.HardStopAtAllowance)
        {
            return;
        }

        var status = await StatusAsync(db, tenant, ct).ConfigureAwait(false);
        if (status.Blocked)
        {
            throw new ApiException(ErrorCodes.QuotaExceeded, StatusCodes.Status402PaymentRequired, "Monthly minutes allowance reached",
                $"Tenant has used {status.MinutesUsed:0} of {status.Allowance} minutes this month.");
        }
    }
}
