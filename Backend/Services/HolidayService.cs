using Backend.Data;
using Backend.DTOs;
using Backend.Models;
using LinqToDB;
using LinqToDB.Async;
using System.Text.Json;

namespace Backend.Services;

public class HolidayService : IHolidayService
{
    private readonly AppDbContext _db;
    private readonly TimeProvider _timeProvider;

    public HolidayService(AppDbContext db, TimeProvider timeProvider)
    {
        _db = db;
        _timeProvider = timeProvider;
    }

    public async Task<decimal> CalculateHoursAsync(Guid userId, DateOnly startDate, DateOnly endDate)
        => (await CalculateLeaveDurationAsync(userId, startDate, endDate)).Hours;

    public async Task<(decimal Hours, decimal Days)> CalculateLeaveDurationAsync(
        Guid userId,
        DateOnly startDate,
        DateOnly endDate)
    {
        if (startDate > endDate)
            throw new ArgumentException("StartDate must be before or equal to EndDate.");

        var holidays = await _db.PublicHolidays
            .Where(x => x.Date >= startDate && x.Date <= endDate)
            .Select(x => x.Date)
            .ToListAsync();

        var schedules = await _db.WorkScheduleEntries
            .Where(x => x.UserId == userId
                && x.EffectiveFrom <= endDate
                && (x.EffectiveTo == null || x.EffectiveTo >= startDate))
            .ToListAsync();

        decimal hours = 0;
        decimal days = 0;
        for (var date = startDate; date <= endDate; date = date.AddDays(1))
        {
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;
            if (holidays.Contains(date))
                continue;

            var schedule = schedules
                .Where(x => x.DayOfWeek == date.DayOfWeek
                    && x.EffectiveFrom <= date
                    && (x.EffectiveTo == null || x.EffectiveTo >= date))
                .OrderByDescending(x => x.EffectiveFrom)
                .FirstOrDefault();

            if (schedule == null)
                continue;

            var scheduledHours = (decimal)(schedule.EndTime - schedule.StartTime).TotalHours;
            if (scheduledHours <= 0)
                continue;

            hours += scheduledHours;
            days++;
        }

        return (decimal.Round(hours, 2), days);
    }

    public async Task EnsureAccrualsAsync(Guid userId, DateOnly throughDate)
    {
        var user = await _db.Users.FirstOrDefaultAsync(x => x.Id == userId)
            ?? throw new KeyNotFoundException("Employee not found.");
        // One caller at a time per employee: parallel page loads would insert the same period or month twice.
        await using var transaction = await _db.BeginTransactionAsync();
        await _db.LockUserForUpdateAsync(userId);
        foreach (var accountType in new[] { HolidayAccountType.Weeks1To5, HolidayAccountType.Week6 })
        {
            var period = HolidayBalancePeriods.ForDate(
                userId, accountType, user.EmploymentStartDate);
            while (period.EarningPeriodStart <= throughDate)
            {
                var exists = await _db.HolidayBalances.AnyAsync(x =>
                    x.UserId == userId
                    && x.AccountType == accountType
                    && x.EarningYear == period.EarningYear);
                if (!exists)
                    await _db.InsertAsync(period);

                period = HolidayBalancePeriods.ForDate(
                    userId, accountType, period.EarningPeriodEnd.AddDays(1));
            }
        }

        var balances = await _db.HolidayBalances.Where(x => x.UserId == userId).ToListAsync();
        foreach (var balance in balances)
        {
            var accrualStart = user.EmploymentStartDate > balance.EarningPeriodStart
                ? user.EmploymentStartDate
                : balance.EarningPeriodStart;
            var lastDate = throughDate < balance.EarningPeriodEnd ? throughDate : balance.EarningPeriodEnd;
            var month = new DateOnly(accrualStart.Year, accrualStart.Month, 1);
            while (month <= lastDate)
            {
                var existing = await _db.MonthlyAccruals.FirstOrDefaultAsync(x =>
                    x.HolidayBalanceId == balance.Id && x.AccrualMonth == month);
                if (existing != null)
                {
                    month = month.AddMonths(1);
                    continue;
                }

                var rate = await GetMonthlyAccrualDaysAsync(
                    balance.AccountType, balance.EarningPeriodStart);
                var averageDayHours = await GetAverageScheduledDayHoursAsync(userId, month);
                var averageWeeklyHours = await GetAverageScheduledWeekHoursAsync(userId, month);
                if (averageDayHours <= 0)
                    throw new InvalidOperationException($"No working schedule exists for {month:yyyy-MM}.");

                var earnedHours = CalculateMonthlyAccrualHours(
                    rate, averageWeeklyHours, month, user.EmploymentStartDate, balance.EarningPeriodStart);
                await _db.InsertAsync(new MonthlyAccrual
                {
                    Id = Guid.NewGuid(),
                    HolidayBalanceId = balance.Id,
                    AccrualMonth = month,
                    EarnedHours = earnedHours,
                    AccrualRatePerMonth = rate,
                    AverageDayHours = averageDayHours,
                    CreatedAtUtc = DateTime.UtcNow
                });
                var balanceUpdated = await _db.HolidayBalances
                    .Where(x => x.Id == balance.Id)
                    .Set(x => x.EarnedHours, x => x.EarnedHours + earnedHours)
                    .UpdateAsync();
                if (balanceUpdated != 1)
                    throw new InvalidOperationException(
                        $"Holiday balance {balance.Id} could not be updated.");
                await _db.InsertAsync(new HolidayTransaction
                {
                    Id = Guid.NewGuid(),
                    HolidayBalanceId = balance.Id,
                    TransactionType = HolidayTransactionType.Accrual,
                    TransactionDate = month,
                    Units = earnedHours,
                    Notes = $"Monthly accrual: {rate:0.00} days at {averageDayHours:0.00} hours per workday."
                });
                month = month.AddMonths(1);
            }
        }
        await transaction.CommitAsync();
    }

