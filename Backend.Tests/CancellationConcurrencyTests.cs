using System.Net;
using System.Net.Http.Headers;
using Backend.Data;
using Backend.Models;
using LinqToDB;
using LinqToDB.Async;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Backend.Tests;

public class CancellationConcurrencyTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public CancellationConcurrencyTests(ApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Parallel_approvals_of_duplicate_cancellations_restore_original_holiday_only_once()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var employee = new User
        {
            FullName = "Concurrent cancellation employee",
            Email = $"cancellation-race-{Guid.NewGuid():N}@example.com",
            PasswordHash = "unused"
        };
        var balance = HolidayBalancePeriods.ForDate(employee.Id, HolidayAccountType.Weeks1To5, today);
        balance.EarnedHours = 80m;
        balance.UsedHours = 16m;
        var original = ApprovedHoliday(employee.Id, balance.Id, today.AddDays(10));
        var otherHoliday = ApprovedHoliday(employee.Id, balance.Id, today.AddDays(20));
        // Two concurrent creation calls can both pass the pending-cancellation check.
        // Seed their possible result so this test does not depend on thread timing.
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
            await db.InsertAsync(employee);
            await db.InsertAsync(balance);
            await db.InsertAsync(original);
            await db.InsertAsync(otherHoliday);
            foreach (var cancellation in cancellations)
                await db.InsertAsync(cancellation);
        }

        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", await _factory.TokenForAccountant());
        var responses = await Task.WhenAll(cancellations.Select(cancellation =>
            client.PostAsync($"/api/leave-requests/{cancellation.Id}/approve", null)));

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var finalBalance = await verifyDb.HolidayBalances.FirstAsync(x => x.Id == balance.Id);
        var restorations = await verifyDb.HolidayTransactions.Where(x =>
            x.LeaveRequestId == original.Id
            && x.TransactionType == HolidayTransactionType.Adjustment).ToListAsync();

        // The other eight-hour holiday must remain deducted.
        Assert.Equal(8m, finalBalance.UsedHours);
        Assert.Single(restorations);
        Assert.Equal(8m, restorations[0].Units);
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK);
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(LeaveRequestStatus.Cancelled,
            (await verifyDb.LeaveRequests.FirstAsync(x => x.Id == original.Id)).Status);
        Assert.Equal(LeaveRequestStatus.Approved,
            (await verifyDb.LeaveRequests.FirstAsync(x => x.Id == otherHoliday.Id)).Status);
    }

    private static LeaveRequest ApprovedHoliday(Guid userId, Guid balanceId, DateOnly date) => new()
    {
        UserId = userId,
        HolidayBalanceId = balanceId,
        AccountType = HolidayAccountType.Weeks1To5,
        RequestType = LeaveRequestType.Holiday,
        StartDate = date,
        EndDate = date,
        RequestedDays = 1,
        RequestedHours = 8m,
        Status = LeaveRequestStatus.Approved
    };
}
