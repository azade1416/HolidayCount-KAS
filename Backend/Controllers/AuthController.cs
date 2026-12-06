using System.Security.Claims;
using System.Globalization;
using Backend.Data;
using Backend.DTOs;
using Backend.Models;
using LinqToDB;
using LinqToDB.Async;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ITokenService = Backend.Services.ITokenService;

namespace Backend.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly ITokenService _authService;

    public AuthController(AppDbContext context, ITokenService tokenService)
    {
        _context = context;
        _authService = tokenService;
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

        await using var transaction = await _context.BeginTransactionAsync();
        await _context.InsertAsync(user);
        await InsertScheduleAsync(user, parsedSchedule);
        await transaction.CommitAsync();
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
        var oldEntries = await _context.WorkScheduleEntries
            .Where(x => x.UserId == user.Id && (x.EffectiveTo == null || x.EffectiveTo >= today))
            .ToListAsync();
        var previousJson = System.Text.Json.JsonSerializer.Serialize(oldEntries.Select(x => new
        {
            day = x.DayOfWeek,
            from = x.StartTime.ToString("HH:mm", CultureInfo.InvariantCulture),
            to = x.EndTime.ToString("HH:mm", CultureInfo.InvariantCulture)
        }));
        var oldAverageDayHours = oldEntries
            .Where(x => x.EffectiveFrom <= today
                && x.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
            .GroupBy(x => x.DayOfWeek)
            .Select(group => group.OrderByDescending(x => x.EffectiveFrom).First())
            .Select(x => (decimal)(x.EndTime - x.StartTime).TotalHours)
            .DefaultIfEmpty(0)
            .Average();
        var newWeekdaySchedules = parsedSchedule
            .Where(x => x.Key is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
            .Select(x => x.Value)
            .ToArray();
        var newAverageDayHours = newWeekdaySchedules.Length == 0
            ? 0
            : newWeekdaySchedules.Average(x => (decimal)(x.End - x.Start).TotalHours);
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

        if (oldAverageDayHours > 0 && newAverageDayHours > 0)
        {
            var balances = await _context.HolidayBalances
                .Where(x => x.UserId == user.Id)
                .ToListAsync();
            foreach (var balance in balances)
            {
                var previousRemainingHours =
                    balance.EarnedHours - balance.UsedHours - balance.TransferredHours;
                var convertedRemainingHours = decimal.Round(
                    previousRemainingHours / oldAverageDayHours * newAverageDayHours,
                    2,
                    MidpointRounding.AwayFromZero);
                var previousEarnedHours = balance.EarnedHours;
                balance.EarnedHours = balance.UsedHours + balance.TransferredHours + convertedRemainingHours;
                await _context.UpdateAsync(balance);

                var adjustmentHours = balance.EarnedHours - previousEarnedHours;
                if (adjustmentHours != 0)
                {
                    await _context.InsertAsync(new HolidayTransaction
                    {
                        HolidayBalanceId = balance.Id,
                        TransactionType = HolidayTransactionType.Adjustment,
                        TransactionDate = today,
                        Units = adjustmentHours,
                        Notes = $"Remaining holiday converted from {oldAverageDayHours:0.##} to {newAverageDayHours:0.##} hours per workday."
                    });
                }
            }
        }

        await transaction.CommitAsync();
    }
}
