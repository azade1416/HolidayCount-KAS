
export interface Employee {
    id: string;
    name: string;
    role: string;
}

export interface HolidayRequest {
    id: string;
    account: string;
    startDate: string;
    endDate: string;
    status: string;
    submittedDate: string;
    decisionDate: string;
}

export type Weekday =
    | "Monday"
    | "Tuesday"
    | "Wednesday"
    | "Thursday"
    | "Friday";

export type RequestType = "Holiday" | "Cancellation" | "Transfer";

export interface DailySchedule {
    from: string;
    to: string;
}

export type WeeklySchedule = Record<Weekday, DailySchedule>;

export interface ScheduleChange {
    id: string;
    date: string;
    previousSchedule: Partial<WeeklySchedule>;
}

export interface MockHolidayBalance {
    hours: number;
}

export interface MockHolidayAccount {
    id: string;
    employeeId: string;
    name: string;
    accrued: MockHolidayBalance;
    used: MockHolidayBalance;
    remaining: MockHolidayBalance;
    eligibleDate: string;
    usableUntil: string;
}

export const holidayBalanceColumns = ["Holiday account", "Accrued holiday", "Used holiday", "Total holiday left", "Eligible date"];

export function holidayBalanceCells(account: MockHolidayAccount, missingDate: string) {
    return [account.name, `${account.accrued.hours} hours`, `${account.used.hours} hours`,
        `${account.remaining.hours} hours`, account.eligibleDate || missingDate];
}

export interface MockRequest extends HolidayRequest {
    employeeId: string;
    employee: string;
    type: RequestType;
    originalRequestId?: string;
}
