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

        await holidays.CreateHolidayAsync(employeeId, weeks1To5.Id, new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 1));
        await holidays.CreateHolidayAsync(employeeId, weeks1To5.Id, new DateOnly(2027, 12, 31), new DateOnly(2027, 12, 31));
        await holidays.CreateHolidayAsync(employeeId, week6.Id, new DateOnly(2027, 5, 1), new DateOnly(2027, 5, 3));
        await holidays.CreateHolidayAsync(employeeId, week6.Id, new DateOnly(2028, 4, 28), new DateOnly(2028, 4, 30));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            holidays.CreateHolidayAsync(employeeId, weeks1To5.Id, new DateOnly(2026, 8, 31), new DateOnly(2026, 8, 31)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            holidays.CreateHolidayAsync(employeeId, weeks1To5.Id, new DateOnly(2028, 1, 1), new DateOnly(2028, 1, 1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            holidays.CreateHolidayAsync(employeeId, week6.Id, new DateOnly(2027, 4, 30), new DateOnly(2027, 4, 30)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            holidays.CreateHolidayAsync(employeeId, week6.Id, new DateOnly(2028, 5, 1), new DateOnly(2028, 5, 1)));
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
                EarnedHours = 40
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

        var update = await _client.PutAsJsonAsync($"/api/auth/users/{employee.Id}", new
        {
            workSchedule = Weekdays("08:00", "12:00")
        });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);

        using (var convertedScope = _factory.Services.CreateScope())
        {
            var convertedAccount = await convertedScope.ServiceProvider
                .GetRequiredService<AppDbContext>().HolidayBalances.FirstAsync(x => x.Id == account.Id);
            Assert.Equal(20m, convertedAccount.EarnedHours);
        }

        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", employeeToken);
        var monday = today.AddDays(((int)DayOfWeek.Monday - (int)today.DayOfWeek + 7) % 7);
        if (monday <= today)
            monday = monday.AddDays(7);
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
        Assert.Equal(20m, request.GetProperty("requestedHours").GetDecimal());
        Assert.Equal(5m, request.GetProperty("requestedDays").GetDecimal());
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
            new AuthenticationHeaderValue("Bearer", await GetAdminTokenAsync());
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
            new AuthenticationHeaderValue("Bearer", await GetAdminTokenAsync());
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
        var monday = today.AddDays(((int)DayOfWeek.Monday - (int)today.DayOfWeek + 7) % 7);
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
            new AuthenticationHeaderValue("Bearer", await GetAdminTokenAsync());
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
}
