import { Fragment } from "react";
import type { Employee, MockRequest } from "../employee";

type Props = { month: Date; employees: Employee[]; approved: MockRequest[] };

export function MonthNavigation({ month, onChange, bold }: {
    month: Date; onChange: (month: Date) => void; bold?: boolean;
}) {
    const shift = (offset: number) =>
        onChange(new Date(month.getFullYear(), month.getMonth() + offset, 1));
    const label = month.toLocaleDateString("en", { month: "long", year: "numeric" });

    return <>
        <button onClick={() => shift(-1)}>‹</button>
        {bold ? <strong>{label}</strong> : label}
        <button onClick={() => shift(1)}>›</button>
    </>;
}

function HolidayCalendar({ month, employees, approved }: Props) {
    const year = month.getFullYear();
    const m = month.getMonth();
    const length = new Date(year, m + 1, 0).getDate();
    const dates = Array.from({ length }, (_, i) => new Date(year, m, i + 1));
    const isoDates = dates.map(d =>
        `${year}-${String(m + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`
    );

    const onHoliday = (id: string, date: string) =>
        approved.some(r =>
            r.employeeId === id &&
            (r.type ?? "Holiday") === "Holiday" &&
            r.startDate <= date && r.endDate >= date
        );

    return (
        <div className="calendar-scroll">
            <div className="calendar-grid" style={{ "--calendar-days": length } as React.CSSProperties}>
                <div className="calendar-name calendar-name-heading">Employee</div>
                {dates.map(d => (
                    <div key={d.getDate()} className="calendar-day">
                        {d.toLocaleDateString("en", { weekday: "short" })}
                        <strong>{d.getDate()}</strong>
                    </div>
                ))}

                {employees.map(e => (
                    <Fragment key={e.id}>
                        <div className="calendar-name">{e.name}</div>
                        {isoDates.map(date => (
                            <div
                                key={date}
                                title={`${e.name} - ${date}`}
                                className={`calendar-square${onHoliday(e.id, date) ? " holiday" : ""}`}
                            />
                        ))}
                    </Fragment>
                ))}
            </div>
        </div>
    );
}

export default HolidayCalendar;
