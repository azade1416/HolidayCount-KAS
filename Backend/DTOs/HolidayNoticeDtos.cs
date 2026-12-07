using System.ComponentModel.DataAnnotations;

namespace Backend.DTOs;

public class CheckHolidayNoticeRequestDto : IValidatableObject
{
    public Guid AccountId { get; set; }
    public DateOnly StartDate { get; set; }
    public DateOnly EndDate { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (AccountId == Guid.Empty)
            yield return new ValidationResult("A valid holiday account is required.", new[] { nameof(AccountId) });
        if (StartDate == default)
            yield return new ValidationResult("StartDate is required.", new[] { nameof(StartDate) });
        if (EndDate == default)
            yield return new ValidationResult("EndDate is required.", new[] { nameof(EndDate) });
        if (StartDate > EndDate)
            yield return new ValidationResult(
                "StartDate must be before or equal to EndDate.",
                new[] { nameof(StartDate), nameof(EndDate) });
    }
}

public class HolidayNoticeCheckResultDto
{
    public bool IsAllowed { get; init; }
    public bool IsMainHoliday { get; init; }
    public decimal RequiredNoticeMonths { get; init; }
    public DateOnly EarliestAllowedDate { get; init; }
    public string? Message { get; init; }
}
