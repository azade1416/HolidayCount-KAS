namespace Backend.Models;

public static class HolidayBalancePeriods
{
    public static HolidayBalance ForDate(Guid userId, HolidayAccountType accountType, DateOnly date)
    {
        int earningYear;
        DateOnly earningStart;
        DateOnly earningEnd;
        DateOnly usageStart;
        DateOnly usageEnd;

        if (accountType == HolidayAccountType.Weeks1To5)
        {
            earningYear = date.Month >= 9 ? date.Year : date.Year - 1;
            earningStart = new DateOnly(earningYear, 9, 1);
            earningEnd = new DateOnly(earningYear + 1, 8, 31);
            usageStart = earningStart;
            usageEnd = new DateOnly(earningYear + 1, 12, 31);
        }
        else
        {
            earningYear = date.Year;
            earningStart = new DateOnly(earningYear, 1, 1);
            earningEnd = new DateOnly(earningYear, 12, 31);
            usageStart = new DateOnly(earningYear + 1, 5, 1);
            usageEnd = new DateOnly(earningYear + 2, 4, 30);
        }

        return new HolidayBalance
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            AccountType = accountType,
            EarningYear = earningYear,
            EarningPeriodStart = earningStart,
            EarningPeriodEnd = earningEnd,
            UsagePeriodStart = usageStart,
            UsagePeriodEnd = usageEnd
        };
    }

    // The balance a request belongs to. Old requests have no id: the oldest matching balance,
    // so each request is counted in one balance only.
    public static Guid? OwnerId(LeaveRequest request, IEnumerable<HolidayBalance> balances)
        => request.HolidayBalanceId ?? balances
            .Where(x => x.AccountType == request.AccountType
                && x.UsagePeriodStart <= request.StartDate
                && x.UsagePeriodEnd >= request.EndDate)
            .OrderBy(x => x.UsagePeriodStart)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefault();
}
