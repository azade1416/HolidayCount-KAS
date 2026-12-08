using System.Security.Claims;
using System.Globalization;
using Backend.Data;
using Backend.DTOs;
using Backend.Models;
using LinqToDB;
using LinqToDB.Async;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using ITokenService = Backend.Services.ITokenService;
using IHolidayService = Backend.Services.IHolidayService;

namespace Backend.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly ITokenService _authService;
    private readonly IHolidayService _holidays;

    public AuthController(
        AppDbContext context,
        ITokenService tokenService,
        IHolidayService holidays)
    {
        _context = context;
        _authService = tokenService;
        _holidays = holidays;
    }
    
    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginDto dto)
    {
        var email = dto.Email.Trim();
        var user = await _context.Users.FirstOrDefaultAsync(u => u.Email == email);
        
        if (user == null || !BCrypt.Net.BCrypt.Verify(dto.Password, user.PasswordHash))
        {
            return Unauthorized(new { message = "Invalid email or password" });
        }
        var token = _authService.GenerateToken(user);

        return Ok(new 
        { 
            message = "Login successful", 
            token = token, 
            name = user.FullName,
            email = user.Email,
            role = user.Role,
            employmentType = user.Role == "employee"
                ? user.EmploymentType.ToFrontendString()
                : null
        });
    }

    [HttpGet("me")]
    [Authorize]
    public async Task<IActionResult> Me()
    {
        var user = await _authService.ValidateAndGetUserAsync(User);
        if (user == null) return Unauthorized();
        return Ok(new
        {
            user.Id,
            name = user.FullName,
            email = user.Email,
            role = user.Role,
            employmentType = user.Role == "employee"
                ? user.EmploymentType.ToFrontendString()
                : null
        });
    }

    [HttpPost("logout")]
    [Authorize]
    public IActionResult Logout() => NoContent();
    
    [HttpGet("users")]
    [Authorize(Roles = "admin,accountant")]
    public async Task<IActionResult> GetAllUsers()
    {
        var currentUser = await _authService.ValidateAndGetUserAsync(User);
        if (currentUser == null)
        {
            return Unauthorized(new { message = "User no longer exists or token is invalid" });
        }
        
        var users = await _context.Users.ToListAsync();
        return Ok(users.Select(u => new
        {
            u.Id,
            u.FullName,
            u.Email,
            u.Role,
            employmentType = u.Role == "employee"
                ? u.EmploymentType.ToFrontendString()
                : null
        }));
    }
    
    [HttpPost("users")]
    [Authorize]
    public async Task<IActionResult> CreateUser([FromBody] CreateUserDto dto)
    {
        var currentUser = await _authService.ValidateAndGetUserAsync(User);
        if (currentUser == null)
        {
            return Unauthorized(new { message = "User no longer exists" });
        }
        
        if (currentUser.Role != "admin")
        {
            return StatusCode(403, new { message = "Only administrators can manage users." });
        }
        if (await _context.Users.AnyAsync(u => u.Email == dto.Email))
        {
            return BadRequest(new { message = "Email is already taken" });
        }
        
        string targetRole = string.IsNullOrWhiteSpace(dto.Role) ? "employee" : dto.Role.Trim().ToLowerInvariant();
        if (targetRole != "employee" && targetRole != "accountant" && targetRole != "admin")
        {
            return BadRequest(new { message = "Invalid role specified. Allowed roles: employee, accountant, admin" });
        }
        if (targetRole is "accountant" or "admin"
            && await _context.Users.AnyAsync(user => user.Role == targetRole))
            return BadRequest(new { message = $"A {targetRole} account already exists." });

        var parsedSchedule = new Dictionary<DayOfWeek, (TimeOnly Start, TimeOnly End)>();
        if (targetRole == "employee")
        {
            if (dto.WorkSchedule == null
                || !dto.WorkSchedule.Keys.Any(day => day is not DayOfWeek.Saturday and not DayOfWeek.Sunday))
                return BadRequest(new { message = "At least one weekday work schedule is required." });

            foreach (var item in dto.WorkSchedule)
            {
                if (!Enum.IsDefined(item.Key)
                    || !TimeOnly.TryParse(item.Value.From, out var start)
                    || !TimeOnly.TryParse(item.Value.To, out var end)
                    || start >= end)
                    return BadRequest(new { message = "The work schedule is invalid." });
                parsedSchedule[item.Key] = (start, end);
            }
        }

        string passwordHash = BCrypt.Net.BCrypt.HashPassword(dto.Password);
        var user = new User
        {
            FullName = dto.FullName,
            Email = dto.Email,
            PasswordHash = passwordHash,
            Role = targetRole,
            EmploymentType = dto.EmploymentType,
            EmploymentStartDate = dto.EmploymentStartDate ?? DateOnly.FromDateTime(DateTime.UtcNow)
        };

        try
        {
            await using var transaction = await _context.BeginTransactionAsync();
            await _context.InsertAsync(user);
            await InsertScheduleAsync(user, parsedSchedule);
            await transaction.CommitAsync();
        }
        catch (PostgresException ex) when (
            ex.SqlState == PostgresErrorCodes.UniqueViolation
            && ex.ConstraintName is "UX_Users_SingleAccountant" or "UX_Users_SingleAdmin")
        {
            return BadRequest(new { message = $"A {targetRole} account already exists." });
        }

        return StatusCode(201, new { message = "User created successfully", id = user.Id, email = user.Email, role = user.Role });
    }
    
    [HttpPut("users/{id}")]
    [Authorize]
    public async Task<IActionResult> UpdateUser(Guid id, [FromBody] UpdateUserDto dto)
    {
        var currentUser = await _authService.ValidateAndGetUserAsync(User);
        if (currentUser == null)
        {
            return Unauthorized(new { message = "User no longer exists" });
        }
        if (currentUser.Role != "admin")
        {
            return StatusCode(403, new { message = "Only administrators can manage users." });
        }
        
        var targetUser = await _context.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (targetUser == null)
        {
            return NotFound(new { message = "User not found" });
        }
        
        if (dto.Email != null
            && await _context.Users.AnyAsync(u => u.Email == dto.Email && u.Id != id))
            return BadRequest(new { message = "Email is already taken" });

        // Check the schedule before saving anything, so a bad schedule leaves the user unchanged.
        if (dto.WorkSchedule != null && dto.WorkSchedule.Values.Any(day =>
                !TimeOnly.TryParse(day.From, out var start)
                || !TimeOnly.TryParse(day.To, out var end)
                || start >= end))
            return BadRequest(new { message = "The work schedule is invalid." });
        // Same rule as when creating: without a weekday no holiday can be earned from next month.
        if (dto.WorkSchedule != null
            && !dto.WorkSchedule.Keys.Any(day => day is not DayOfWeek.Saturday and not DayOfWeek.Sunday))
            return BadRequest(new { message = "At least one weekday work schedule is required." });

        if (!string.IsNullOrEmpty(dto.Password))
            targetUser.PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.Password);

        if (!string.IsNullOrWhiteSpace(dto.Role))
        {
            string newRole = dto.Role.Trim().ToLowerInvariant();
            if (newRole != "employee" && newRole != "accountant" && newRole != "admin")
            {
                return BadRequest(new { message = "Invalid role specified. Allowed roles: employee, accountant, admin" });
            }
            targetUser.Role = newRole;
        }

        if (dto.Email != null)
            targetUser.Email = dto.Email;
        if (dto.Name != null) targetUser.FullName = dto.Name;
        if (dto.EmploymentType.HasValue) targetUser.EmploymentType = dto.EmploymentType.Value;

        await _context.UpdateAsync(targetUser);
        if (dto.WorkSchedule != null)
            await ReplaceScheduleAsync(targetUser, dto.WorkSchedule, currentUser.Id);
        return Ok(new { message = "User updated successfully" });
    }
    
    [HttpDelete("users/{id}")]
    [Authorize]
    public async Task<IActionResult> DeleteUser(Guid id)
    {
        var currentUser = await _authService.ValidateAndGetUserAsync(User);
        if (currentUser == null)
        {
            return Unauthorized(new { message = "User no longer exists" });
        }
        
        if (currentUser.Role != "admin")
        {
            return StatusCode(403, new { message = "Only administrators can manage users." });
        }
        
        var targetUser = await _context.Users.FirstOrDefaultAsync(u => u.Id == id);
        if (targetUser == null)
        {
            return NotFound(new { message = "User not found" });
        }
        
        await _context.DeleteAsync(targetUser);

        return Ok(new { message = "User deleted successfully" });
    }

    private async Task InsertScheduleAsync(
        User user,
        Dictionary<DayOfWeek, (TimeOnly Start, TimeOnly End)> schedule)
    {
        if (user.Role != "employee") return;

        foreach (var item in schedule)
        {
            await _context.InsertAsync(new WorkScheduleEntry
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                DayOfWeek = item.Key,
                StartTime = item.Value.Start,
                EndTime = item.Value.End,
                EffectiveFrom = user.EmploymentStartDate
            });
        }

        foreach (var accountType in new[] { HolidayAccountType.Weeks1To5, HolidayAccountType.Week6 })
        {
            await _context.InsertAsync(
                HolidayBalancePeriods.ForDate(user.Id, accountType, user.EmploymentStartDate));
        }
    }

    private async Task ReplaceScheduleAsync(User user, Dictionary<DayOfWeek, DailyScheduleDto> schedule, Guid changedBy)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var parsedSchedule = new Dictionary<DayOfWeek, (TimeOnly Start, TimeOnly End)>();
        foreach (var item in schedule)
        {
            if (!TimeOnly.TryParse(item.Value.From, out var start)
                || !TimeOnly.TryParse(item.Value.To, out var end)
                || start >= end)
                throw new ArgumentException("Invalid working schedule.");
            parsedSchedule[item.Key] = (start, end);
        }

        await using var transaction = await _context.BeginTransactionAsync();
        await _context.LockUserForUpdateAsync(user.Id);
        // Also pick up today's rows closed by an older failed save, so we update them instead of inserting duplicates.
        var oldEntries = await _context.WorkScheduleEntries
            .Where(x => x.UserId == user.Id
                && (x.EffectiveTo == null || x.EffectiveTo >= today || x.EffectiveFrom == today))
            .ToListAsync();
        var futureHolidayRequests = await _context.LeaveRequests
            .Where(x => x.UserId == user.Id
                && x.RequestType == LeaveRequestType.Holiday
                && (x.Status == LeaveRequestStatus.Pending || x.Status == LeaveRequestStatus.Approved)
                && x.EndDate >= today)
            .ToListAsync();
        var priorFutureDurations = new Dictionary<Guid, (decimal Hours, decimal Days)>();
        foreach (var request in futureHolidayRequests)
        {
            var futureStart = request.StartDate < today ? today : request.StartDate;
            priorFutureDurations[request.Id] = await _holidays.CalculateLeaveDurationAsync(
                user.Id, futureStart, request.EndDate);
        }
        var previousJson = System.Text.Json.JsonSerializer.Serialize(oldEntries.Select(x => new
        {
            day = x.DayOfWeek,
            from = x.StartTime.ToString("HH:mm", CultureInfo.InvariantCulture),
            to = x.EndTime.ToString("HH:mm", CultureInfo.InvariantCulture)
        }));
        var oldCurrentDayHours = oldEntries
            .Where(x => x.EffectiveFrom <= today
                && x.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
            .GroupBy(x => x.DayOfWeek)
            .Select(group => group.OrderByDescending(x => x.EffectiveFrom).First())
            .Select(x => (decimal)(x.EndTime - x.StartTime).TotalHours)
            .ToArray();
        var newCurrentDayHours = parsedSchedule
            .Where(x => x.Key is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
            .Select(x => (decimal)(x.Value.End - x.Value.Start).TotalHours)
            .ToArray();
        var oldAverageDayHours = oldCurrentDayHours.Length == 0 ? 0 : oldCurrentDayHours.Average();
        var newAverageDayHours = newCurrentDayHours.Length == 0 ? 0 : newCurrentDayHours.Average();
        var balancesBeforeConversion = await _context.HolidayBalances
            .Where(x => x.UserId == user.Id)
            .ToListAsync();
        var remainingDaysByBalanceId = oldAverageDayHours <= 0
            ? new Dictionary<Guid, decimal>()
            : balancesBeforeConversion.ToDictionary(
                x => x.Id,
                x => (x.EarnedHours - x.UsedHours - x.TransferredHours) / oldAverageDayHours);
        var sameDayChange = await _context.ScheduleChanges
            .Where(x => x.UserId == user.Id && x.EffectiveFrom == today)
            .OrderByDescending(x => x.CreatedAtUtc)
            .FirstOrDefaultAsync();

        foreach (var entry in oldEntries.Where(x => x.EffectiveFrom < today))
        {
            entry.EffectiveTo = today.AddDays(-1);
            await _context.UpdateAsync(entry);
        }

        var sameDayEntries = oldEntries.Where(x => x.EffectiveFrom == today).ToDictionary(x => x.DayOfWeek);
        foreach (var entry in sameDayEntries.Values.Where(x => !parsedSchedule.ContainsKey(x.DayOfWeek)))
            await _context.DeleteAsync(entry);

        foreach (var item in parsedSchedule)
        {
            if (sameDayEntries.TryGetValue(item.Key, out var existingEntry))
            {
                existingEntry.StartTime = item.Value.Start;
                existingEntry.EndTime = item.Value.End;
                existingEntry.EffectiveTo = null;
                await _context.UpdateAsync(existingEntry);
            }
            else
            {
                await _context.InsertAsync(new WorkScheduleEntry
                {
                    Id = Guid.NewGuid(),
                    UserId = user.Id,
                    DayOfWeek = item.Key,
                    StartTime = item.Value.Start,
                    EndTime = item.Value.End,
                    EffectiveFrom = today
                });
            }
        }

        var newScheduleJson = System.Text.Json.JsonSerializer.Serialize(schedule);
        if (sameDayChange == null)
        {
            await _context.InsertAsync(new ScheduleChange
            {
                UserId = user.Id,
                EffectiveFrom = today,
                PreviousScheduleJson = previousJson,
                NewScheduleJson = newScheduleJson,
                CreatedByUserId = changedBy
            });
        }
        else
        {
            sameDayChange.NewScheduleJson = newScheduleJson;
            sameDayChange.CreatedAtUtc = DateTime.UtcNow;
            sameDayChange.CreatedByUserId = changedBy;
            await _context.UpdateAsync(sameDayChange);
        }

        foreach (var request in futureHolidayRequests)
        {
            var futureStart = request.StartDate < today ? today : request.StartDate;
            var updatedFutureDuration = await _holidays.CalculateLeaveDurationAsync(
                user.Id, futureStart, request.EndDate);
            var historicalHours = request.StartDate < today
                ? Math.Max(0, request.RequestedHours - priorFutureDurations[request.Id].Hours)
                : 0;
            var historicalDays = request.StartDate < today
                ? Math.Max(0, request.RequestedDays - priorFutureDurations[request.Id].Days)
                : 0;
            var updatedHours = decimal.Round(
                historicalHours + updatedFutureDuration.Hours, 2, MidpointRounding.AwayFromZero);
            var updatedDays = decimal.Round(
                historicalDays + updatedFutureDuration.Days, 2, MidpointRounding.AwayFromZero);
            var difference = updatedHours - request.RequestedHours;
            if (difference == 0 && updatedDays == request.RequestedDays)
                continue;

            if (difference != 0 && request.Status == LeaveRequestStatus.Approved)
            {
                var account = request.HolidayBalanceId != null
                    ? await _context.HolidayBalances.FirstOrDefaultAsync(x => x.Id == request.HolidayBalanceId)
                    : await _context.HolidayBalances.FirstOrDefaultAsync(x =>
                        x.UserId == user.Id
                        && x.AccountType == request.AccountType
                        && x.UsagePeriodStart <= request.StartDate
                        && x.UsagePeriodEnd >= request.EndDate);
                if (account == null)
                    throw new InvalidOperationException(
                        $"No holiday account exists for approved request {request.Id}.");

                var balanceUpdated = await _context.HolidayBalances
                    .Where(x => x.Id == account.Id && x.UsedHours + difference >= 0)
                    .Set(x => x.UsedHours, x => x.UsedHours + difference)
                    .UpdateAsync();
                if (balanceUpdated != 1)
                    throw new InvalidOperationException(
                        $"The holiday balance for request {request.Id} could not be updated.");

                await _context.InsertAsync(new HolidayTransaction
                {
                    HolidayBalanceId = account.Id,
                    TransactionType = HolidayTransactionType.Adjustment,
                    TransactionDate = today,
                    Units = difference,
                    LeaveRequestId = request.Id,
                    Notes = "Future approved holiday repriced after a work schedule change."
                });
            }

            request.RequestedHours = updatedHours;
            request.RequestedDays = updatedDays;
            await _context.UpdateAsync(request);
        }

        if (oldAverageDayHours > 0 && newAverageDayHours > 0)
        {
            foreach (var originalBalance in balancesBeforeConversion)
            {
                var targetRemainingHours = decimal.Round(
                    remainingDaysByBalanceId[originalBalance.Id] * newAverageDayHours,
                    2,
                    MidpointRounding.AwayFromZero);
                var latestBalance = await _context.HolidayBalances
                    .FirstAsync(x => x.Id == originalBalance.Id);
                var convertedEarnedHours =
                    latestBalance.UsedHours + latestBalance.TransferredHours + targetRemainingHours;
                var adjustmentHours = convertedEarnedHours - latestBalance.EarnedHours;
                var updated = await _context.HolidayBalances
                    .Where(x => x.Id == originalBalance.Id)
                    .Set(x => x.EarnedHours,
                        x => x.UsedHours + x.TransferredHours + targetRemainingHours)
                    .UpdateAsync();
                if (updated != 1)
                    throw new InvalidOperationException(
                        $"Holiday balance {originalBalance.Id} could not be converted.");

                if (adjustmentHours != 0)
                {
                    await _context.InsertAsync(new HolidayTransaction
                    {
                        HolidayBalanceId = originalBalance.Id,
                        TransactionType = HolidayTransactionType.Adjustment,
                        TransactionDate = today,
                        Units = adjustmentHours,
                        Notes = $"Remaining holiday converted using {oldAverageDayHours:0.##} and {newAverageDayHours:0.##} hours per workday."
                    });
                }
            }
        }

        await transaction.CommitAsync();
    }
}