    public async Task<decimal> ProjectAccruedHoursAsync(Guid userId, HolidayBalance balance, DateOnly throughDate)
    {
        var earnedHours = balance.EarnedHours;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var user = await _db.Users.FirstOrDefaultAsync(x => x.Id == userId)
            ?? throw new KeyNotFoundException("Employee not found.");
        if (throughDate < user.EmploymentStartDate)
            return earnedHours;

        var month = new DateOnly(today.Year, today.Month, 1).AddMonths(1);
        var accrualStart = user.EmploymentStartDate > balance.EarningPeriodStart
            ? user.EmploymentStartDate
            : balance.EarningPeriodStart;
        var firstEligibleMonth = new DateOnly(accrualStart.Year, accrualStart.Month, 1);
        if (month < firstEligibleMonth)
            month = firstEligibleMonth;
        var lastDate = throughDate < balance.EarningPeriodEnd ? throughDate : balance.EarningPeriodEnd;

        while (month <= lastDate)
        {
            var existing = await _db.MonthlyAccruals.FirstOrDefaultAsync(x =>
                x.HolidayBalanceId == balance.Id && x.AccrualMonth == month);
            if (existing != null)
            {
                earnedHours += existing.EarnedHours;
            }
            else
            {
                var rate = await GetMonthlyAccrualDaysAsync(
                    balance.AccountType, balance.EarningPeriodStart);
                var averageDayHours = await GetAverageScheduledDayHoursAsync(userId, month);
                var averageWeeklyHours = await GetAverageScheduledWeekHoursAsync(userId, month);
                if (averageDayHours <= 0)
                    throw new InvalidOperationException($"No working schedule exists for {month:yyyy-MM}.");
                earnedHours += CalculateMonthlyAccrualHours(
                    rate, averageWeeklyHours, month, user.EmploymentStartDate, balance.EarningPeriodStart);
            }
            month = month.AddMonths(1);
        }

        return earnedHours;
    }

