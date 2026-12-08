using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Backend.Data;
using Backend.DTOs;
using Backend.Models;
using Backend.Services;
using LinqToDB;
using LinqToDB.Async;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Backend.Tests;

public class HolidayAccountBehaviorTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;

    public HolidayAccountBehaviorTests(ApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task New_employee_usage_period_ends_on_december_31()
    {
        var adminToken = await GetAdminTokenAsync();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        var email = $"period-{Guid.NewGuid():N}@example.com";
        var schedule = Weekdays("08:00", "16:00");

        var response = await _client.PostAsJsonAsync("/api/auth/users", new
        {
            fullName = "Period test employee",
            email,
            password = "test-password-long",
            role = "employee",
            workSchedule = schedule
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var userId = (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var accounts = await db.HolidayBalances.Where(x => x.UserId == userId).ToListAsync();

        Assert.Equal(2, accounts.Count);
        var seasonYear = today.Month >= 9 ? today.Year : today.Year - 1;
        var weeks1To5 = Assert.Single(accounts, x => x.AccountType == HolidayAccountType.Weeks1To5);
        Assert.Equal(new DateOnly(seasonYear, 9, 1), weeks1To5.EarningPeriodStart);
        Assert.Equal(new DateOnly(seasonYear + 1, 8, 31), weeks1To5.EarningPeriodEnd);
        Assert.Equal(new DateOnly(seasonYear, 9, 1), weeks1To5.UsagePeriodStart);
        Assert.Equal(new DateOnly(seasonYear + 1, 12, 31), weeks1To5.UsagePeriodEnd);

        var week6 = Assert.Single(accounts, x => x.AccountType == HolidayAccountType.Week6);
        Assert.Equal(new DateOnly(today.Year, 1, 1), week6.EarningPeriodStart);
        Assert.Equal(new DateOnly(today.Year, 12, 31), week6.EarningPeriodEnd);
        Assert.Equal(new DateOnly(today.Year + 1, 5, 1), week6.UsagePeriodStart);
        Assert.Equal(new DateOnly(today.Year + 2, 4, 30), week6.UsagePeriodEnd);
    }

    [Fact]
    public async Task January_start_uses_account_specific_periods_and_creates_future_periods_idempotently()
    {
        var adminToken = await GetAdminTokenAsync();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        var employmentStart = new DateOnly(2027, 1, 15);
        var createResponse = await _client.PostAsJsonAsync("/api/auth/users", new
        {
            fullName = "January start employee",
            email = $"january-start-{Guid.NewGuid():N}@example.com",
            password = "test-password-long",
            role = "employee",
            employmentStartDate = employmentStart,
            workSchedule = Weekdays("08:00", "16:00")
        });

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var employeeId = (await createResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var accounts = await db.HolidayBalances.Where(x => x.UserId == employeeId).ToListAsync();
            var weeks1To5 = Assert.Single(accounts, x => x.AccountType == HolidayAccountType.Weeks1To5);
            Assert.Equal(new DateOnly(2026, 9, 1), weeks1To5.EarningPeriodStart);
            Assert.Equal(new DateOnly(2027, 8, 31), weeks1To5.EarningPeriodEnd);
            var week6 = Assert.Single(accounts, x => x.AccountType == HolidayAccountType.Week6);
            Assert.Equal(new DateOnly(2027, 1, 1), week6.EarningPeriodStart);
            Assert.Equal(new DateOnly(2027, 12, 31), week6.EarningPeriodEnd);
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var holidays = scope.ServiceProvider.GetRequiredService<IHolidayService>();
            await holidays.EnsureAccrualsAsync(employeeId, new DateOnly(2027, 1, 31));
            await holidays.EnsureAccrualsAsync(employeeId, new DateOnly(2027, 9, 1));
            await holidays.EnsureAccrualsAsync(employeeId, new DateOnly(2027, 9, 1));
            await holidays.EnsureAccrualsAsync(employeeId, new DateOnly(2028, 1, 1));
            await holidays.EnsureAccrualsAsync(employeeId, new DateOnly(2028, 1, 1));
        }

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var allAccounts = await verifyDb.HolidayBalances.Where(x => x.UserId == employeeId).ToListAsync();
        Assert.Equal(2, allAccounts.Count(x => x.AccountType == HolidayAccountType.Weeks1To5));
        Assert.Equal(2, allAccounts.Count(x => x.AccountType == HolidayAccountType.Week6));
        Assert.Contains(allAccounts, x =>
            x.AccountType == HolidayAccountType.Weeks1To5
            && x.EarningPeriodStart == new DateOnly(2027, 9, 1)
            && x.EarningPeriodEnd == new DateOnly(2028, 8, 31));
        Assert.Contains(allAccounts, x =>
            x.AccountType == HolidayAccountType.Week6
            && x.EarningPeriodStart == new DateOnly(2028, 1, 1)
            && x.EarningPeriodEnd == new DateOnly(2028, 12, 31));
    }

    [Fact]
    public async Task First_month_accrual_is_prorated_by_employed_calendar_days()
    {
        var adminToken = await GetAdminTokenAsync();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        var employmentStart = new DateOnly(2027, 4, 16);
        var createResponse = await _client.PostAsJsonAsync("/api/auth/users", new
        {
            fullName = "Partial month employee",
            email = $"partial-month-{Guid.NewGuid():N}@example.com",
            password = "test-password-long",
            role = "employee",
            employmentStartDate = employmentStart,
            workSchedule = Weekdays("08:00", "16:00")
        });

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var employeeId = (await createResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var holidays = scope.ServiceProvider.GetRequiredService<IHolidayService>();
            await holidays.EnsureAccrualsAsync(employeeId, new DateOnly(2027, 4, 30));
        }

        using var verifyScope = _factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var week6 = await db.HolidayBalances.FirstAsync(x =>
            x.UserId == employeeId && x.AccountType == HolidayAccountType.Week6);
        var accrual = await db.MonthlyAccruals.FirstAsync(x =>
            x.HolidayBalanceId == week6.Id && x.AccrualMonth == new DateOnly(2027, 4, 1));
        Assert.Equal(1.67m, accrual.EarnedHours);
    }

    [Fact]
    public async Task Account_usage_period_boundaries_are_inclusive_and_outside_dates_are_rejected()
    {
        var adminToken = await GetAdminTokenAsync();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        var createResponse = await _client.PostAsJsonAsync("/api/auth/users", new
        {
            fullName = "Usage boundary employee",
            email = $"usage-boundary-{Guid.NewGuid():N}@example.com",
            password = "test-password-long",
            role = "employee",
            employmentStartDate = new DateOnly(2026, 9, 1),
            workSchedule = Weekdays("08:00", "16:00")
        });

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var employeeId = (await createResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var accounts = await db.HolidayBalances.Where(x => x.UserId == employeeId).ToListAsync();
        var weeks1To5 = Assert.Single(accounts, x => x.AccountType == HolidayAccountType.Weeks1To5);
        var week6 = Assert.Single(accounts, x => x.AccountType == HolidayAccountType.Week6);
        var holidays = scope.ServiceProvider.GetRequiredService<IHolidayService>();

        await holidays.CreateHolidayAsync(employeeId, weeks1To5.Id, new DateOnly(2027, 12, 31), new DateOnly(2027, 12, 31));
        await holidays.CreateHolidayAsync(employeeId, week6.Id, new DateOnly(2027, 5, 1), new DateOnly(2027, 5, 3));
        await holidays.CreateHolidayAsync(employeeId, week6.Id, new DateOnly(2028, 4, 28), new DateOnly(2028, 4, 30));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            holidays.CreateHolidayAsync(employeeId, weeks1To5.Id, new DateOnly(2028, 1, 1), new DateOnly(2028, 1, 1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            holidays.CreateHolidayAsync(employeeId, week6.Id, new DateOnly(2027, 4, 30), new DateOnly(2027, 4, 30)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            holidays.CreateHolidayAsync(employeeId, week6.Id, new DateOnly(2028, 5, 1), new DateOnly(2028, 5, 1)));
    }

    [Fact]
    public async Task Monthly_entitlement_scales_with_weekly_hours_for_full_time_and_part_time_schedules()
    {
        var adminToken = await GetAdminTokenAsync();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        var employmentStart = new DateOnly(2027, 1, 1);
        var fullTimeResponse = await _client.PostAsJsonAsync("/api/auth/users", new
        {
            fullName = "Full-time accrual employee",
            email = $"full-time-accrual-{Guid.NewGuid():N}@example.com",
            password = "test-password-long",
            role = "employee",
            employmentStartDate = employmentStart,
            workSchedule = Weekdays("08:00", "15:24")
        });
        var partTimeSchedule = new Dictionary<DayOfWeek, DailyScheduleDto>
        {
            [DayOfWeek.Monday] = new() { From = "08:00", To = "15:24" },
            [DayOfWeek.Tuesday] = new() { From = "08:00", To = "15:24" },
            [DayOfWeek.Wednesday] = new() { From = "08:00", To = "15:24" }
        };
        var partTimeResponse = await _client.PostAsJsonAsync("/api/auth/users", new
        {
            fullName = "Part-time accrual employee",
            email = $"part-time-accrual-{Guid.NewGuid():N}@example.com",
            password = "test-password-long",
            role = "employee",
            employmentStartDate = employmentStart,
            workSchedule = partTimeSchedule
        });

        Assert.Equal(HttpStatusCode.Created, fullTimeResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Created, partTimeResponse.StatusCode);
        var fullTimeId = (await fullTimeResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();
        var partTimeId = (await partTimeResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var holidays = scope.ServiceProvider.GetRequiredService<IHolidayService>();
            await holidays.EnsureAccrualsAsync(fullTimeId, new DateOnly(2027, 12, 31));
            await holidays.EnsureAccrualsAsync(partTimeId, new DateOnly(2027, 12, 31));
        }

        using var verifyScope = _factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var fullTimeAnnualHours = await db.HolidayBalances
            .Where(x => x.UserId == fullTimeId && x.AccountType == HolidayAccountType.Weeks1To5)
            .SumAsync(x => x.EarnedHours);
        var partTimeAnnualHours = await db.HolidayBalances
            .Where(x => x.UserId == partTimeId && x.AccountType == HolidayAccountType.Weeks1To5)
            .SumAsync(x => x.EarnedHours);
        Assert.InRange(fullTimeAnnualHours, 184.9m, 185.1m);
        Assert.InRange(partTimeAnnualHours, 110.9m, 111.1m);
    }

    [Fact]
    public async Task Accrual_rule_changes_apply_from_the_next_earning_period_only()
    {
        var adminToken = await GetAdminTokenAsync();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        var employmentStart = new DateOnly(2026, 9, 1);
        var createResponse = await _client.PostAsJsonAsync("/api/auth/users", new
        {
            fullName = "Rule period employee",
            email = $"rule-period-{Guid.NewGuid():N}@example.com",
            password = "test-password-long",
            role = "employee",
            employmentStartDate = employmentStart,
            workSchedule = Weekdays("08:00", "15:24")
        });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var employeeId = (await createResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.InsertAsync(new SystemParameter
            {
                Key = HolidayRuleSettingKeys.Weeks1To5HoursPerYear,
                Value = System.Text.Json.JsonSerializer.Serialize(240m),
                EffectiveFrom = new DateOnly(2027, 3, 1)
            });
            var holidays = scope.ServiceProvider.GetRequiredService<IHolidayService>();
            await holidays.EnsureAccrualsAsync(employeeId, new DateOnly(2028, 8, 31));
        }

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var oldPeriod = await verifyDb.HolidayBalances.FirstAsync(x =>
            x.UserId == employeeId
            && x.AccountType == HolidayAccountType.Weeks1To5
            && x.EarningPeriodStart == new DateOnly(2026, 9, 1));
        var nextPeriod = await verifyDb.HolidayBalances.FirstAsync(x =>
            x.UserId == employeeId
            && x.AccountType == HolidayAccountType.Weeks1To5
            && x.EarningPeriodStart == new DateOnly(2027, 9, 1));
        Assert.InRange(oldPeriod.EarnedHours, 184.9m, 185.1m);
        Assert.InRange(nextPeriod.EarnedHours, 239.9m, 240.1m);
    }

    [Fact]
    public async Task Ensure_accruals_creates_every_missing_period_and_is_idempotent()
    {
        var adminToken = await GetAdminTokenAsync();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        var employmentStart = new DateOnly(2024, 3, 1);
        var createResponse = await _client.PostAsJsonAsync("/api/auth/users", new
        {
            fullName = "Multi-year accrual employee",
            email = $"multi-year-{Guid.NewGuid():N}@example.com",
            password = "test-password-long",
            role = "employee",
            employmentStartDate = employmentStart,
            workSchedule = Weekdays("08:00", "15:24")
        });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var employeeId = (await createResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();
        var throughDate = DateOnly.FromDateTime(DateTime.UtcNow);

        using (var scope = _factory.Services.CreateScope())
        {
            var holidays = scope.ServiceProvider.GetRequiredService<IHolidayService>();
            await holidays.EnsureAccrualsAsync(employeeId, throughDate);
        }

        decimal earnedHoursAfterFirstRun;
        int accrualCountAfterFirstRun;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var balances = await db.HolidayBalances.Where(x => x.UserId == employeeId).ToListAsync();
            var firstWeeksPeriod = HolidayBalancePeriods.ForDate(
                employeeId, HolidayAccountType.Weeks1To5, employmentStart);
            var currentWeeksPeriod = HolidayBalancePeriods.ForDate(
                employeeId, HolidayAccountType.Weeks1To5, throughDate);
            Assert.Equal(
                currentWeeksPeriod.EarningYear - firstWeeksPeriod.EarningYear + 1,
                balances.Count(x => x.AccountType == HolidayAccountType.Weeks1To5));
            Assert.Equal(
                throughDate.Year - employmentStart.Year + 1,
                balances.Count(x => x.AccountType == HolidayAccountType.Week6));

            var accruals = await db.MonthlyAccruals
                .Where(x => balances.Select(balance => balance.Id).Contains(x.HolidayBalanceId))
                .ToListAsync();
            accrualCountAfterFirstRun = accruals.Count;
            earnedHoursAfterFirstRun = balances.Sum(x => x.EarnedHours);
            Assert.Equal(accrualCountAfterFirstRun, await db.HolidayTransactions.CountAsync(x =>
                x.TransactionType == HolidayTransactionType.Accrual
                && balances.Select(balance => balance.Id).Contains(x.HolidayBalanceId)));
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var holidays = scope.ServiceProvider.GetRequiredService<IHolidayService>();
            await holidays.EnsureAccrualsAsync(employeeId, throughDate);
            await holidays.EnsureAccrualsAsync(employeeId, throughDate);
        }

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var finalBalances = await verifyDb.HolidayBalances.Where(x => x.UserId == employeeId).ToListAsync();
        Assert.Equal(accrualCountAfterFirstRun,
            await verifyDb.HolidayTransactions.CountAsync(x =>
                x.TransactionType == HolidayTransactionType.Accrual
                && finalBalances.Select(balance => balance.Id).Contains(x.HolidayBalanceId)));
        Assert.Equal(earnedHoursAfterFirstRun, finalBalances.Sum(x => x.EarnedHours));
    }

    [Fact]
    public async Task Holiday_notice_accepts_exact_calendar_boundary_and_rejects_earlier_dates()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var boundary = today.AddMonths(1);
        var (_, acceptedToken, acceptedAccount) = await CreateNoticeEmployeeAsync(today);
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", acceptedToken);
        var accepted = await _client.PostAsJsonAsync("/api/leave-requests", new
        {
            accountId = acceptedAccount,
            startDate = boundary,
            endDate = boundary.AddDays(4),
            requestedDays = 1,
            requestedHours = 0
        });
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);

        var (_, rejectedToken, rejectedAccount) = await CreateNoticeEmployeeAsync(today);
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", rejectedToken);
        var noticeCheck = await _client.PostAsJsonAsync("/api/leave-requests/check-notice", new
        {
            accountId = rejectedAccount,
            startDate = boundary.AddDays(-1),
            endDate = boundary.AddDays(3)
        });
        Assert.Equal(HttpStatusCode.OK, noticeCheck.StatusCode);
        var noticeResult = await noticeCheck.Content.ReadFromJsonAsync<HolidayNoticeCheckResultDto>();
        Assert.NotNull(noticeResult);
        Assert.False(noticeResult.IsAllowed);
        Assert.False(noticeResult.IsMainHoliday);
        Assert.Equal(1m, noticeResult.RequiredNoticeMonths);

        var rejected = await _client.PostAsJsonAsync("/api/leave-requests", new
        {
            accountId = rejectedAccount,
            startDate = boundary.AddDays(-1),
            endDate = boundary.AddDays(3),
            requestedDays = 1,
            requestedHours = 0
        });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    }

    [Fact]
    public async Task Main_holiday_notice_is_detected_from_account_dates_and_schedule()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var threeMonthsFromNow = today.AddMonths(3);
        var seasonYear = threeMonthsFromNow.Month < 5
            ? threeMonthsFromNow.Year
            : threeMonthsFromNow.Month <= 9
                ? threeMonthsFromNow.Year
                : threeMonthsFromNow.Year + 1;
        var mainStart = new DateOnly(seasonYear, 5, 1);
        if (mainStart < threeMonthsFromNow)
            mainStart = new DateOnly(seasonYear + 1, 5, 1);

        var (employeeId, employeeToken, _) = await CreateNoticeEmployeeAsync(today);
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IHolidayService>()
                .EnsureAccrualsAsync(employeeId, mainStart.AddDays(35));
        }
        using var scopeForAccounts = _factory.Services.CreateScope();
        var db = scopeForAccounts.ServiceProvider.GetRequiredService<AppDbContext>();
        var futureWeeksAccount = await db.HolidayBalances.FirstAsync(x =>
            x.UserId == employeeId
            && x.AccountType == HolidayAccountType.Weeks1To5
            && x.UsagePeriodStart <= mainStart
            && x.UsagePeriodEnd >= mainStart.AddDays(35));
        var weeks1To5Token = employeeToken;

        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", weeks1To5Token);
        var mainNoticeCheck = await _client.PostAsJsonAsync("/api/leave-requests/check-notice", new
        {
            accountId = futureWeeksAccount.Id,
            startDate = mainStart,
            endDate = mainStart.AddDays(34)
        });
        Assert.Equal(HttpStatusCode.OK, mainNoticeCheck.StatusCode);
        var mainNotice = await mainNoticeCheck.Content.ReadFromJsonAsync<HolidayNoticeCheckResultDto>();
        Assert.NotNull(mainNotice);
        Assert.True(mainNotice.IsAllowed);
        Assert.True(mainNotice.IsMainHoliday);
        Assert.Equal(3m, mainNotice.RequiredNoticeMonths);

        var validMainHoliday = await _client.PostAsJsonAsync("/api/leave-requests", new
        {
            accountId = futureWeeksAccount.Id,
            startDate = mainStart,
            endDate = mainStart.AddDays(34),
            requestedDays = 15,
            requestedHours = 0,
            isMainHoliday = false
        });
        Assert.Equal(HttpStatusCode.Created, validMainHoliday.StatusCode);
        var createdMainHoliday = await validMainHoliday.Content.ReadFromJsonAsync<LeaveRequest>();
        Assert.NotNull(createdMainHoliday);
        Assert.True(createdMainHoliday.IsMainHoliday);

        var (_, shortToken, shortAccountId) = await CreateNoticeEmployeeAsync(today);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", shortToken);
        var shortMainHoliday = await _client.PostAsJsonAsync("/api/leave-requests", new
        {
            accountId = shortAccountId,
            startDate = mainStart,
            endDate = mainStart.AddDays(6),
            requestedDays = 3,
            requestedHours = 0,
            isMainHoliday = true
        });
        Assert.Equal(HttpStatusCode.Created, shortMainHoliday.StatusCode);
        var createdShortHoliday = await shortMainHoliday.Content.ReadFromJsonAsync<LeaveRequest>();
        Assert.NotNull(createdShortHoliday);
        Assert.False(createdShortHoliday.IsMainHoliday);

        var (_, week6Token, week6AccountId) = await CreateNoticeEmployeeAsync(today, HolidayAccountType.Week6);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", week6Token);
        var week6NoticeCheck = await _client.PostAsJsonAsync("/api/leave-requests/check-notice", new
        {
            accountId = week6AccountId,
            startDate = mainStart,
            endDate = mainStart.AddDays(34)
        });
        Assert.Equal(HttpStatusCode.OK, week6NoticeCheck.StatusCode);
        var week6Notice = await week6NoticeCheck.Content.ReadFromJsonAsync<HolidayNoticeCheckResultDto>();
        Assert.NotNull(week6Notice);
        Assert.False(week6Notice.IsMainHoliday);
        Assert.Equal(1m, week6Notice.RequiredNoticeMonths);
    }

    [Fact]
    public async Task Qualifying_summer_holiday_with_two_months_notice_is_rejected()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var (employeeId, _, accountId) = await CreateNoticeEmployeeAsync(today);
        var fixedToday = new DateOnly(2027, 3, 1);
        var startDate = new DateOnly(2027, 5, 1);
        var endDate = new DateOnly(2027, 5, 21);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var holidays = new HolidayService(
            db, new FixedTimeProvider(new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero)));

        var notice = await holidays.CheckHolidayNoticeAsync(
            employeeId, accountId, startDate, endDate);
        Assert.True(notice.IsMainHoliday);
        Assert.False(notice.IsAllowed);
        Assert.Equal(3m, notice.RequiredNoticeMonths);
        Assert.Equal(fixedToday.AddMonths(3), notice.EarliestAllowedDate);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            holidays.CreateHolidayAsync(employeeId, accountId, startDate, endDate));
    }

    [Fact]
    public async Task Past_holiday_requests_return_bad_request()
    {
        var adminToken = await GetAdminTokenAsync();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        var createResponse = await _client.PostAsJsonAsync("/api/auth/users", new
        {
            fullName = "Past request employee",
            email = $"past-request-{Guid.NewGuid():N}@example.com",
            password = "test-password-long",
            role = "employee",
            workSchedule = Weekdays("08:00", "16:00")
        });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var employeeId = (await createResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var account = await db.HolidayBalances.FirstAsync(x =>
            x.UserId == employeeId && x.AccountType == HolidayAccountType.Weeks1To5);
        var employeeToken = scope.ServiceProvider.GetRequiredService<ITokenService>()
            .GenerateToken(await db.Users.FirstAsync(x => x.Id == employeeId));

        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", employeeToken);
        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        var response = await _client.PostAsJsonAsync("/api/leave-requests", new
        {
            accountId = account.Id,
            startDate = yesterday,
            endDate = yesterday,
            requestedDays = 1,
            requestedHours = 0
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Duplicate_administrator_and_accountant_creation_return_bad_request()
    {
        var adminToken = await GetAdminTokenAsync();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        foreach (var role in new[] { "admin", "accountant" })
        {
            if (role == "accountant")
                await _factory.TokenForAccountant(); // makes sure the one accountant exists

            var response = await _client.PostAsJsonAsync("/api/auth/users", new
            {
                fullName = $"Duplicate {role}",
                email = $"duplicate-{role}-{Guid.NewGuid():N}@example.com",
                password = "test-password-long",
                role
            });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task Update_without_a_weekday_in_the_schedule_returns_400_and_keeps_the_schedule()
    {
        var adminToken = await GetAdminTokenAsync();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        var created = await _client.PostAsJsonAsync("/api/auth/users", new
        {
            fullName = "No weekday update test",
            email = $"no-weekday-{Guid.NewGuid():N}@example.com",
            password = "test-password-long",
            role = "employee",
            workSchedule = Weekdays("08:00", "16:00")
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var employeeId = (await created.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();

        var empty = await _client.PutAsJsonAsync($"/api/auth/users/{employeeId}", new
        {
            workSchedule = new Dictionary<DayOfWeek, DailyScheduleDto>()
        });
        var weekendOnly = await _client.PutAsJsonAsync($"/api/auth/users/{employeeId}", new
        {
            workSchedule = new Dictionary<DayOfWeek, DailyScheduleDto>
            {
                [DayOfWeek.Saturday] = new() { From = "08:00", To = "16:00" }
            }
        });

        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, weekendOnly.StatusCode);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(5, await db.WorkScheduleEntries.CountAsync(x =>
            x.UserId == employeeId && x.EffectiveTo == null));
    }

    [Fact]
    public async Task User_creation_rejects_empty_or_invalid_schedules_without_writing_any_records()
    {
        var adminToken = await GetAdminTokenAsync();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        var emptyScheduleEmail = $"empty-schedule-{Guid.NewGuid():N}@example.com";
        var emptySchedule = await _client.PostAsJsonAsync("/api/auth/users", new
        {
            fullName = "Empty schedule employee",
            email = emptyScheduleEmail,
            password = "test-password-long",
            role = "employee",
            workSchedule = new Dictionary<DayOfWeek, DailyScheduleDto>()
        });
        Assert.Equal(HttpStatusCode.BadRequest, emptySchedule.StatusCode);

        var invalidScheduleEmail = $"invalid-schedule-{Guid.NewGuid():N}@example.com";
        var invalidSchedule = await _client.PostAsJsonAsync("/api/auth/users", new
        {
            fullName = "Invalid schedule employee",
            email = invalidScheduleEmail,
            password = "test-password-long",
            role = "employee",
            workSchedule = new Dictionary<DayOfWeek, DailyScheduleDto>
            {
                [DayOfWeek.Monday] = new() { From = "not-a-time", To = "17:00" }
            }
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalidSchedule.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Users.AnyAsync(x =>
            x.Email == emptyScheduleEmail || x.Email == invalidScheduleEmail));
        Assert.False(await db.WorkScheduleEntries.AnyAsync(x =>
            db.Users.Any(user => user.Id == x.UserId
                && (user.Email == emptyScheduleEmail || user.Email == invalidScheduleEmail))));
        Assert.False(await db.HolidayBalances.AnyAsync(x =>
            db.Users.Any(user => user.Id == x.UserId
                && (user.Email == emptyScheduleEmail || user.Email == invalidScheduleEmail))));
    }

    [Fact]
    public async Task Overlapping_holidays_are_rejected_across_accounts_but_transfers_and_cancellations_do_not_block_them()
    {
        User employee;
        HolidayBalance weeks1To5;
        HolidayBalance week6;
        string employeeToken;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var holidayDate = today.AddMonths(6);
        while (holidayDate.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            holidayDate = holidayDate.AddDays(1);
        var nonHolidayDate = holidayDate.AddDays(14);
        while (nonHolidayDate.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            nonHolidayDate = nonHolidayDate.AddDays(1);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            employee = new User
            {
                FullName = "Overlap test employee",
                Email = $"overlap-{Guid.NewGuid():N}@example.com",
                PasswordHash = "unused",
                Role = "employee",
                EmploymentStartDate = today.AddYears(-1)
            };
            await db.InsertAsync(employee);
            employeeToken = scope.ServiceProvider.GetRequiredService<ITokenService>()
                .GenerateToken(employee);
            foreach (var day in new[]
                     {
                         DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday,
                         DayOfWeek.Thursday, DayOfWeek.Friday
                     })
            {
                await db.InsertAsync(new WorkScheduleEntry
                {
                    UserId = employee.Id,
                    DayOfWeek = day,
                    StartTime = new TimeOnly(8, 0),
                    EndTime = new TimeOnly(16, 0),
                    EffectiveFrom = employee.EmploymentStartDate
                });
            }

            var currentPeriods = new[]
            {
                HolidayBalancePeriods.ForDate(employee.Id, HolidayAccountType.Weeks1To5, today),
                HolidayBalancePeriods.ForDate(employee.Id, HolidayAccountType.Week6, today)
            };
            weeks1To5 = currentPeriods.Single(x => x.AccountType == HolidayAccountType.Weeks1To5);
            week6 = currentPeriods.Single(x => x.AccountType == HolidayAccountType.Week6);
            weeks1To5.EarnedHours = 200;
            week6.EarnedHours = 200;
            await db.InsertAsync(weeks1To5);
            await db.InsertAsync(week6);

            await db.InsertAsync(new LeaveRequest
            {
                UserId = employee.Id,
                AccountType = HolidayAccountType.Weeks1To5,
                RequestType = LeaveRequestType.Holiday,
                StartDate = holidayDate,
                EndDate = holidayDate,
                RequestedHours = 8,
                Status = LeaveRequestStatus.Pending
            });
            await db.InsertAsync(new LeaveRequest
            {
                UserId = employee.Id,
                AccountType = HolidayAccountType.Weeks1To5,
                RequestType = LeaveRequestType.Holiday,
                StartDate = holidayDate.AddDays(7),
                EndDate = holidayDate.AddDays(7),
                RequestedHours = 8,
                Status = LeaveRequestStatus.Approved
            });
            await db.InsertAsync(new LeaveRequest
            {
                UserId = employee.Id,
                AccountType = HolidayAccountType.Weeks1To5,
                RequestType = LeaveRequestType.Transfer,
                StartDate = nonHolidayDate,
                EndDate = nonHolidayDate,
                RequestedHours = 1,
                Status = LeaveRequestStatus.Pending
            });
            await db.InsertAsync(new LeaveRequest
            {
                UserId = employee.Id,
                AccountType = HolidayAccountType.Weeks1To5,
                RequestType = LeaveRequestType.Cancellation,
                StartDate = nonHolidayDate,
                EndDate = nonHolidayDate,
                RequestedHours = 1,
                Status = LeaveRequestStatus.Pending
            });
        }

        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", employeeToken);
        var sameAccountOverlap = await _client.PostAsJsonAsync("/api/leave-requests", new
        {
            accountId = weeks1To5.Id,
            startDate = holidayDate,
            endDate = holidayDate,
            requestedDays = 1,
            requestedHours = 0
        });
        var crossAccountOverlap = await _client.PostAsJsonAsync("/api/leave-requests", new
        {
            accountId = week6.Id,
            startDate = holidayDate.AddDays(7),
            endDate = holidayDate.AddDays(7),
            requestedDays = 1,
            requestedHours = 0
        });
        var nonHolidayOverlap = await _client.PostAsJsonAsync("/api/leave-requests", new
        {
            accountId = weeks1To5.Id,
            startDate = nonHolidayDate,
            endDate = nonHolidayDate,
            requestedDays = 1,
            requestedHours = 0
        });

        Assert.Equal(HttpStatusCode.BadRequest, sameAccountOverlap.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, crossAccountOverlap.StatusCode);
        Assert.Equal(HttpStatusCode.Created, nonHolidayOverlap.StatusCode);
    }

    [Fact]
    public async Task Schedule_update_works_when_todays_rows_were_closed_by_an_older_failed_save()
    {
        var adminToken = await GetAdminTokenAsync();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        var createResponse = await _client.PostAsJsonAsync("/api/auth/users", new
        {
            fullName = "Leftover schedule rows test",
            email = $"leftover-schedule-{Guid.NewGuid():N}@example.com",
            password = "test-password-long",
            role = "employee",
            workSchedule = Weekdays("08:00", "16:00")
        });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var employeeId = (await createResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();

        // The old save code (before the transaction) could leave today's rows closed with yesterday's date.
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.WorkScheduleEntries
            .Where(x => x.UserId == employeeId && x.EffectiveFrom == today)
            .Set(x => x.EffectiveTo, today.AddDays(-1))
            .UpdateAsync();

        var update = await _client.PutAsJsonAsync($"/api/auth/users/{employeeId}", new
        {
            workSchedule = Weekdays("09:00", "15:00")
        });

        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var todayEntries = await db.WorkScheduleEntries
            .Where(x => x.UserId == employeeId && x.EffectiveFrom == today)
            .ToListAsync();
        Assert.Equal(5, todayEntries.Count);
        Assert.All(todayEntries, entry =>
        {
            Assert.Null(entry.EffectiveTo);
            Assert.Equal(new TimeOnly(9, 0), entry.StartTime);
        });
    }

    [Fact]
    public async Task Employee_schedule_can_be_updated_repeatedly_on_creation_day_and_history_is_current()
    {
        var adminToken = await GetAdminTokenAsync();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        var initialSchedule = Weekdays("08:00", "16:00");
        var createResponse = await _client.PostAsJsonAsync("/api/auth/users", new
        {
            fullName = "Same-day schedule test",
            email = $"same-day-schedule-{Guid.NewGuid():N}@example.com",
            password = "test-password-long",
            role = "employee",
            workSchedule = initialSchedule
        });

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var employeeId = (await createResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();
        var firstUpdate = await _client.PutAsJsonAsync($"/api/auth/users/{employeeId}", new
        {
            workSchedule = Weekdays("08:00", "14:00")
        });
        var secondUpdate = await _client.PutAsJsonAsync($"/api/auth/users/{employeeId}", new
        {
            workSchedule = Weekdays("09:00", "15:00")
        });

        Assert.Equal(HttpStatusCode.OK, firstUpdate.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondUpdate.StatusCode);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var todayEntries = await db.WorkScheduleEntries
            .Where(x => x.UserId == employeeId && x.EffectiveFrom == today)
            .ToListAsync();
        Assert.Equal(5, todayEntries.Count);
        Assert.All(todayEntries, entry =>
        {
            Assert.Equal(new TimeOnly(9, 0), entry.StartTime);
            Assert.Equal(new TimeOnly(15, 0), entry.EndTime);
        });

        var historyResponse = await _client.GetAsync(
            $"/api/employees/{employeeId}/schedule-history");
        Assert.Equal(HttpStatusCode.OK, historyResponse.StatusCode);
        var history = await historyResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement[]>();
        var change = Assert.Single(history!);
        Assert.Equal(today.ToString("yyyy-MM-dd"),
            change.GetProperty("effectiveFrom").GetString());
        using var previousSchedule = System.Text.Json.JsonDocument.Parse(
            change.GetProperty("previousScheduleJson").GetString()!);
        Assert.Equal(5, previousSchedule.RootElement.GetArrayLength());
        Assert.Contains(previousSchedule.RootElement.EnumerateArray(), day =>
            day.GetProperty("day").GetInt32() == (int)DayOfWeek.Monday
            && day.GetProperty("from").GetString() == "08:00"
            && day.GetProperty("to").GetString() == "16:00");
        using var newSchedule = System.Text.Json.JsonDocument.Parse(
            change.GetProperty("newScheduleJson").GetString()!);
        Assert.Equal("09:00", newSchedule.RootElement.GetProperty("Monday")
            .GetProperty("From").GetString());
    }

    [Fact]
    public async Task Create_and_update_user_persist_employment_type_and_profile_fields()
    {
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await GetAdminTokenAsync());
        var originalEmail = $"part-time-{Guid.NewGuid():N}@example.com";
        var createResponse = await _client.PostAsJsonAsync("/api/auth/users", new
        {
            fullName = "Part-time employee",
            email = originalEmail,
            password = "test-password-long",
            role = "employee",
            employmentType = EmploymentType.PartTime,
            workSchedule = Weekdays("08:00", "12:00")
        });

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var employeeId = (await createResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();
        using (var createdScope = _factory.Services.CreateScope())
        {
            var db = createdScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var createdUser = await db.Users.FirstAsync(x => x.Id == employeeId);
            Assert.Equal(EmploymentType.PartTime, createdUser.EmploymentType);
        }

        var updatedEmail = $"updated-part-time-{Guid.NewGuid():N}@example.com";
        var updateResponse = await _client.PutAsJsonAsync($"/api/auth/users/{employeeId}", new
        {
            name = "Updated part-time employee",
            email = updatedEmail,
            employmentType = EmploymentType.FullTime
        });
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);

        using var updatedScope = _factory.Services.CreateScope();
        var updatedDb = updatedScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var updatedUser = await updatedDb.Users.FirstAsync(x => x.Id == employeeId);
        Assert.Equal("Updated part-time employee", updatedUser.FullName);
        Assert.Equal(updatedEmail, updatedUser.Email);
        Assert.Equal(EmploymentType.FullTime, updatedUser.EmploymentType);
    }

    [Fact]
    public async Task Update_with_invalid_schedule_returns_400_and_changes_nothing()
    {
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await GetAdminTokenAsync());
        var createResponse = await _client.PostAsJsonAsync("/api/auth/users", new
        {
            fullName = "Before",
            email = $"invalid-update-{Guid.NewGuid():N}@example.com",
            password = "test-password-long",
            role = "employee",
            workSchedule = Weekdays("08:00", "16:00")
        });
        var employeeId = (await createResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();

        var updateResponse = await _client.PutAsJsonAsync($"/api/auth/users/{employeeId}", new
        {
            name = "After",
            workSchedule = Weekdays("16:00", "08:00")
        });

        Assert.Equal(HttpStatusCode.BadRequest, updateResponse.StatusCode);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal("Before", (await db.Users.FirstAsync(x => x.Id == employeeId)).FullName);
        Assert.All(await db.WorkScheduleEntries.Where(x => x.UserId == employeeId).ToListAsync(),
            entry => Assert.Equal(new TimeOnly(8, 0), entry.StartTime));
    }

    [Fact]
    public async Task Schedule_change_preserves_accrued_hours_and_reprices_future_leave()
    {
        var adminToken = await GetAdminTokenAsync();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var periodStart = new DateOnly(today.Year, 9, 1);
        var periodEnd = new DateOnly(today.Year + 1, 8, 31);
        var usageEnd = new DateOnly(today.Year + 1, 12, 31);
        User employee;
        HolidayBalance account;
        string employeeToken;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            employee = new User
            {
                FullName = "Schedule change employee",
                Email = $"schedule-{Guid.NewGuid():N}@example.com",
                PasswordHash = "unused",
                Role = "employee"
            };
            await db.InsertAsync(employee);
            employeeToken = scope.ServiceProvider.GetRequiredService<ITokenService>()
                .GenerateToken(employee);
            account = new HolidayBalance
            {
                UserId = employee.Id,
                AccountType = HolidayAccountType.Weeks1To5,
                EarningYear = today.Year,
                EarningPeriodStart = periodStart,
                EarningPeriodEnd = periodEnd,
                UsagePeriodStart = periodStart,
                UsagePeriodEnd = usageEnd,
                EarnedHours = 80
            };
            await db.InsertAsync(account);
            foreach (var item in Weekdays("08:00", "16:00"))
            {
                await db.InsertAsync(new WorkScheduleEntry
                {
                    UserId = employee.Id,
                    DayOfWeek = item.Key,
                    StartTime = TimeOnly.Parse(item.Value.From),
                    EndTime = TimeOnly.Parse(item.Value.To),
                    EffectiveFrom = today.AddDays(-1)
                });
            }
        }

        var pendingDate = today.AddMonths(1);
        while (pendingDate.DayOfWeek is not DayOfWeek.Monday
            and not DayOfWeek.Tuesday
            and not DayOfWeek.Wednesday)
            pendingDate = pendingDate.AddDays(1);
        var approvedDate = pendingDate.AddDays(7);
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", employeeToken);
        var pendingResponse = await _client.PostAsJsonAsync("/api/leave-requests", new
        {
            accountId = account.Id,
            startDate = pendingDate,
            endDate = pendingDate,
            requestedDays = 1,
            requestedHours = 0
        });
        var approvedResponse = await _client.PostAsJsonAsync("/api/leave-requests", new
        {
            accountId = account.Id,
            startDate = approvedDate,
            endDate = approvedDate,
            requestedDays = 1,
            requestedHours = 0
        });
        Assert.Equal(HttpStatusCode.Created, pendingResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Created, approvedResponse.StatusCode);
        var pendingId = (await pendingResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();
        var approvedId = (await approvedResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _factory.TokenForAccountant());
        var approvalResponse = await _client.PostAsync($"/api/leave-requests/{approvedId}/approve", null);
        Assert.Equal(HttpStatusCode.OK, approvalResponse.StatusCode);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        using (var preChangeScope = _factory.Services.CreateScope())
        {
            var preChangeDb = preChangeScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var currentBalance = await preChangeDb.HolidayBalances.FirstAsync(x => x.Id == account.Id);
            currentBalance.EarnedHours = 80m;
            currentBalance.UsedHours = 8m;
            await preChangeDb.UpdateAsync(currentBalance);
            var storedBalance = await preChangeDb.HolidayBalances.FirstAsync(x => x.Id == account.Id);
            Assert.Equal(80m, storedBalance.EarnedHours);
            Assert.Equal(8m, storedBalance.UsedHours);
        }

        var update = await _client.PutAsJsonAsync($"/api/auth/users/{employee.Id}", new
        {
            workSchedule = new Dictionary<DayOfWeek, DailyScheduleDto>
            {
                [DayOfWeek.Monday] = new() { From = "08:00", To = "12:00" },
                [DayOfWeek.Tuesday] = new() { From = "08:00", To = "12:00" },
                [DayOfWeek.Wednesday] = new() { From = "08:00", To = "12:00" }
            }
        });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);

        using (var convertedScope = _factory.Services.CreateScope())
        {
            var convertedDb = convertedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var convertedAccount = await convertedDb.HolidayBalances.FirstAsync(x => x.Id == account.Id);
            Assert.Equal(40m, convertedAccount.EarnedHours);
            Assert.Equal(4m, convertedAccount.UsedHours);
            Assert.Equal(36m,
                convertedAccount.EarnedHours - convertedAccount.UsedHours - convertedAccount.TransferredHours);
            var pendingRequest = await convertedDb.LeaveRequests.FirstAsync(x => x.Id == pendingId);
            var approvedRequest = await convertedDb.LeaveRequests.FirstAsync(x => x.Id == approvedId);
            Assert.Equal(4m, pendingRequest.RequestedHours);
            Assert.Equal(4m, approvedRequest.RequestedHours);
            Assert.Contains(await convertedDb.HolidayTransactions
                    .Where(x => x.LeaveRequestId == approvedId
                        && x.TransactionType == HolidayTransactionType.Adjustment)
                    .ToListAsync(),
                x => x.Units == -4m);
        }

        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", employeeToken);
        var monday = pendingDate.AddDays(14);
        var requestResponse = await _client.PostAsJsonAsync("/api/leave-requests", new
        {
            accountId = account.Id,
            startDate = monday,
            endDate = monday.AddDays(4),
            requestedDays = 1,
            requestedHours = 1
        });

        Assert.Equal(HttpStatusCode.Created, requestResponse.StatusCode);
        var request = await requestResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal(12m, request.GetProperty("requestedHours").GetDecimal());
        Assert.Equal(3m, request.GetProperty("requestedDays").GetDecimal());
        using var updatedScope = _factory.Services.CreateScope();
        var updatedAccount = await updatedScope.ServiceProvider
            .GetRequiredService<AppDbContext>().HolidayBalances.FirstAsync(x => x.Id == account.Id);
        Assert.True(updatedAccount.EarnedHours >= 20m);

        var outsideUsagePeriod = await _client.PostAsJsonAsync("/api/leave-requests", new
        {
            accountId = account.Id,
            startDate = usageEnd.AddDays(1),
            endDate = usageEnd.AddDays(1),
            requestedDays = 1,
            requestedHours = 1
        });
        Assert.Equal(HttpStatusCode.Conflict, outsideUsagePeriod.StatusCode);
    }

    [Fact]
    public async Task Concurrent_approval_waits_for_schedule_conversion_and_keeps_deduction()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var adminToken = await GetAdminTokenAsync();
        User employee;
        HolidayBalance account;
        LeaveRequest request;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            employee = new User
            {
                FullName = "Concurrent approval employee",
                Email = $"concurrent-approval-{Guid.NewGuid():N}@example.com",
                PasswordHash = "unused",
                Role = "employee"
            };
            await db.InsertAsync(employee);
            account = HolidayBalancePeriods.ForDate(
                employee.Id, HolidayAccountType.Weeks1To5, today);
            account.EarnedHours = 80m;
            await db.InsertAsync(account);
            foreach (var item in Weekdays("08:00", "16:00"))
            {
                await db.InsertAsync(new WorkScheduleEntry
                {
                    UserId = employee.Id,
                    DayOfWeek = item.Key,
                    StartTime = TimeOnly.Parse(item.Value.From),
                    EndTime = TimeOnly.Parse(item.Value.To),
                    EffectiveFrom = today.AddDays(-1)
                });
            }

            var leaveDate = today.AddMonths(2);
            leaveDate = leaveDate.AddDays(
                ((int)DayOfWeek.Monday - (int)leaveDate.DayOfWeek + 7) % 7);
            request = new LeaveRequest
            {
                UserId = employee.Id,
                AccountType = HolidayAccountType.Weeks1To5,
                RequestType = LeaveRequestType.Holiday,
                StartDate = leaveDate,
                EndDate = leaveDate,
                RequestedDays = 1m,
                RequestedHours = 8m,
                Status = LeaveRequestStatus.Pending
            };
            await db.InsertAsync(request);
        }

        using var lockScope = _factory.Services.CreateScope();
        var lockDb = lockScope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var blocker = await lockDb.BeginTransactionAsync();
        await lockDb.LockUserForUpdateAsync(employee.Id);

        // Only the accountant approves; the admin changes the schedule at the same time.
        var accountantClient = _factory.CreateClient();
        accountantClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _factory.TokenForAccountant());
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", adminToken);
        var approvalTask = accountantClient.PostAsync(
            $"/api/leave-requests/{request.Id}/approve", null);
        var scheduleTask = _client.PutAsJsonAsync($"/api/auth/users/{employee.Id}", new
        {
            workSchedule = new Dictionary<DayOfWeek, DailyScheduleDto>
            {
                [DayOfWeek.Monday] = new() { From = "08:00", To = "12:00" },
                [DayOfWeek.Tuesday] = new() { From = "08:00", To = "12:00" },
                [DayOfWeek.Wednesday] = new() { From = "08:00", To = "12:00" }
            }
        });

        await Task.Delay(250);
        var approvalWaitedForUserLock = !approvalTask.IsCompleted;
        await blocker.CommitAsync();

        using var approvalResponse = await approvalTask;
        using var scheduleResponse = await scheduleTask;
        Assert.True(approvalWaitedForUserLock,
            "Approval must serialize with schedule conversion using the employee row lock.");
        Assert.Equal(HttpStatusCode.OK, approvalResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, scheduleResponse.StatusCode);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var finalAccount = await verifyDb.HolidayBalances.FirstAsync(x => x.Id == account.Id);
        var finalRequest = await verifyDb.LeaveRequests.FirstAsync(x => x.Id == request.Id);
        Assert.Equal(40m, finalAccount.EarnedHours);
        Assert.Equal(4m, finalAccount.UsedHours);
        Assert.Equal(36m,
            finalAccount.EarnedHours - finalAccount.UsedHours - finalAccount.TransferredHours);
        Assert.Equal(4m, finalRequest.RequestedHours);
        Assert.Equal(LeaveRequestStatus.Approved, finalRequest.Status);
    }

    [Fact]
    public async Task Parallel_accrual_calls_for_a_new_employee_do_not_fail_or_double_count()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var employee = new User
        {
            FullName = "Parallel accrual employee",
            Email = $"parallel-accrual-{Guid.NewGuid():N}@example.com",
            PasswordHash = "unused",
            Role = "employee",
            EmploymentStartDate = new DateOnly(2024, 3, 1)
        };
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.InsertAsync(employee);
            foreach (var item in Weekdays("08:00", "16:00"))
                await db.InsertAsync(new WorkScheduleEntry
                {
                    UserId = employee.Id,
                    DayOfWeek = item.Key,
                    StartTime = TimeOnly.Parse(item.Value.From),
                    EndTime = TimeOnly.Parse(item.Value.To),
                    EffectiveFrom = employee.EmploymentStartDate
                });
        }

        // Same situation as the first page load: several requests create the accruals at the same time.
        async Task EnsureInOwnScopeAsync()
        {
            using var scope = _factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IHolidayService>()
                .EnsureAccrualsAsync(employee.Id, today);
        }
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => EnsureInOwnScopeAsync()));

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var balances = await verifyDb.HolidayBalances.Where(x => x.UserId == employee.Id).ToListAsync();
        Assert.NotEmpty(balances);
        foreach (var balance in balances)
        {
            // Invariant: the balance holds exactly the sum of its monthly accruals.
            var accrued = await verifyDb.MonthlyAccruals
                .Where(x => x.HolidayBalanceId == balance.Id)
                .SumAsync(x => x.EarnedHours);
            Assert.Equal(accrued, balance.EarnedHours);
        }
    }

    [Fact]
    public async Task Approval_and_cancellation_use_the_selected_period_when_two_periods_overlap()
    {
        // Weeks 1-5 periods overlap from September to December: in October of year Y+1
        // both the current period (earned from Y) and the next one (earned from Y+1) are usable.
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var currentYear = today.Month >= 9 ? today.Year : today.Year - 1;
        var employee = await CreateEmployeeHiredOnAsync(new DateOnly(currentYear, 9, 1));
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var holidays = scope.ServiceProvider.GetRequiredService<IHolidayService>();
        await holidays.EnsureAccrualsAsync(employee.Id, today);
        // The next period already exists, as after an approved transfer.
        var selected = HolidayBalancePeriods.ForDate(
            employee.Id, HolidayAccountType.Weeks1To5, new DateOnly(currentYear + 1, 9, 1));
        selected.EarnedHours = 80m;
        await db.InsertAsync(selected);
        var monday = new DateOnly(currentYear + 1, 10, 1);
        while (monday.DayOfWeek != DayOfWeek.Monday) monday = monday.AddDays(1);

        var request = await holidays.CreateHolidayAsync(employee.Id, selected.Id, monday, monday.AddDays(1));
        await holidays.ApproveAsync(request.Id, employee.Id);
        Assert.Equal(16m, await UsedHoursAsync(db, employee.Id, currentYear + 1));
        Assert.Equal(0m, await UsedHoursAsync(db, employee.Id, currentYear));

        var cancellation = await holidays.CreateCancellationAsync(employee.Id, request.Id);
        await holidays.ApproveAsync(cancellation.Id, employee.Id);
        Assert.Equal(0m, await UsedHoursAsync(db, employee.Id, currentYear + 1));
        Assert.Equal(0m, await UsedHoursAsync(db, employee.Id, currentYear));
    }

    [Fact]
    public async Task Future_balance_does_not_list_expired_periods()
    {
        // The 2025 Weeks 1-5 period can be used only until 31 December 2026.
        var employee = await CreateEmployeeHiredOnAsync(new DateOnly(2025, 9, 1));
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var date = DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(1);
        Assert.True(date > new DateOnly(2026, 12, 31));
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            scope.ServiceProvider.GetRequiredService<ITokenService>().GenerateToken(employee));

        var response = await _client.GetAsync($"/api/holiday-accounts/future-balance?date={date:yyyy-MM-dd}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var expired = await db.HolidayBalances.FirstAsync(x => x.UserId == employee.Id
            && x.AccountType == HolidayAccountType.Weeks1To5 && x.EarningYear == 2025);
        var accounts = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement[]>();
        Assert.DoesNotContain(accounts!, x => x.GetProperty("id").GetGuid() == expired.Id);
    }

    [Fact]
    public async Task Future_balance_projects_periods_after_1_january_and_1_september()
    {
        // Hired at the start of the current Weeks 1-5 period (year Y); forecast on 15 October Y+1.
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var y = today.Month >= 9 ? today.Year : today.Year - 1;
        var employee = await CreateEmployeeHiredOnAsync(new DateOnly(y, 9, 1));
        var date = new DateOnly(y + 1, 10, 15);

        var accounts = await GetFutureBalanceAsync(employee, date);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var weeksMonth = await MonthlyAccrualAsync(db, employee.Id, HolidayAccountType.Weeks1To5, y);
        var week6Month = await MonthlyAccrualAsync(db, employee.Id, HolidayAccountType.Week6, y);
        // Next Weeks 1-5 period (from 1 Sep Y+1): September and October, already usable.
        var nextWeeks = Account(accounts, "Weeks 1–5", new DateOnly(y + 1, 9, 1));
        Assert.Equal(2 * weeksMonth, nextWeeks.GetProperty("accruedHours").GetDecimal());
        Assert.True(nextWeeks.GetProperty("isUsable").GetBoolean());
        // Week 6 earned from 1 Jan Y+1: ten months, usable only from 1 May Y+2.
        var nextWeek6 = Account(accounts, "Week 6", new DateOnly(y + 2, 5, 1));
        Assert.Equal(10 * week6Month, nextWeek6.GetProperty("accruedHours").GetDecimal());
        Assert.False(nextWeek6.GetProperty("isUsable").GetBoolean());
        // Week 6 earned in Y is usable on that date.
        Assert.True(Account(accounts, "Week 6", new DateOnly(y + 1, 5, 1)).GetProperty("isUsable").GetBoolean());
    }

    [Fact]
    public async Task Future_balance_deducts_an_approved_holiday_only_from_its_period_and_restores_it_once()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var y = today.Month >= 9 ? today.Year : today.Year - 1;
        var employee = await CreateEmployeeHiredOnAsync(new DateOnly(y, 9, 1));
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var holidays = scope.ServiceProvider.GetRequiredService<IHolidayService>();
        await holidays.EnsureAccrualsAsync(employee.Id, today);
        var next = HolidayBalancePeriods.ForDate(
            employee.Id, HolidayAccountType.Weeks1To5, new DateOnly(y + 1, 9, 1));
        next.EarnedHours = 80m;
        await db.InsertAsync(next);
        var monday = new DateOnly(y + 1, 10, 1);
        while (monday.DayOfWeek != DayOfWeek.Monday) monday = monday.AddDays(1);
        var request = await holidays.CreateHolidayAsync(employee.Id, next.Id, monday, monday.AddDays(1));
        await holidays.ApproveAsync(request.Id, employee.Id);
        var date = new DateOnly(y + 1, 11, 30);

        // Both periods are usable on that date, but the 16 hours belong only to the selected one.
        var accounts = await GetFutureBalanceAsync(employee, date);
        Assert.Equal(16m, Account(accounts, "Weeks 1–5", next.UsagePeriodStart).GetProperty("usedHours").GetDecimal());
        Assert.Equal(16m, accounts.Sum(x => x.GetProperty("usedHours").GetDecimal()));

        var cancellation = await holidays.CreateCancellationAsync(employee.Id, request.Id);
        await holidays.ApproveAsync(cancellation.Id, employee.Id);
        accounts = await GetFutureBalanceAsync(employee, date);
        Assert.Equal(0m, accounts.Sum(x => x.GetProperty("usedHours").GetDecimal()));
    }

    [Fact]
    public async Task Future_balance_forecast_does_not_write_accruals_or_change_balances()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var employee = await CreateEmployeeHiredOnAsync(new DateOnly(today.Year - 1, 9, 1));
        // First call accrues up to today; the second one only forecasts.
        await GetFutureBalanceAsync(employee, today);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        async Task<(int Accruals, int Balances, decimal Earned)> SnapshotAsync()
        {
            var balances = await db.HolidayBalances.Where(x => x.UserId == employee.Id).ToListAsync();
            var ids = balances.Select(x => x.Id).ToList();
            var accruals = await db.MonthlyAccruals.CountAsync(x => ids.Contains(x.HolidayBalanceId));
            return (accruals, balances.Count, balances.Sum(x => x.EarnedHours));
        }
        var before = await SnapshotAsync();

        await GetFutureBalanceAsync(employee, today.AddYears(2));

        Assert.Equal(before, await SnapshotAsync());
    }

    private async Task<System.Text.Json.JsonElement[]> GetFutureBalanceAsync(User employee, DateOnly date)
    {
        using var scope = _factory.Services.CreateScope();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            scope.ServiceProvider.GetRequiredService<ITokenService>().GenerateToken(employee));
        var response = await _client.GetAsync($"/api/holiday-accounts/future-balance?date={date:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement[]>())!;
    }

    private static System.Text.Json.JsonElement Account(
        System.Text.Json.JsonElement[] accounts, string name, DateOnly usableFrom)
        => Assert.Single(accounts, x => x.GetProperty("name").GetString() == name
            && x.GetProperty("usableFrom").GetString() == usableFrom.ToString("yyyy-MM-dd"));

    private static async Task<decimal> MonthlyAccrualAsync(
        AppDbContext db, Guid userId, HolidayAccountType type, int earningYear)
    {
        var balance = await db.HolidayBalances.FirstAsync(x => x.UserId == userId
            && x.AccountType == type && x.EarningYear == earningYear);
        // A full month in the middle of the period (no partial first month).
        return (await db.MonthlyAccruals.Where(x => x.HolidayBalanceId == balance.Id)
            .OrderByDescending(x => x.AccrualMonth).FirstAsync()).EarnedHours;
    }

    private async Task<User> CreateEmployeeHiredOnAsync(DateOnly hired)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var employee = new User
        {
            FullName = "Period choice employee",
            Email = $"period-choice-{Guid.NewGuid():N}@example.com",
            PasswordHash = "unused",
            Role = "employee",
            EmploymentStartDate = hired
        };
        await db.InsertAsync(employee);
        foreach (var item in Weekdays("08:00", "16:00"))
            await db.InsertAsync(new WorkScheduleEntry
            {
                UserId = employee.Id,
                DayOfWeek = item.Key,
                StartTime = TimeOnly.Parse(item.Value.From),
                EndTime = TimeOnly.Parse(item.Value.To),
                EffectiveFrom = hired
            });
        return employee;
    }

    private static async Task<decimal> UsedHoursAsync(AppDbContext db, Guid userId, int earningYear)
        => (await db.HolidayBalances.FirstAsync(x => x.UserId == userId
            && x.AccountType == HolidayAccountType.Weeks1To5 && x.EarningYear == earningYear)).UsedHours;

    [Fact]
    public async Task Holiday_accounts_include_the_last_usable_day_of_each_period()
    {
        var employee = await CreateEmployeeHiredOnAsync(new DateOnly(2024, 1, 1));
        using var scope = _factory.Services.CreateScope();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            scope.ServiceProvider.GetRequiredService<ITokenService>().GenerateToken(employee));

        var response = await _client.GetAsync($"/api/employees/{employee.Id}/holiday-accounts");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var accounts = (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement[]>())!;
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var balances = await db.HolidayBalances.Where(x => x.UserId == employee.Id).ToListAsync();
        // The client uses this date to hide expired periods from its lists.
        Assert.All(accounts, account => Assert.Equal(
            balances.Single(x => x.Id == account.GetProperty("id").GetGuid()).UsagePeriodEnd.ToString("yyyy-MM-dd"),
            account.GetProperty("usableUntil").GetString()));
    }

    [Fact]
    public async Task Transfer_from_a_period_whose_usage_has_ended_returns_conflict()
    {
        var employee = await CreateEmployeeHiredOnAsync(new DateOnly(2024, 1, 1));
        using var scope = _factory.Services.CreateScope();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            scope.ServiceProvider.GetRequiredService<ITokenService>().GenerateToken(employee));
        // Loading the accounts creates the periods since 2024, some already expired.
        var accounts = await _client.GetAsync($"/api/employees/{employee.Id}/holiday-accounts");
        Assert.Equal(HttpStatusCode.OK, accounts.StatusCode);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var expired = await db.HolidayBalances.FirstAsync(x => x.UserId == employee.Id
            && x.AccountType == HolidayAccountType.Weeks1To5 && x.UsagePeriodEnd < today);

        var response = await _client.PostAsJsonAsync("/api/leave-requests/transfer", new
        {
            accountId = expired.Id,
            hours = 7.4m,
            writtenAgreement = true
        });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.False(await db.LeaveRequests.AnyAsync(x =>
            x.UserId == employee.Id && x.RequestType == LeaveRequestType.Transfer));
    }

    [Fact]
    public async Task Approved_transfer_is_debited_from_current_period_and_credited_to_next_period()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var periodStart = new DateOnly(today.Year, 9, 1);
        var periodEnd = new DateOnly(today.Year + 1, 8, 31);
        var usageEnd = new DateOnly(today.Year + 1, 12, 31);
        User employee;
        HolidayBalance currentBalance;
        string employeeToken;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            employee = new User
            {
                FullName = "Transfer test employee",
                Email = $"transfer-{Guid.NewGuid():N}@example.com",
                PasswordHash = "unused",
                Role = "employee",
                EmploymentStartDate = periodStart
            };
            await db.InsertAsync(employee);
            employeeToken = scope.ServiceProvider.GetRequiredService<ITokenService>()
                .GenerateToken(employee);
            currentBalance = new HolidayBalance
            {
                UserId = employee.Id,
                AccountType = HolidayAccountType.Weeks1To5,
                EarningYear = today.Year,
                EarningPeriodStart = periodStart,
                EarningPeriodEnd = periodEnd,
                UsagePeriodStart = periodStart,
                UsagePeriodEnd = usageEnd,
                EarnedHours = 32
            };
            await db.InsertAsync(currentBalance);
            foreach (var item in Weekdays("08:00", "16:00"))
            {
                await db.InsertAsync(new WorkScheduleEntry
                {
                    UserId = employee.Id,
                    DayOfWeek = item.Key,
                    StartTime = TimeOnly.Parse(item.Value.From),
                    EndTime = TimeOnly.Parse(item.Value.To),
                    EffectiveFrom = periodStart
                });
            }
        }

        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", employeeToken);
        var transferResponse = await _client.PostAsJsonAsync("/api/leave-requests/transfer", new
        {
            accountId = currentBalance.Id,
            hours = 16m,
            writtenAgreement = true
        });
        Assert.Equal(HttpStatusCode.Created, transferResponse.StatusCode);
        var transferId = (await transferResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();

        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _factory.TokenForAccountant());
        var approvalResponse = await _client.PostAsync(
            $"/api/leave-requests/{transferId}/approve", null);
        Assert.Equal(HttpStatusCode.OK, approvalResponse.StatusCode);

        using var updatedScope = _factory.Services.CreateScope();
        var updatedDb = updatedScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var updatedCurrent = await updatedDb.HolidayBalances.FirstAsync(x => x.Id == currentBalance.Id);
        var nextBalance = await updatedDb.HolidayBalances.FirstOrDefaultAsync(x =>
            x.UserId == employee.Id
            && x.AccountType == HolidayAccountType.Weeks1To5
            && x.EarningYear == today.Year + 1);
        Assert.Equal(16m, updatedCurrent.TransferredHours);
        Assert.NotNull(nextBalance);
        Assert.Equal(16m, nextBalance!.EarnedHours);
        var transferTransactions = await updatedDb.HolidayTransactions
            .Where(x => x.LeaveRequestId == transferId
                && x.TransactionType == HolidayTransactionType.Transfer)
            .ToListAsync();
        Assert.Equal(2, transferTransactions.Count);
        Assert.Contains(transferTransactions, x => x.HolidayBalanceId == currentBalance.Id);
        Assert.Contains(transferTransactions, x => x.HolidayBalanceId == nextBalance.Id);
    }

    [Fact]
    public async Task Total_transfers_cannot_exceed_five_workdays_including_pending_and_approved()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var periodStart = new DateOnly(today.Year, 9, 1);
        var periodEnd = new DateOnly(today.Year + 1, 8, 31);
        var usageEnd = new DateOnly(today.Year + 1, 12, 31);
        User employee;
        HolidayBalance account;
        string employeeToken;
        var schedule = Weekdays("08:00", "15:24");

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            employee = new User
            {
                FullName = "Transfer cap employee",
                Email = $"transfer-cap-{Guid.NewGuid():N}@example.com",
                PasswordHash = "unused",
                Role = "employee",
                EmploymentStartDate = periodStart
            };
            await db.InsertAsync(employee);
            employeeToken = scope.ServiceProvider.GetRequiredService<ITokenService>()
                .GenerateToken(employee);
            account = new HolidayBalance
            {
                UserId = employee.Id,
                AccountType = HolidayAccountType.Weeks1To5,
                EarningYear = today.Year,
                EarningPeriodStart = periodStart,
                EarningPeriodEnd = periodEnd,
                UsagePeriodStart = periodStart,
                UsagePeriodEnd = usageEnd,
                EarnedHours = 80
            };
            await db.InsertAsync(account);
            foreach (var item in schedule)
            {
                await db.InsertAsync(new WorkScheduleEntry
                {
                    UserId = employee.Id,
                    DayOfWeek = item.Key,
                    StartTime = TimeOnly.Parse(item.Value.From),
                    EndTime = TimeOnly.Parse(item.Value.To),
                    EffectiveFrom = periodStart
                });
            }
        }

        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", employeeToken);
        var firstTransfer = await _client.PostAsJsonAsync("/api/leave-requests/transfer", new
        {
            accountId = account.Id,
            hours = 20m,
            writtenAgreement = true
        });
        Assert.Equal(HttpStatusCode.Created, firstTransfer.StatusCode);

        var overLimitWhilePending = await _client.PostAsJsonAsync("/api/leave-requests/transfer", new
        {
            accountId = account.Id,
            hours = 18m,
            writtenAgreement = true
        });
        Assert.Equal(HttpStatusCode.BadRequest, overLimitWhilePending.StatusCode);

        var transferId = (await firstTransfer.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("id").GetGuid();
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _factory.TokenForAccountant());
        var approval = await _client.PostAsync($"/api/leave-requests/{transferId}/approve", null);
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);

        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", employeeToken);
        var overLimitAfterApproval = await _client.PostAsJsonAsync("/api/leave-requests/transfer", new
        {
            accountId = account.Id,
            hours = 18m,
            writtenAgreement = true
        });
        Assert.Equal(HttpStatusCode.BadRequest, overLimitAfterApproval.StatusCode);
    }

    [Fact]
    public async Task Pending_leave_cannot_make_combined_balance_negative_by_august_31()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var periodStart = new DateOnly(today.Year, 9, 1);
        var earningEnd = new DateOnly(today.Year + 1, 8, 31);
        var usageEnd = new DateOnly(today.Year + 1, 12, 31);
        User employee;
        HolidayBalance[] accounts;
        string employeeToken;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            employee = new User
            {
                FullName = "Debt limit employee",
                Email = $"debt-{Guid.NewGuid():N}@example.com",
                PasswordHash = "unused",
                Role = "employee",
                EmploymentStartDate = earningEnd.AddDays(1)
            };
            await db.InsertAsync(employee);
            employeeToken = scope.ServiceProvider.GetRequiredService<ITokenService>()
                .GenerateToken(employee);
            accounts = new[]
            {
                new HolidayBalance
                {
                    UserId = employee.Id,
                    AccountType = HolidayAccountType.Weeks1To5,
                    EarningYear = today.Year,
                    EarningPeriodStart = periodStart,
                    EarningPeriodEnd = earningEnd,
                    UsagePeriodStart = periodStart,
                    UsagePeriodEnd = usageEnd,
                    EarnedHours = 8
                },
                new HolidayBalance
                {
                    UserId = employee.Id,
                    AccountType = HolidayAccountType.Week6,
                    EarningYear = today.Year,
                    EarningPeriodStart = periodStart,
                    EarningPeriodEnd = earningEnd,
                    UsagePeriodStart = periodStart,
                    UsagePeriodEnd = usageEnd
                }
            };
            foreach (var account in accounts)
                await db.InsertAsync(account);
            foreach (var day in new[]
                     {
                         DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday,
                         DayOfWeek.Thursday, DayOfWeek.Friday
                     })
            {
                await db.InsertAsync(new WorkScheduleEntry
                {
                    UserId = employee.Id,
                    DayOfWeek = day,
                    StartTime = new TimeOnly(8, 0),
                    EndTime = new TimeOnly(16, 0),
                    EffectiveFrom = today
                });
            }
        }

        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", employeeToken);
        var monday = today.AddMonths(1);
        monday = monday.AddDays(((int)DayOfWeek.Monday - (int)monday.DayOfWeek + 7) % 7);
        if (monday <= today)
            monday = monday.AddDays(7);
        var firstRequest = await _client.PostAsJsonAsync("/api/leave-requests", new
        {
            accountId = accounts[0].Id,
            startDate = monday,
            endDate = monday,
            requestedDays = 1,
            requestedHours = 1
        });
        Assert.Equal(HttpStatusCode.Created, firstRequest.StatusCode);

        var secondRequest = await _client.PostAsJsonAsync("/api/leave-requests", new
        {
            accountId = accounts[1].Id,
            startDate = monday.AddDays(1),
            endDate = monday.AddDays(1),
            requestedDays = 1,
            requestedHours = 1
        });
        Assert.Equal(HttpStatusCode.Conflict, secondRequest.StatusCode);
    }

    [Fact]
    public async Task Cancellation_is_rejected_after_start_and_cannot_be_approved_later()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        User employee;
        HolidayBalance account;
        LeaveRequest pastHoliday;
        LeaveRequest futureHoliday;
        string employeeToken;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            employee = new User
            {
                FullName = "Cancellation test employee",
                Email = $"cancel-{Guid.NewGuid():N}@example.com",
                PasswordHash = "unused",
                Role = "employee",
                EmploymentStartDate = today.AddYears(-1)
            };
            await db.InsertAsync(employee);
            employeeToken = scope.ServiceProvider.GetRequiredService<ITokenService>()
                .GenerateToken(employee);
            account = new HolidayBalance
            {
                UserId = employee.Id,
                AccountType = HolidayAccountType.Weeks1To5,
                EarningYear = today.Year,
                EarningPeriodStart = today.AddYears(-1),
                EarningPeriodEnd = today.AddYears(1),
                UsagePeriodStart = today.AddYears(-1),
                UsagePeriodEnd = today.AddYears(1),
                EarnedHours = 40,
                UsedHours = 16
            };
            await db.InsertAsync(account);
            pastHoliday = ApprovedHoliday(employee.Id, today.AddDays(-1));
            futureHoliday = ApprovedHoliday(employee.Id, today.AddDays(1));
            await db.InsertAsync(pastHoliday);
            await db.InsertAsync(futureHoliday);
        }

        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", employeeToken);
        var pastCancellation = await _client.PostAsync(
            $"/api/leave-requests/{pastHoliday.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Conflict, pastCancellation.StatusCode);

        var futureCancellation = await _client.PostAsync(
            $"/api/leave-requests/{futureHoliday.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.Created, futureCancellation.StatusCode);

        LeaveRequest pendingCancellation;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            pendingCancellation = new LeaveRequest
            {
                UserId = employee.Id,
                AccountType = account.AccountType,
                RequestType = LeaveRequestType.Cancellation,
                OriginalRequestId = pastHoliday.Id,
                StartDate = pastHoliday.StartDate,
                EndDate = pastHoliday.EndDate,
                RequestedDays = pastHoliday.RequestedDays,
                RequestedHours = pastHoliday.RequestedHours,
                Status = LeaveRequestStatus.Pending
            };
            await db.InsertAsync(pendingCancellation);
        }

        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _factory.TokenForAccountant());
        var approval = await _client.PostAsync(
            $"/api/leave-requests/{pendingCancellation.Id}/approve", null);
        Assert.Equal(HttpStatusCode.Conflict, approval.StatusCode);

        using var updatedScope = _factory.Services.CreateScope();
        var updatedDb = updatedScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(16m, (await updatedDb.HolidayBalances.FirstAsync(x => x.Id == account.Id)).UsedHours);
        Assert.Equal(LeaveRequestStatus.Approved,
            (await updatedDb.LeaveRequests.FirstAsync(x => x.Id == pastHoliday.Id)).Status);
        Assert.Equal(LeaveRequestStatus.Pending,
            (await updatedDb.LeaveRequests.FirstAsync(x => x.Id == pendingCancellation.Id)).Status);
    }

    private static LeaveRequest ApprovedHoliday(Guid userId, DateOnly date)
        => new()
        {
            UserId = userId,
            AccountType = HolidayAccountType.Weeks1To5,
            RequestType = LeaveRequestType.Holiday,
            StartDate = date,
            EndDate = date,
            RequestedDays = 1,
            RequestedHours = 8,
            Status = LeaveRequestStatus.Approved
        };

    private static Dictionary<DayOfWeek, DailyScheduleDto> Weekdays(string from, string to)
        => new()
        {
            [DayOfWeek.Monday] = new() { From = from, To = to },
            [DayOfWeek.Tuesday] = new() { From = from, To = to },
            [DayOfWeek.Wednesday] = new() { From = from, To = to },
            [DayOfWeek.Thursday] = new() { From = from, To = to },
            [DayOfWeek.Friday] = new() { From = from, To = to }
        };

    [Fact]
    public async Task Parallel_cancellation_requests_for_one_holiday_create_only_one()
    {
        var (employee, _, original) = await SeedHolidayToCancelAsync();
        using var client = _factory.CreateClient();
        using (var scope = _factory.Services.CreateScope())
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                scope.ServiceProvider.GetRequiredService<ITokenService>().GenerateToken(employee));

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            client.PostAsync($"/api/leave-requests/{original.Id}/cancel", null)));

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await verifyDb.LeaveRequests.CountAsync(x => x.OriginalRequestId == original.Id
            && x.RequestType == LeaveRequestType.Cancellation));
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
    }

    [Fact]
    public async Task Second_cancellation_of_a_cancelled_holiday_returns_conflict_and_restores_once()
    {
        var (employee, balance, original) = await SeedHolidayToCancelAsync();
        // Two pending cancellations, as the old race could leave them.
        var cancellations = Enumerable.Range(0, 2).Select(_ => new LeaveRequest
        {
            UserId = employee.Id,
            AccountType = balance.AccountType,
            RequestType = LeaveRequestType.Cancellation,
            OriginalRequestId = original.Id,
            StartDate = original.StartDate,
            EndDate = original.EndDate,
            RequestedDays = 1,
            RequestedHours = 8m
        }).ToArray();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var cancellation in cancellations)
                await db.InsertAsync(cancellation);
        }

        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", await _factory.TokenForAccountant());
        var first = await client.PostAsync($"/api/leave-requests/{cancellations[0].Id}/approve", null);
        var second = await client.PostAsync($"/api/leave-requests/{cancellations[1].Id}/approve", null);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        // 16 used: 8 for this holiday (restored once) and 8 for another holiday that stays deducted.
        Assert.Equal(8m, (await verifyDb.HolidayBalances.FirstAsync(x => x.Id == balance.Id)).UsedHours);
    }

    // An employee with 16 used hours: two approved 8-hour holidays, the first one to cancel.
    private async Task<(User Employee, HolidayBalance Balance, LeaveRequest Original)> SeedHolidayToCancelAsync()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var employee = new User
        {
            FullName = "Cancellation employee",
            Email = $"cancellation-{Guid.NewGuid():N}@example.com",
            PasswordHash = "unused",
            Role = "employee"
        };
        var balance = HolidayBalancePeriods.ForDate(employee.Id, HolidayAccountType.Weeks1To5, today);
        balance.EarnedHours = 80m;
        balance.UsedHours = 16m;
        LeaveRequest Approved(DateOnly date) => new()
        {
            UserId = employee.Id,
            HolidayBalanceId = balance.Id,
            AccountType = HolidayAccountType.Weeks1To5,
            RequestType = LeaveRequestType.Holiday,
            StartDate = date,
            EndDate = date,
            RequestedDays = 1,
            RequestedHours = 8m,
            Status = LeaveRequestStatus.Approved
        };
        var original = Approved(today.AddDays(10));
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.InsertAsync(employee);
        await db.InsertAsync(balance);
        await db.InsertAsync(original);
        await db.InsertAsync(Approved(today.AddDays(20)));
        return (employee, balance, original);
    }

    private async Task<(Guid UserId, string Token, Guid AccountId)> CreateNoticeEmployeeAsync(
        DateOnly employmentStart,
        HolidayAccountType accountType = HolidayAccountType.Weeks1To5)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = new User
        {
            FullName = "Notice validation employee",
            Email = $"notice-{Guid.NewGuid():N}@example.com",
            PasswordHash = "unused",
            Role = "employee",
            EmploymentStartDate = employmentStart
        };
        await db.InsertAsync(user);
        foreach (var day in new[]
                 {
                     DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday,
                     DayOfWeek.Thursday, DayOfWeek.Friday
                 })
        {
            await db.InsertAsync(new WorkScheduleEntry
            {
                UserId = user.Id,
                DayOfWeek = day,
                StartTime = new TimeOnly(8, 0),
                EndTime = new TimeOnly(16, 0),
                EffectiveFrom = employmentStart
            });
        }

        var account = HolidayBalancePeriods.ForDate(user.Id, accountType, employmentStart);
        account.EarnedHours = 1000;
        await db.InsertAsync(account);
        var token = scope.ServiceProvider.GetRequiredService<ITokenService>().GenerateToken(user);
        return (user.Id, token, account.Id);
    }

    private async Task<string> GetAdminTokenAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var admin = await db.Users.FirstOrDefaultAsync(x => x.Role == "admin");
        if (admin == null)
        {
            admin = new User
            {
                FullName = "Admin",
                Email = $"admin-{Guid.NewGuid():N}@example.com",
                PasswordHash = "unused",
                Role = "admin"
            };
            await db.InsertAsync(admin);
        }

        return scope.ServiceProvider.GetRequiredService<ITokenService>().GenerateToken(admin);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