    public async Task<LeaveRequest> CreateHolidayAsync(
        Guid userId,
        Guid accountId,
        DateOnly startDate,
        DateOnly endDate)
    {
        var today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        if (startDate < today)
            throw new ArgumentException("Holiday requests cannot include past dates.");
        if (startDate > endDate)
            throw new ArgumentException("StartDate must be before or equal to EndDate.");

        await EnsureAccrualsAsync(userId, today);

        await using var transaction = await _db.BeginTransactionAsync();
        var employee = await _db.Users.FirstOrDefaultAsync(x => x.Id == userId);
        if (employee == null)
            throw new KeyNotFoundException("Employee not found.");
        await _db.LockUserForUpdateAsync(userId);
        var balance = await _db.HolidayBalances.FirstOrDefaultAsync(x => x.Id == accountId && x.UserId == userId);
        if (balance == null)
            throw new KeyNotFoundException("Holiday account not found.");
        var noticeCheck = await ValidateHolidayNoticeAsync(
            userId, balance.AccountType, startDate, endDate, today);
        if (!noticeCheck.IsAllowed)
            throw new ArgumentException(noticeCheck.Message);
        if (balance.UsagePeriodStart > startDate || balance.UsagePeriodEnd < endDate)
            throw new InvalidOperationException("The selected account is not valid for the requested dates.");

        var overlapsExistingHoliday = await _db.LeaveRequests.AnyAsync(x =>
            x.UserId == userId
            && x.RequestType == LeaveRequestType.Holiday
            && (x.Status == LeaveRequestStatus.Pending || x.Status == LeaveRequestStatus.Approved)
            && x.StartDate <= endDate
            && x.EndDate >= startDate);
        if (overlapsExistingHoliday)
            throw new ArgumentException("The requested dates overlap another pending or approved holiday.");

        var (requestedHours, requestedDays) =
            await CalculateLeaveDurationAsync(userId, startDate, endDate);
        if (requestedHours <= 0)
            throw new InvalidOperationException("The request contains no working hours.");

        var applicableBalances = await _db.HolidayBalances
            .Where(x => x.UserId == userId
                && x.UsagePeriodStart <= startDate
                && x.UsagePeriodEnd >= endDate)
            .ToListAsync();
        var pendingRequests = await _db.LeaveRequests
            .Where(x => x.UserId == userId
                && x.Status == LeaveRequestStatus.Pending
                && (x.RequestType == LeaveRequestType.Holiday
                    || x.RequestType == LeaveRequestType.Transfer))
            .ToListAsync();
        var pendingHours = pendingRequests
            .Where(request => applicableBalances.Any(account =>
                account.AccountType == request.AccountType
                && account.UsagePeriodStart <= request.StartDate
                && account.UsagePeriodEnd >= request.EndDate))
            .Sum(request => request.RequestedHours);
        var availableAcrossAccounts = applicableBalances.Sum(account =>
            account.EarnedHours - account.UsedHours - account.TransferredHours) - pendingHours;
        var weeklyHours = await GetWeeklyScheduleHoursAsync(userId, startDate);
        if (weeklyHours <= 0)
            throw new InvalidOperationException("No working schedule exists for the requested dates.");

        if (requestedHours > availableAcrossAccounts + weeklyHours)
            throw new InvalidOperationException("Maximum holiday debt is one week.");

        foreach (var earningPeriodEnd in applicableBalances
                     .Select(x => x.EarningPeriodEnd)
                     .Where(x => x >= today)
                     .Distinct())
        {
            var earningPeriodBalances = await _db.HolidayBalances
                .Where(x => x.UserId == userId && x.EarningPeriodEnd == earningPeriodEnd)
                .ToListAsync();
            var projectedBalance = await GetProjectedBalanceAtEarningEndAsync(
                userId, earningPeriodBalances, pendingRequests, earningPeriodEnd);
            var requestedHoursByEarningEnd = await GetHoursThroughDateAsync(
                userId,
                new LeaveRequest
                {
                    StartDate = startDate,
                    EndDate = endDate,
                    RequestedHours = requestedHours
                },
                earningPeriodEnd);
            if (projectedBalance - requestedHoursByEarningEnd < 0)
                throw new InvalidOperationException(
                    "The holiday balance must be non-negative on 31 August.");
        }

        var request = new LeaveRequest
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            AccountType = balance.AccountType,
            HolidayBalanceId = balance.Id,
            RequestType = LeaveRequestType.Holiday,
            StartDate = startDate,
            EndDate = endDate,
            RequestedHours = requestedHours,
            RequestedDays = requestedDays,
            IsMainHoliday = noticeCheck.IsMainHoliday,
            SubmittedAtUtc = DateTime.UtcNow,
            Status = LeaveRequestStatus.Pending
        };

        await _db.InsertAsync(request);
        await transaction.CommitAsync();
        return request;
    }

    public async Task<HolidayNoticeCheckResultDto> CheckHolidayNoticeAsync(
        Guid userId,
        Guid accountId,
        DateOnly startDate,
        DateOnly endDate)
    {
        if (startDate > endDate)
            throw new ArgumentException("StartDate must be before or equal to EndDate.");

        var balance = await _db.HolidayBalances.FirstOrDefaultAsync(x =>
            x.Id == accountId && x.UserId == userId);
        if (balance == null)
            throw new KeyNotFoundException("Holiday account not found.");

        var today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        return await ValidateHolidayNoticeAsync(
            userId, balance.AccountType, startDate, endDate, today);
    }

    private async Task<decimal> GetProjectedBalanceAtEarningEndAsync(
        Guid userId,
        IReadOnlyCollection<HolidayBalance> balances,
        IReadOnlyCollection<LeaveRequest> pendingRequests,
        DateOnly earningPeriodEnd)
    {
        decimal projectedEarnedHours = 0;
        decimal futureApprovedHours = 0;
        decimal futureApprovedTransfers = 0;
        decimal pendingHoursThroughEnd = 0;
        // Each request counts only in the balance it belongs to (see HolidayBalancePeriods.OwnerId).
        var allBalances = await _db.HolidayBalances.Where(x => x.UserId == userId).ToListAsync();
        var allApproved = await _db.LeaveRequests
            .Where(x => x.UserId == userId
                && x.Status == LeaveRequestStatus.Approved
                && (x.RequestType == LeaveRequestType.Holiday
                    || x.RequestType == LeaveRequestType.Transfer))
            .ToListAsync();

        foreach (var account in balances)
        {
            projectedEarnedHours += await ProjectAccruedHoursAsync(userId, account, earningPeriodEnd);

            var approvedRequests = allApproved
                .Where(x => HolidayBalancePeriods.OwnerId(x, allBalances) == account.Id)
                .ToList();
            foreach (var request in approvedRequests.Where(x => x.StartDate > earningPeriodEnd))
            {
                if (request.RequestType == LeaveRequestType.Holiday)
                    futureApprovedHours += request.RequestedHours;
                else
                    futureApprovedTransfers += request.RequestedHours;
            }

            foreach (var request in approvedRequests.Where(x =>
                         x.StartDate <= earningPeriodEnd && x.EndDate > earningPeriodEnd))
            {
                var throughEnd = await GetHoursThroughDateAsync(userId, request, earningPeriodEnd);
                var afterEnd = request.RequestedHours - throughEnd;
                if (request.RequestType == LeaveRequestType.Holiday)
                    futureApprovedHours += afterEnd;
                else
                    futureApprovedTransfers += afterEnd;
            }

            foreach (var request in pendingRequests.Where(x =>
                         HolidayBalancePeriods.OwnerId(x, allBalances) == account.Id))
            {
                pendingHoursThroughEnd += await GetHoursThroughDateAsync(
                    userId, request, earningPeriodEnd);
            }
        }

        var usedThroughEnd = balances.Sum(x => x.UsedHours) - futureApprovedHours;
        var transferredThroughEnd = balances.Sum(x => x.TransferredHours) - futureApprovedTransfers;
        return projectedEarnedHours - usedThroughEnd - transferredThroughEnd - pendingHoursThroughEnd;
    }

    private async Task<decimal> GetHoursThroughDateAsync(
        Guid userId,
        LeaveRequest request,
        DateOnly throughDate)
    {
        if (request.StartDate > throughDate)
            return 0;
        if (request.EndDate <= throughDate)
            return request.RequestedHours;

        return (await CalculateLeaveDurationAsync(
            userId, request.StartDate, throughDate)).Hours;
    }

    private async Task<decimal> GetMonthlyAccrualDaysAsync(HolidayAccountType accountType, DateOnly effectiveDate)
    {
        var key = accountType == HolidayAccountType.Weeks1To5
            ? HolidayRuleSettingKeys.Weeks1To5HoursPerYear
            : HolidayRuleSettingKeys.Week6HoursPerYear;
        var setting = await _db.SystemParameters
            .Where(x => x.Key == key && x.EffectiveFrom <= effectiveDate)
            .OrderByDescending(x => x.EffectiveFrom)
            .FirstOrDefaultAsync();
        var annualHours = accountType == HolidayAccountType.Weeks1To5 ? 185m : 37m;
        if (setting != null)
        {
            using var value = JsonDocument.Parse(setting.Value);
            annualHours = value.RootElement.ValueKind == JsonValueKind.Number
                ? value.RootElement.GetDecimal()
                : throw new InvalidOperationException($"System parameter '{key}' must have a numeric value.");
        }

        return annualHours / 7.4m / 12m;
    }

    private async Task<HolidayNoticeCheckResultDto> ValidateHolidayNoticeAsync(
        Guid userId,
        HolidayAccountType accountType,
        DateOnly startDate,
        DateOnly endDate,
        DateOnly today)
    {
        if (startDate > endDate)
            throw new ArgumentException("StartDate must be before or equal to EndDate.");

        var isMainHoliday = false;
        if (accountType == HolidayAccountType.Weeks1To5
            && endDate.Year == startDate.Year
            && startDate >= new DateOnly(startDate.Year, 5, 1)
            && endDate <= new DateOnly(startDate.Year, 9, 30))
        {
            var (_, workingDays) = await CalculateLeaveDurationAsync(userId, startDate, endDate);
            isMainHoliday = workingDays >= 15;
        }

        var noticeKey = isMainHoliday
            ? HolidayRuleSettingKeys.MainHolidayNoticeMonths
            : HolidayRuleSettingKeys.OtherHolidayNoticeMonths;
        var defaultNoticeMonths = isMainHoliday ? 3m : 1m;
        var noticeMonths = await GetDecimalRuleAsync(noticeKey, today, defaultNoticeMonths);
        var earliestAllowedDate = today.AddMonths((int)decimal.Ceiling(noticeMonths));
        var isPastDate = startDate < today;
        var isAllowed = !isPastDate && startDate >= earliestAllowedDate;
        var message = isPastDate
            ? "Holiday requests cannot include past dates."
            : isAllowed
                ? null
                : $"This holiday must be requested at least {noticeMonths:0.##} calendar months in advance.";

        return new HolidayNoticeCheckResultDto
        {
            IsAllowed = isAllowed,
            IsMainHoliday = isMainHoliday,
            RequiredNoticeMonths = noticeMonths,
            EarliestAllowedDate = earliestAllowedDate,
            Message = message
        };
    }

    private async Task<decimal> GetDecimalRuleAsync(string key, DateOnly effectiveDate, decimal fallback)
    {
        var setting = await _db.SystemParameters
            .Where(x => x.Key == key && x.EffectiveFrom <= effectiveDate)
            .OrderByDescending(x => x.EffectiveFrom)
            .FirstOrDefaultAsync();
        if (setting == null)
            return fallback;

        using var value = JsonDocument.Parse(setting.Value);
        return value.RootElement.ValueKind == JsonValueKind.Number
            ? value.RootElement.GetDecimal()
            : throw new InvalidOperationException($"System parameter '{key}' must have a numeric value.");
    }

    private static decimal CalculateMonthlyAccrualHours(
        decimal monthlyAccrualDays,
        decimal averageWeeklyHours,
        DateOnly month,
        DateOnly employmentStartDate,
        DateOnly earningPeriodStart)
    {
        var earnedHours = monthlyAccrualDays * 7.4m * (averageWeeklyHours / 37m);
        var firstEligibleDate = employmentStartDate > earningPeriodStart
            ? employmentStartDate
            : earningPeriodStart;
        if (firstEligibleDate.Year == month.Year && firstEligibleDate.Month == month.Month)
        {
            var daysInMonth = DateTime.DaysInMonth(month.Year, month.Month);
            var employedDays = daysInMonth - firstEligibleDate.Day + 1;
            earnedHours *= (decimal)employedDays / daysInMonth;
        }

        return decimal.Round(earnedHours, 2, MidpointRounding.AwayFromZero);
    }

    private async Task<decimal> GetAverageScheduledWeekHoursAsync(Guid userId, DateOnly month)
    {
        var monthStart = month;
        var monthEnd = month.AddMonths(1).AddDays(-1);
        var schedules = await _db.WorkScheduleEntries
            .Where(x => x.UserId == userId
                && x.EffectiveFrom <= monthEnd
                && (x.EffectiveTo == null || x.EffectiveTo >= monthStart))
            .ToListAsync();
        var hoursByDay = new Dictionary<DayOfWeek, (decimal Hours, int Occurrences)>();
        for (var date = monthStart; date <= monthEnd; date = date.AddDays(1))
        {
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;

            var schedule = schedules
                .Where(x => x.DayOfWeek == date.DayOfWeek
                    && x.EffectiveFrom <= date
                    && (x.EffectiveTo == null || x.EffectiveTo >= date))
                .OrderByDescending(x => x.EffectiveFrom)
                .FirstOrDefault();
            if (schedule == null)
                continue;

            var dayHours = (decimal)(schedule.EndTime - schedule.StartTime).TotalHours;
            var current = hoursByDay.GetValueOrDefault(date.DayOfWeek);
            hoursByDay[date.DayOfWeek] = (current.Hours + dayHours, current.Occurrences + 1);
        }

        return decimal.Round(
            hoursByDay.Values.Sum(x => x.Hours / x.Occurrences),
            2,
            MidpointRounding.AwayFromZero);
    }

    private async Task<bool> GetBooleanRuleAsync(string key, DateOnly effectiveDate, bool fallback)
    {
        var setting = await _db.SystemParameters
            .Where(x => x.Key == key && x.EffectiveFrom <= effectiveDate)
            .OrderByDescending(x => x.EffectiveFrom)
            .FirstOrDefaultAsync();
        if (setting == null)
            return fallback;

        using var value = JsonDocument.Parse(setting.Value);
        return value.RootElement.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidOperationException($"System parameter '{key}' must have a boolean value.")
        };
    }

    private async Task<decimal> GetAverageScheduledDayHoursAsync(Guid userId, DateOnly month)
    {
        var monthStart = month;
        var monthEnd = month.AddMonths(1).AddDays(-1);
        var schedules = await _db.WorkScheduleEntries
            .Where(x => x.UserId == userId
                && x.EffectiveFrom <= monthEnd
                && (x.EffectiveTo == null || x.EffectiveTo >= monthStart))
            .ToListAsync();

        decimal totalHours = 0;
        var scheduledWorkdays = 0;
        for (var date = monthStart; date <= monthEnd; date = date.AddDays(1))
        {
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;

            var schedule = schedules
                .Where(x => x.DayOfWeek == date.DayOfWeek
                    && x.EffectiveFrom <= date
                    && (x.EffectiveTo == null || x.EffectiveTo >= date))
                .OrderByDescending(x => x.EffectiveFrom)
                .FirstOrDefault();
            if (schedule == null)
                continue;

            totalHours += (decimal)(schedule.EndTime - schedule.StartTime).TotalHours;
            scheduledWorkdays++;
        }

        return scheduledWorkdays == 0
            ? 0
            : decimal.Round(totalHours / scheduledWorkdays, 2, MidpointRounding.AwayFromZero);
    }

    private async Task<decimal> GetWeeklyScheduleHoursAsync(Guid userId, DateOnly date)
    {
        var schedules = await _db.WorkScheduleEntries
            .Where(x => x.UserId == userId
                && x.EffectiveFrom <= date
                && (x.EffectiveTo == null || x.EffectiveTo >= date))
            .ToListAsync();

        return schedules
            .GroupBy(x => x.DayOfWeek)
            .Select(group => group.OrderByDescending(x => x.EffectiveFrom).First())
            .Sum(x => (decimal)(x.EndTime - x.StartTime).TotalHours);
    }

    public async Task<LeaveRequest> CreateCancellationAsync(Guid userId, Guid originalRequestId)
    {
        // Lock the employee so parallel calls cannot both pass the pending check below.
        await using var transaction = await _db.BeginTransactionAsync();
        await _db.LockUserForUpdateAsync(userId);
        var original = await _db.LeaveRequests.FirstOrDefaultAsync(x =>
            x.Id == originalRequestId && x.UserId == userId
            && x.Status == LeaveRequestStatus.Approved
            && x.RequestType == LeaveRequestType.Holiday);
        if (original == null)
            throw new KeyNotFoundException("Approved holiday not found.");
        if (original.StartDate <= DateOnly.FromDateTime(DateTime.UtcNow))
            throw new InvalidOperationException("A holiday cannot be cancelled after it has started.");

        var existing = await _db.LeaveRequests.AnyAsync(x =>
            x.UserId == userId
            && x.OriginalRequestId == originalRequestId
            && x.RequestType == LeaveRequestType.Cancellation
            && x.Status == LeaveRequestStatus.Pending);
        if (existing)
            throw new InvalidOperationException("A cancellation request is already pending.");

        var request = new LeaveRequest
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            AccountType = original.AccountType,
            RequestType = LeaveRequestType.Cancellation,
            OriginalRequestId = original.Id,
            StartDate = original.StartDate,
            EndDate = original.EndDate,
            RequestedHours = original.RequestedHours,
            RequestedDays = original.RequestedDays,
            SubmittedAtUtc = DateTime.UtcNow,
            Status = LeaveRequestStatus.Pending
        };

        await _db.InsertAsync(request);
        await transaction.CommitAsync();
        return request;
    }

    public async Task<LeaveRequest> CreateTransferAsync(Guid userId, Guid accountId, decimal hours)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (!await GetBooleanRuleAsync(HolidayRuleSettingKeys.TransfersEnabled, today, true))
            throw new InvalidOperationException("Holiday transfers are currently disabled.");

        var averageDayHours = await GetAverageScheduledDayHoursAsync(userId, today);
        if (averageDayHours <= 0)
            throw new InvalidOperationException("No working schedule exists for this employee.");
        var maximumTransferHours = decimal.Round(averageDayHours * 5, 2, MidpointRounding.AwayFromZero);
        if (hours <= 0 || hours > maximumTransferHours)
            throw new ArgumentException($"Transfer is limited to at most {maximumTransferHours:0.00} hours.");

        await using var transaction = await _db.BeginTransactionAsync();
        var employee = await _db.Users.FirstOrDefaultAsync(x => x.Id == userId);
        if (employee == null)
            throw new KeyNotFoundException("Employee not found.");
        await _db.LockUserForUpdateAsync(userId);

        var balance = await _db.HolidayBalances.FirstOrDefaultAsync(x => x.Id == accountId && x.UserId == userId);
        if (balance == null)
            throw new KeyNotFoundException("Holiday account not found.");
        if (balance.AccountType != HolidayAccountType.Weeks1To5)
            throw new InvalidOperationException("Only the Weeks 1–5 balance can be transferred.");
        // Hours can only be moved on while their usage period is still open (until 31 December).
        if (balance.UsagePeriodEnd < today)
            throw new InvalidOperationException("The usage period of this balance has ended.");

        var pendingHours = await _db.LeaveRequests
            .Where(x => x.UserId == userId
                && x.AccountType == balance.AccountType
                && x.Status == LeaveRequestStatus.Pending
                && (x.RequestType == LeaveRequestType.Holiday
                    || x.RequestType == LeaveRequestType.Transfer)
                && x.StartDate >= balance.UsagePeriodStart
                && x.EndDate <= balance.UsagePeriodEnd)
            .SumAsync(x => (decimal?)x.RequestedHours) ?? 0;
        var pendingTransferHours = await _db.LeaveRequests
            .Where(x => x.UserId == userId
                && x.AccountType == balance.AccountType
                && x.Status == LeaveRequestStatus.Pending
                && x.RequestType == LeaveRequestType.Transfer
                && x.StartDate >= balance.UsagePeriodStart
                && x.EndDate <= balance.UsagePeriodEnd)
            .SumAsync(x => (decimal?)x.RequestedHours) ?? 0;

        if (balance.TransferredHours + pendingTransferHours + hours > maximumTransferHours)
            throw new ArgumentException(
                $"Total holiday transfers cannot exceed {maximumTransferHours:0.00} hours per earning period.");

        var available = balance.EarnedHours - balance.UsedHours - balance.TransferredHours - pendingHours;
        if (hours > available)
            throw new InvalidOperationException("Transfer exceeds available holiday.");

        var request = new LeaveRequest
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            AccountType = balance.AccountType,
            HolidayBalanceId = balance.Id,
            RequestType = LeaveRequestType.Transfer,
            StartDate = balance.UsagePeriodEnd,
            EndDate = balance.UsagePeriodEnd,
            RequestedHours = hours,
            RequestedDays = decimal.Round(hours / 7.4m, 2),
            SubmittedAtUtc = DateTime.UtcNow,
            Status = LeaveRequestStatus.Pending
        };
        await _db.InsertAsync(request);
        await transaction.CommitAsync();
        return request;
    }

    public async Task<LeaveRequest?> ApproveAsync(Guid requestId, Guid reviewerId)
    {
        var userId = await _db.LeaveRequests
            .Where(x => x.Id == requestId)
            .Select(x => x.UserId)
            .FirstOrDefaultAsync();
        if (userId == Guid.Empty)
            return null;

        await using var transaction = await _db.BeginTransactionAsync();
        await _db.LockUserForUpdateAsync(userId);
        var reviewedAt = DateTime.UtcNow;
        var claimed = await _db.LeaveRequests
            .Where(x => x.Id == requestId && x.Status == LeaveRequestStatus.Pending)
            .Set(x => x.Status, LeaveRequestStatus.Approved)
            .Set(x => x.ReviewedAtUtc, reviewedAt)
            .Set(x => x.ReviewedByUserId, reviewerId)
            .UpdateAsync();
        if (claimed == 0)
            return null;

        var request = await _db.LeaveRequests.FirstAsync(x => x.Id == requestId);

        if (request.RequestType == LeaveRequestType.Cancellation)
        {
            var original = await _db.LeaveRequests.FirstOrDefaultAsync(x => x.Id == request.OriginalRequestId);
            if (original == null)
                throw new InvalidOperationException("Original holiday request not found.");
            // Already cancelled by another cancellation: do not restore the hours twice.
            if (original.Status != LeaveRequestStatus.Approved)
                throw new InvalidOperationException("The holiday is no longer approved.");
            if (original.StartDate <= DateOnly.FromDateTime(DateTime.UtcNow))
                throw new InvalidOperationException("A holiday cannot be cancelled after it has started.");

            original.Status = LeaveRequestStatus.Cancelled;
            original.ReviewedAtUtc = DateTime.UtcNow;
            original.ReviewedByUserId = reviewerId;
            await _db.UpdateAsync(original);

            // Restore the period the holiday was deducted from (old requests have no id: match by dates).
            var originalBalance = original.HolidayBalanceId != null
                ? await _db.HolidayBalances.FirstOrDefaultAsync(x => x.Id == original.HolidayBalanceId)
                : await _db.HolidayBalances.FirstOrDefaultAsync(x =>
                    x.UserId == original.UserId && x.AccountType == original.AccountType
                    && x.UsagePeriodStart <= original.StartDate && x.UsagePeriodEnd >= original.EndDate);
            if (originalBalance != null)
            {
                var updated = await _db.HolidayBalances
                    .Where(x => x.Id == originalBalance.Id)
                    .Set(x => x.UsedHours,
                        x => x.UsedHours >= original.RequestedHours
                            ? x.UsedHours - original.RequestedHours
                            : 0m)
                    .UpdateAsync();
                if (updated != 1)
                    throw new InvalidOperationException("The holiday balance could not be restored.");
                await _db.InsertAsync(new HolidayTransaction
                {
                    HolidayBalanceId = originalBalance.Id,
                    TransactionType = HolidayTransactionType.Adjustment,
                    TransactionDate = DateOnly.FromDateTime(DateTime.UtcNow),
                    Units = original.RequestedHours,
                    LeaveRequestId = original.Id,
                    Notes = "Approved cancellation restored holiday hours."
                });
            }
        }
        else
        {
            // Deduct from the period the employee selected (old requests have no id: match by dates).
            var balance = request.HolidayBalanceId != null
                ? await _db.HolidayBalances.FirstOrDefaultAsync(x => x.Id == request.HolidayBalanceId)
                : await _db.HolidayBalances.FirstOrDefaultAsync(x =>
                    x.UserId == request.UserId && x.AccountType == request.AccountType
                    && (request.RequestType == LeaveRequestType.Transfer
                        ? x.UsagePeriodEnd == request.StartDate
                        : x.UsagePeriodStart <= request.StartDate && x.UsagePeriodEnd >= request.EndDate));
            if (balance == null)
                throw new InvalidOperationException("No matching holiday balance.");

            var balanceUpdated = request.RequestType == LeaveRequestType.Holiday
                ? await _db.HolidayBalances
                    .Where(x => x.Id == balance.Id)
                    .Set(x => x.UsedHours, x => x.UsedHours + request.RequestedHours)
                    .UpdateAsync()
                : await _db.HolidayBalances
                    .Where(x => x.Id == balance.Id)
                    .Set(x => x.TransferredHours, x => x.TransferredHours + request.RequestedHours)
                    .UpdateAsync();
            if (balanceUpdated != 1)
                throw new InvalidOperationException("The holiday balance could not be updated.");

            await _db.InsertAsync(new HolidayTransaction
            {
                HolidayBalanceId = balance.Id,
                TransactionType = request.RequestType == LeaveRequestType.Transfer
                    ? HolidayTransactionType.Transfer
                    : HolidayTransactionType.Usage,
                TransactionDate = DateOnly.FromDateTime(DateTime.UtcNow),
                Units = request.RequestedHours,
                LeaveRequestId = request.Id,
                Notes = request.RequestType == LeaveRequestType.Transfer
                    ? $"Transferred out to earning period {balance.EarningYear + 1}."
                    : null
            });

            if (request.RequestType == LeaveRequestType.Transfer)
            {
                var nextEarningYear = balance.EarningYear + 1;
                var nextBalance = await _db.HolidayBalances.FirstOrDefaultAsync(x =>
                    x.UserId == request.UserId
                    && x.AccountType == balance.AccountType
                    && x.EarningYear == nextEarningYear);
                if (nextBalance == null)
                {
                    nextBalance = HolidayBalancePeriods.ForDate(
                        balance.UserId,
                        balance.AccountType,
                        balance.EarningPeriodEnd.AddDays(1));
                    await _db.InsertAsync(nextBalance);
                }

                var nextBalanceUpdated = await _db.HolidayBalances
                    .Where(x => x.Id == nextBalance.Id)
                    .Set(x => x.EarnedHours, x => x.EarnedHours + request.RequestedHours)
                    .UpdateAsync();
                if (nextBalanceUpdated != 1)
                    throw new InvalidOperationException("The next holiday balance could not be updated.");
                await _db.InsertAsync(new HolidayTransaction
                {
                    HolidayBalanceId = nextBalance.Id,
                    TransactionType = HolidayTransactionType.Transfer,
                    TransactionDate = DateOnly.FromDateTime(DateTime.UtcNow),
                    Units = request.RequestedHours,
                    LeaveRequestId = request.Id,
                    Notes = $"Transferred in from earning period {balance.EarningYear}."
                });
            }
        }

        request.Status = LeaveRequestStatus.Approved;
        request.ReviewedAtUtc = DateTime.UtcNow;
        request.ReviewedByUserId = reviewerId;
        await _db.UpdateAsync(request);
        await transaction.CommitAsync();
        return request;
    }

    public async Task<LeaveRequest?> RejectAsync(Guid requestId, Guid reviewerId, string? reason)
    {
        var reviewedAt = DateTime.UtcNow;
        var updated = await _db.LeaveRequests
            .Where(x => x.Id == requestId && x.Status == LeaveRequestStatus.Pending)
            .Set(x => x.Status, LeaveRequestStatus.Rejected)
            .Set(x => x.RejectionReason, string.IsNullOrWhiteSpace(reason) ? null : reason.Trim())
            .Set(x => x.ReviewedAtUtc, reviewedAt)
            .Set(x => x.ReviewedByUserId, reviewerId)
            .UpdateAsync();
        if (updated == 0)
            return null;

        return await _db.LeaveRequests.FirstOrDefaultAsync(x => x.Id == requestId);
    }
}
