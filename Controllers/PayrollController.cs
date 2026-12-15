using FireflyHR.API.Data;
using FireflyHR.API.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using System.Globalization;

namespace FireflyHR.API.Controllers;

[Authorize]
[Route("api/[controller]")]
[ApiController]
public class PayrollController : ControllerBase
{
    private readonly AppDbContext _context;

    public PayrollController(AppDbContext context)
    {
        _context = context;
    }

    /// <summary>
    /// Returns the UTC [start, end] window for a pay period.
    /// "15th" : 2nd-to-last day of previous month 00:00 PHT -> 13th 23:59:59 PHT
    /// "30th" : 14th 00:00 PHT                              -> 28th 23:59:59 PHT
    /// </summary>
    private static (DateTime StartUtc, DateTime EndUtc) GetPayPeriodWindow(DateTime nowUtc, string payPeriod)
    {
        // Work in PHT so day boundaries match what HR sees on the time clock
        DateTime nowPht = nowUtc.AddHours(8);

        DateTime startPht;
        DateTime endPht;

        if (payPeriod == "15th")
        {
            DateTime prevMonth = nowPht.AddMonths(-1);
            int lastDayPrevMonth = DateTime.DaysInMonth(prevMonth.Year, prevMonth.Month);
            int secondToLastDay = lastDayPrevMonth - 1; // e.g. Sep 30 -> Sep 29

            startPht = new DateTime(prevMonth.Year, prevMonth.Month, secondToLastDay, 0, 0, 0);
            endPht = new DateTime(nowPht.Year, nowPht.Month, 13, 23, 59, 59);
        }
        else
        {
            // Find the last day of the month, subtract 2 days to get the 2nd-to-last day
            int lastDayOfMonth = DateTime.DaysInMonth(nowPht.Year, nowPht.Month);
            int endDay = lastDayOfMonth - 2;

            startPht = new DateTime(nowPht.Year, nowPht.Month, 14, 0, 0, 0);
            endPht = new DateTime(nowPht.Year, nowPht.Month, endDay, 23, 59, 59);
        }

        // Convert PHT -> UTC. 
        // Explicitly specify DateTimeKind.Utc so Npgsql doesn't throw an exception.
        DateTime startUtc = DateTime.SpecifyKind(startPht.AddHours(-8), DateTimeKind.Utc);
        DateTime endUtc = DateTime.SpecifyKind(endPht.AddHours(-8), DateTimeKind.Utc);

        return (startUtc, endUtc);
    }

    /// <summary>
    /// Truncates a timestamp to minute precision so shift comparisons are
    /// not thrown off by stray seconds (e.g. 09:00:59, 18:00:30).
    /// </summary>
    private static DateTime TruncateToMinute(DateTime dt) =>
        new DateTime(dt.Year, dt.Month, dt.Day, dt.Hour, dt.Minute, 0, dt.Kind);


    private static decimal GetOvertimeMultiplier(string? holidayType, DateTime overtimeDate)
    {
        return 1.25m;
    }
    /// <summary>
    /// Counts expected working days (Mon-Sat for everyone) excluding holidays
    /// in the inclusive PHT window [startUtc, endUtc].
    /// </summary>
    private static int CountExpectedWorkDays(DateTime startUtc, DateTime endUtc, HashSet<DateTime> holidayDates)
    {
        DateTime startPht = startUtc.AddHours(8).Date;
        DateTime endPht = endUtc.AddHours(8).Date;

        int count = 0;
        for (DateTime d = startPht; d <= endPht; d = d.AddDays(1))
        {
            // Everyone rests on Sunday
            if (d.DayOfWeek == DayOfWeek.Sunday)
                continue;

            // Exclude holidays
            if (holidayDates.Contains(d))
                continue;

            count++;
        }

        return count;
    }

    [HttpGet("thirteenth-month/{employeeId}")]
    public async Task<IActionResult> Calculate13thMonth(int employeeId, [FromQuery] int year = 0)
    {
        if (year == 0) year = DateTime.UtcNow.Year;

        var employee = await _context.Employees.FindAsync(employeeId);
        if (employee == null) return NotFound("Employee not found.");

        // Get all payslips for the employee within the specified calendar year
        var payslips = await _context.PaySlips
            .Where(p => p.EmployeeId == employeeId &&
                        p.DateCreated.Year == year)
            .OrderBy(p => p.DateCreated)
            .ToListAsync();

        // 13th month is based on Basic Pay (excluding allowances, OT, and holiday pays)
        decimal totalBasicPay = payslips.Sum(p => p.BasicPay);

        // Formula: Total Basic Salary Earned / 12
        decimal thirteenthMonthPay = totalBasicPay / 12.0m;

        // Map the payslips for the frontend table
        var payslipList = payslips.Select(p => new
        {
            id = p.Id,
            payPeriod = p.PayPeriod,
            payPeriodEnd = p.PayPeriodEnd,
            basicPay = p.BasicPay
        }).ToList();

        return Ok(new
        {
            employeeId = employee.Id,
            employeeName = $"{employee.LastName}, {employee.FirstName}",
            year = year,
            totalBasicPayEarned = Math.Round(totalBasicPay, 2),
            thirteenthMonthPay = Math.Round(thirteenthMonthPay, 2),
            payslipCount = payslips.Count,
            payslips = payslipList
        });
    }


    [HttpGet("calculate-params/{employeeId}")]
    public async Task<IActionResult> CalculatePayrollParams(
        int employeeId,
        [FromQuery] string payPeriod = "15th")
    {
        var employee = await _context.Employees.FindAsync(employeeId);
        if (employee == null) return NotFound("Employee not found.");

        var (startDate, endDate) =
            GetPayPeriodWindow(DateTime.UtcNow, payPeriod);

        // ---------------------------------------------------------
        // 1. HOLIDAYS
        // ---------------------------------------------------------

        var periodHolidays = await _context.Holidays
            .Where(h => h.HolidayDate >= startDate && h.HolidayDate <= endDate)
            .ToListAsync();

        var holidayDates = periodHolidays
            .Select(h => h.HolidayDate.Date)
            .ToHashSet();

        // ---------------------------------------------------------
        // 2. TIME RECORDS AND WORKED DAYS
        // ---------------------------------------------------------

        var timeRecords = await _context.TimeRecords
            .Where(t =>
                t.EmployeeId == employeeId &&
                t.DateCreated >= startDate &&
                t.DateCreated <= endDate)
            .OrderBy(t => t.DateCreated)
            .ToListAsync();

        // Group records by Philippine date.
        var groupedLogs = timeRecords
            .GroupBy(t => t.DateCreated.AddHours(8).Date)
            .ToList();

        // Regular days only: exclude holidays and Sundays.
        int daysWorked = groupedLogs.Count(g =>
            !holidayDates.Contains(g.Key) &&
            g.Key.DayOfWeek != DayOfWeek.Sunday);

        decimal sundayHoursTotal = 0m;
        decimal lateHoursTotal = 0m;
        decimal undertimeHoursTotal = 0m;
        decimal regularHolidayHoursTotal = 0m;
        decimal specialNonWorkingHoursTotal = 0m;

        decimal regularHolidaySundayHoursTotal = 0m;
        decimal specialHolidaySundayHoursTotal = 0m;

        var regularHolidayDatesWithAttendance = new HashSet<DateTime>();

        foreach (var group in groupedLogs)
        {
            DateTime dayDate = group.Key;

            var holiday = periodHolidays.FirstOrDefault(h =>
                h.HolidayDate.Date == dayDate);

            var dayLogs = group
                .OrderBy(t => t.DateCreated)
                .ToList();

            var firstIn = dayLogs.FirstOrDefault(t =>
                t.Type != null &&
                (t.Type.Equals("IN", StringComparison.OrdinalIgnoreCase) ||
                 t.Type.Equals("Time IN", StringComparison.OrdinalIgnoreCase)));

            var lastOut = dayLogs.LastOrDefault(t =>
                t.Type != null &&
                (t.Type.Equals("OUT", StringComparison.OrdinalIgnoreCase) ||
                 t.Type.Equals("Time OUT", StringComparison.OrdinalIgnoreCase)));

            DateTime? timeInUtc = firstIn?.DateCreated;
            DateTime? timeOutUtc = lastOut?.DateCreated;

            // -----------------------------------------------------
            // 2A. COMPLETE ATTENDANCE: SUNDAY AND HOLIDAY HOURS
            // -----------------------------------------------------

            if (timeInUtc.HasValue &&
                timeOutUtc.HasValue &&
                timeOutUtc.Value > timeInUtc.Value)
            {
                decimal hoursOnSite =
                    (decimal)(timeOutUtc.Value - timeInUtc.Value).TotalHours;

                decimal qualifyingHours =
                    Math.Min(Math.Max(hoursOnSite - 1.0m, 0m), 8.0m);

                bool isSunday = dayDate.DayOfWeek == DayOfWeek.Sunday;

                if (holiday?.HolidayType == "Regular Holiday")
                {
                    regularHolidayHoursTotal += qualifyingHours;
                    regularHolidayDatesWithAttendance.Add(dayDate);

                    if (isSunday)
                    {
                        regularHolidaySundayHoursTotal += qualifyingHours;
                    }
                }
                else if (holiday?.HolidayType == "Special Non-Working Holiday")
                {
                    specialNonWorkingHoursTotal += qualifyingHours;

                    if (isSunday)
                    {
                        specialHolidaySundayHoursTotal += qualifyingHours;
                    }
                }
                else if (isSunday)
                {
                    sundayHoursTotal += qualifyingHours;
                }
            }

            // -----------------------------------------------------
            // 2B. LATE AND UNDERTIME
            // -----------------------------------------------------

            // Preserve existing rule: only regular non-holiday days
            // are evaluated for late and undertime.

            if (holiday == null && timeInUtc.HasValue)
            {
                DateTime timeInLocal =
                    TruncateToMinute(timeInUtc.Value.ToUniversalTime().AddHours(8));

                DateTime? timeOutLocal = timeOutUtc.HasValue
                    ? TruncateToMinute(timeOutUtc.Value.ToUniversalTime().AddHours(8))
                    : null;

                if (employee.OfficeType == "Admin")
                {
                    DateTime expectedIn = timeInLocal.Date.AddHours(9);
                    DateTime graceLimit = expectedIn.AddMinutes(5).AddSeconds(59);
                    DateTime standardShiftEnd = timeInLocal.Date.AddHours(18);

                    // Late
                    if (timeInLocal > graceLimit)
                    {
                        double lateMinutes =
                            Math.Round((timeInLocal - expectedIn).TotalMinutes);

                        lateHoursTotal += (decimal)(lateMinutes / 60.0);
                    }

                    // Undertime
                    if (timeOutLocal.HasValue &&
                        timeOutLocal.Value < standardShiftEnd)
                    {
                        double undertimeMinutes =
                            Math.Round((standardShiftEnd - timeOutLocal.Value).TotalMinutes);

                        undertimeHoursTotal += (decimal)(undertimeMinutes / 60.0);
                    }
                }
                else if (employee.OfficeType == "Production")
                {
                    DateTime latestFlexIn = timeInLocal.Date.AddHours(10);
                    DateTime lateThreshold = latestFlexIn.AddMinutes(1);

                    bool isLate = timeInLocal >= lateThreshold;

                    DateTime expectedShiftEnd;

                    if (isLate)
                    {
                        expectedShiftEnd = timeInLocal.Date.AddHours(19);

                        double lateMins =
                            Math.Round((timeInLocal - latestFlexIn).TotalMinutes);

                        lateHoursTotal += (decimal)(lateMins / 60.0);
                    }
                    else
                    {
                        expectedShiftEnd = timeInLocal.AddHours(9);
                    }

                    if (timeOutLocal.HasValue &&
                        timeOutLocal.Value < expectedShiftEnd)
                    {
                        double underMins =
                            Math.Round((expectedShiftEnd - timeOutLocal.Value).TotalMinutes);

                        undertimeHoursTotal += (decimal)(underMins / 60.0);
                    }
                }
            }
        }

        // ---------------------------------------------------------
        // 3. HOLIDAY PAY CALCULATIONS
        // ---------------------------------------------------------

        decimal actualDailyRate =
            employee.DailySalary + employee.DailyAllowance;

        // Cap at today so future holidays are not paid prematurely.
        DateTime nowUtc = DateTime.UtcNow;

        DateTime actualEndUtc = endDate > nowUtc
            ? nowUtc
            : endDate;

        DateTime actualEndPht = actualEndUtc.AddHours(8).Date;

        // Count distinct unworked regular holiday dates.
        int unworkedRegularHolidayDays = periodHolidays
            .Where(h =>
                h.HolidayType == "Regular Holiday" &&
                h.HolidayDate.Date <= actualEndPht)
            .Select(h => h.HolidayDate.Date)
            .Distinct()
            .Count(date => !regularHolidayDatesWithAttendance.Contains(date));

        // Regular holiday:
        // Ordinary day worked = 200%
        // Sunday worked = 260%
        // No complete attendance = 100%
        decimal regularHolidayPay =
            ((regularHolidayHoursTotal - regularHolidaySundayHoursTotal) / 8.0m)
                * actualDailyRate * 2.00m
            +
            (regularHolidaySundayHoursTotal / 8.0m)
                * actualDailyRate * 2.60m
            +
            (unworkedRegularHolidayDays * actualDailyRate);

        // Special non-working holiday:
        // Ordinary day worked = 130%
        // Sunday worked = 169%
        decimal specialHolidayPay =
            ((specialNonWorkingHoursTotal - specialHolidaySundayHoursTotal) / 8.0m)
                * actualDailyRate * 1.30m
            +
            (specialHolidaySundayHoursTotal / 8.0m)
                * actualDailyRate * 1.69m;

        // Ordinary Sunday only.
        // Sunday holidays are already included in holiday pay.
        decimal sundayPay =
            (sundayHoursTotal / 8.0m) *
            actualDailyRate *
            1.30m;

        regularHolidayPay = Math.Round(regularHolidayPay, 2);
        specialHolidayPay = Math.Round(specialHolidayPay, 2);
        sundayPay = Math.Round(sundayPay, 2);

        // ---------------------------------------------------------
        // 4. APPROVED OVERTIME
        // ---------------------------------------------------------

        var overtimes = await _context.Overtimes
            .Where(o =>
                o.EmployeeId == employeeId &&
                o.Status == "Approved" &&
                o.OvertimeDate >= startDate &&
                o.OvertimeDate <= endDate)
            .ToListAsync();

        decimal overtimeHours = overtimes.Sum(o => o.OvertimeHours);

        decimal hourlyRate = actualDailyRate / 8.0m;

        decimal overtimePay = 0m;

        foreach (var overtime in overtimes)
        {
            // Approved OT remains flat 125%.
            overtimePay +=
                overtime.OvertimeHours *
                hourlyRate *
                1.25m;
        }

        overtimePay = Math.Round(overtimePay, 2);

        // ---------------------------------------------------------
        // 5. APPROVED LEAVE
        // ---------------------------------------------------------

        var leaves = await _context.Leaves
            .Where(l =>
                l.EmployeeId == employeeId &&
                l.Status == "Approved" &&
                l.LeaveDate >= startDate &&
                l.LeaveDate <= endDate)
            .ToListAsync();

        decimal approvedLeaveHours = leaves.Sum(l => l.LeaveHours);
        decimal approvedLeaveDays = approvedLeaveHours / 8.0m;

        // ---------------------------------------------------------
        // 6. ABSENT DAYS
        // ---------------------------------------------------------

        int expectedWorkDays =
            CountExpectedWorkDays(startDate, actualEndUtc, holidayDates);

        int absentDays = Math.Max(
            0,
            expectedWorkDays -
            daysWorked -
            (int)Math.Round(approvedLeaveDays)
        );

        // ---------------------------------------------------------
        // 7. CASH ADVANCES
        // ---------------------------------------------------------

        var cashAdvances = await _context.CashAdvances
            .Where(c =>
                c.EmployeeId == employeeId &&
                c.Status == "Active")
            .ToListAsync();

        decimal totalRemainingCashAdvance = cashAdvances.Sum(c =>
            c.RemainingBalance > 0
                ? c.RemainingBalance
                : c.CashAdvanceAmount);

        decimal cashAdvanceDeduction =
            totalRemainingCashAdvance /
            (employee.DeductionType == "Per Pay Period" ? 2.0m : 1.0m);

        // ---------------------------------------------------------
        // 8. RESPONSE
        // ---------------------------------------------------------

        return Ok(new
        {
            daysWorked,

            overtimeHours = Math.Round(overtimeHours, 2),
            overtime = Math.Round(overtimePay, 2),

            sundayHours = Math.Round(sundayHoursTotal, 2),
            sundayPay,

            regularHolidayHours = Math.Round(regularHolidayHoursTotal, 2),
            regularHolidayPay,

            specialNonWorkingHours = Math.Round(specialNonWorkingHoursTotal, 2),
            specialHolidayPay,

            unworkedRegularHolidayDays,

            approvedLeaveHours,
            cashAdvanceDeduction,

            lateHours = Math.Round(lateHoursTotal, 2),
            undertimeHours = Math.Round(undertimeHoursTotal, 2),

            absentDays
        });
    }


    [HttpGet("debug-undertime/{employeeId}")]
    public async Task<IActionResult> DebugUndertime(int employeeId, [FromQuery] string payPeriod = "15th")
    {
        var employee = await _context.Employees.FindAsync(employeeId);
        if (employee == null) return NotFound("Employee not found.");

        var (startDate, endDate) = GetPayPeriodWindow(DateTime.UtcNow, payPeriod);

        var periodHolidays = await _context.Holidays
            .Where(h => h.HolidayDate >= startDate && h.HolidayDate <= endDate)
            .ToListAsync();
        var holidayDates = periodHolidays.Select(h => h.HolidayDate.Date).ToHashSet();

        var timeRecords = await _context.TimeRecords
            .Where(t => t.EmployeeId == employeeId && t.DateCreated >= startDate && t.DateCreated <= endDate)
            .OrderBy(t => t.DateCreated)
            .ToListAsync();

        // Group by PHT date so day boundaries match the shift comparisons below
        var groupedLogs = timeRecords.GroupBy(t => t.DateCreated.AddHours(8).Date);
        var dailyLogsList = new List<object>();
        decimal totalUndertimeDebug = 0;
        decimal totalLateDebug = 0;

        foreach (var group in groupedLogs)
        {
            var dayDate = group.Key;
            var holiday = periodHolidays.FirstOrDefault(h => h.HolidayDate.Date == dayDate);
            var dayLogs = group.OrderBy(t => t.DateCreated).ToList();

            var firstIn = dayLogs.FirstOrDefault(t => t.Type != null && (t.Type.Equals("IN", StringComparison.OrdinalIgnoreCase) || t.Type.Equals("Time IN", StringComparison.OrdinalIgnoreCase)));
            var lastOut = dayLogs.LastOrDefault(t => t.Type != null && (t.Type.Equals("OUT", StringComparison.OrdinalIgnoreCase) || t.Type.Equals("Time OUT", StringComparison.OrdinalIgnoreCase)));

            var timeInUtc = firstIn?.DateCreated;
            var timeOutUtc = lastOut?.DateCreated;

            // Only require timeInUtc so missing clock-outs show up in the breakdown
            if (holiday == null && timeInUtc.HasValue)
            {
                DateTime timeInLocal = TruncateToMinute(timeInUtc.Value.ToUniversalTime().AddHours(8));
                DateTime? timeOutLocal = timeOutUtc.HasValue ? TruncateToMinute(timeOutUtc.Value.ToUniversalTime().AddHours(8)) : null;

                decimal dayUndertime = 0;
                decimal dayLate = 0;
                string evaluationNote = "Normal";

                if (employee.OfficeType == "Admin")
                {
                    DateTime expectedIn = timeInLocal.Date.AddHours(9);
                    DateTime graceLimit = expectedIn.AddMinutes(5).AddSeconds(59);
                    DateTime standardShiftEnd = timeInLocal.Date.AddHours(18); // 6:00 PM

                    if (timeInLocal > graceLimit)
                    {
                        double lateMinutes = Math.Round((timeInLocal - expectedIn).TotalMinutes);
                        dayLate = (decimal)(lateMinutes / 60.0);
                        totalLateDebug += dayLate;
                    }

                    if (timeOutLocal.HasValue)
                    {
                        if (timeOutLocal.Value < standardShiftEnd)
                        {
                            double undertimeMinutes = Math.Round((standardShiftEnd - timeOutLocal.Value).TotalMinutes);
                            dayUndertime = (decimal)(undertimeMinutes / 60.0);
                            totalUndertimeDebug += dayUndertime;
                            evaluationNote = $"Left early by {undertimeMinutes} mins before 6:00 PM";
                        }
                        else
                        {
                            evaluationNote = "Timed out >= 6:00 PM (0 undertime)";
                        }
                    }
                    else
                    {
                        evaluationNote = "Missing Time OUT (Assumed completed shift)";
                    }
                }
                else if (employee.OfficeType == "Production")
                {
                    DateTime latestFlexIn = timeInLocal.Date.AddHours(10);        // 10:00:00
                    DateTime lateThreshold = latestFlexIn.AddMinutes(1);          // 10:01:00

                    bool isLate = timeInLocal >= lateThreshold;
                    DateTime expectedShiftEnd;

                    if (isLate)
                    {
                        expectedShiftEnd = timeInLocal.Date.AddHours(19);         // 19:00

                        double lateMins = Math.Round((timeInLocal - latestFlexIn).TotalMinutes);
                        dayLate = (decimal)(lateMins / 60.0);
                        totalLateDebug += dayLate;
                        evaluationNote = $"Late (in {timeInLocal:HH:mm}), expected out capped at 19:00";
                    }
                    else
                    {
                        expectedShiftEnd = timeInLocal.AddHours(9);               // in + 9h
                        evaluationNote = $"Flexible (in {timeInLocal:HH:mm}), expected out {expectedShiftEnd:HH:mm}";
                    }

                    if (timeOutLocal.HasValue)
                    {
                        if (timeOutLocal.Value < expectedShiftEnd)
                        {
                            double underMins = Math.Round((expectedShiftEnd - timeOutLocal.Value).TotalMinutes);
                            dayUndertime = (decimal)(underMins / 60.0);
                            totalUndertimeDebug += dayUndertime;
                            evaluationNote += $" — left early, undertime {dayUndertime:N2}h";
                        }
                        else
                        {
                            evaluationNote += " — timed out on/after expected end (0 undertime)";
                        }
                    }
                    else
                    {
                        evaluationNote += " — missing Time OUT (assumed completed shift)";
                    }
                }

                dailyLogsList.Add(new
                {
                    Date = dayDate.ToString("yyyy-MM-dd"),
                    TimeInLocal = timeInLocal.ToString("HH:mm:ss"),
                    TimeOutLocal = timeOutLocal?.ToString("HH:mm:ss") ?? "MISSING",
                    LateAdded = Math.Round(dayLate, 4),
                    UndertimeAdded = Math.Round(dayUndertime, 4),
                    Note = evaluationNote
                });
            }
        }

        return Ok(new
        {
            Employee = $"{employee.LastName}, {employee.FirstName}",
            OfficeType = employee.OfficeType,
            CalculatedTotalLate = Math.Round(totalLateDebug, 2),
            CalculatedTotalUndertime = Math.Round(totalUndertimeDebug, 2),
            DailyBreakdown = dailyLogsList
        });
    }

    [HttpGet("compute/{employeeId}")]
    public async Task<IActionResult> ComputePayroll(
    int employeeId,
    [FromQuery] CalculatePayrollParams queryParams)
    {
        var employee = await _context.Employees.FindAsync(employeeId);
        if (employee == null) return NotFound("Employee not found.");

        string periodName = queryParams.PayPeriod == "15th"
            ? "15th Pay Period"
            : "End of Month Pay Period";

        DateTime now = DateTime.UtcNow;

        var (periodStartUtc, periodEndUtc) =
            GetPayPeriodWindow(now, queryParams.PayPeriod);

        bool exists = await _context.PaySlips.AnyAsync(p =>
            p.EmployeeId == employeeId &&
            p.PayPeriod == periodName &&
            p.PayPeriodEnd.Date == periodEndUtc.Date);

        if (exists)
        {
            return BadRequest(
                $"A {periodName} pay slip already exists for this period. Delete it from History first to recalculate.");
        }

        // ---------------------------------------------------------
        // 1. RATES
        // ---------------------------------------------------------

        decimal dailyAllowance = employee.DailyAllowance;
        decimal actualDailyRate = employee.DailySalary + dailyAllowance;
        decimal hourlyRate = actualDailyRate / 8.0m;

        // Basic pay excludes Sundays and holidays.
        decimal basicPay = queryParams.DaysWorked * actualDailyRate;

        // ---------------------------------------------------------
        // 2. LOAD HOLIDAYS AND ATTENDANCE
        // ---------------------------------------------------------

        var periodHolidays = await _context.Holidays
            .Where(h =>
                h.HolidayDate >= periodStartUtc &&
                h.HolidayDate <= periodEndUtc)
            .ToListAsync();

        var timeRecords = await _context.TimeRecords
            .Where(t =>
                t.EmployeeId == employeeId &&
                t.DateCreated >= periodStartUtc &&
                t.DateCreated <= periodEndUtc)
            .OrderBy(t => t.DateCreated)
            .ToListAsync();

        var groupedLogs = timeRecords
            .GroupBy(t => t.DateCreated.AddHours(8).Date);

        decimal sundayHoursTotal = 0m;
        decimal regularHolidayPay = 0m;
        decimal specialHolidayPay = 0m;

        var regularHolidayDatesWithAttendance = new HashSet<DateTime>();

        // Only pay unworked regular holidays that have already occurred.
        DateTime actualEndUtc = now < periodEndUtc ? now : periodEndUtc;
        DateTime actualEndPht = actualEndUtc.AddHours(8).Date;

        // ---------------------------------------------------------
        // 3. CALCULATE WORKED SUNDAY AND HOLIDAY PAY
        // ---------------------------------------------------------

        foreach (var group in groupedLogs)
        {
            DateTime dayDate = group.Key;

            var holiday = periodHolidays.FirstOrDefault(h =>
                h.HolidayDate.Date == dayDate);

            var dayLogs = group
                .OrderBy(t => t.DateCreated)
                .ToList();

            var firstIn = dayLogs.FirstOrDefault(t =>
                t.Type != null &&
                (t.Type.Equals("IN", StringComparison.OrdinalIgnoreCase) ||
                 t.Type.Equals("Time IN", StringComparison.OrdinalIgnoreCase)));

            var lastOut = dayLogs.LastOrDefault(t =>
                t.Type != null &&
                (t.Type.Equals("OUT", StringComparison.OrdinalIgnoreCase) ||
                 t.Type.Equals("Time OUT", StringComparison.OrdinalIgnoreCase)));

            DateTime? timeInUtc = firstIn?.DateCreated;
            DateTime? timeOutUtc = lastOut?.DateCreated;

            // Both IN and OUT are required for Sunday/holiday work pay.
            if (!timeInUtc.HasValue || !timeOutUtc.HasValue)
                continue;

            decimal hoursOnSite =
                (decimal)(timeOutUtc.Value - timeInUtc.Value).TotalHours;

            decimal qualifyingHours =
                Math.Min(Math.Max(hoursOnSite - 1.0m, 0m), 8.0m);

            if (qualifyingHours <= 0)
                continue;

            bool isSunday = dayDate.DayOfWeek == DayOfWeek.Sunday;

            if (holiday?.HolidayType == "Regular Holiday")
            {
                regularHolidayDatesWithAttendance.Add(dayDate);

                decimal multiplier = isSunday ? 2.60m : 2.00m;

                regularHolidayPay +=
                    (qualifyingHours / 8.0m) *
                    actualDailyRate *
                    multiplier;
            }
            else if (holiday?.HolidayType == "Special Non-Working Holiday")
            {
                decimal multiplier = isSunday ? 1.69m : 1.30m;

                specialHolidayPay +=
                    (qualifyingHours / 8.0m) *
                    actualDailyRate *
                    multiplier;
            }
            else if (isSunday)
            {
                // Ordinary Sunday only.
                // Sunday holidays are already included in their holiday pay.
                sundayHoursTotal += qualifyingHours;
            }
        }

        // ---------------------------------------------------------
        // 4. UNWORKED REGULAR HOLIDAY PAY
        // ---------------------------------------------------------

        int unworkedRegularHolidayDays = periodHolidays.Count(h =>
            h.HolidayType == "Regular Holiday" &&
            h.HolidayDate.Date <= actualEndPht &&
            !regularHolidayDatesWithAttendance.Contains(h.HolidayDate.Date));

        // Unworked regular holidays receive 100% only.
        // Worked regular holidays already receive their 200% / 260% rate.
        regularHolidayPay +=
            unworkedRegularHolidayDays * actualDailyRate;

        // ---------------------------------------------------------
        // 5. SUNDAY PAY
        // ---------------------------------------------------------

        decimal sundayPay =
            (sundayHoursTotal / 8.0m) *
            actualDailyRate *
            1.30m;

        // ---------------------------------------------------------
        // 6. APPROVED OVERTIME - FLAT 125%
        // ---------------------------------------------------------

        var approvedOvertimes = await _context.Overtimes
            .Where(o =>
                o.EmployeeId == employeeId &&
                o.Status == "Approved" &&
                o.OvertimeDate >= periodStartUtc &&
                o.OvertimeDate <= periodEndUtc)
            .ToListAsync();

        decimal overtimePay = 0m;

        foreach (var overtime in approvedOvertimes)
        {
            overtimePay +=
                overtime.OvertimeHours *
                hourlyRate *
                1.25m;
        }

        overtimePay = Math.Round(overtimePay, 2);

        // ---------------------------------------------------------
        // 7. APPROVED LEAVE
        // ---------------------------------------------------------

        decimal leavePay =
            (queryParams.ApprovedLeaveHours / 8.0m) *
            actualDailyRate;

        // ---------------------------------------------------------
        // 8. GROSS EARNINGS
        // ---------------------------------------------------------

        regularHolidayPay = Math.Round(regularHolidayPay, 2);
        specialHolidayPay = Math.Round(specialHolidayPay, 2);
        sundayPay = Math.Round(sundayPay, 2);

        decimal grossEarnings =
            basicPay +
            overtimePay +
            regularHolidayPay +
            specialHolidayPay +
            sundayPay +
            leavePay;

        // ---------------------------------------------------------
        // 9. DEDUCTIONS
        // ---------------------------------------------------------

        decimal lateDeduction =
            (queryParams.LateHours / 8.0m) * actualDailyRate;

        decimal undertimeDeduction =
            (queryParams.UndertimeHours / 8.0m) * actualDailyRate;

        decimal absentDeduction = 0m;

        // ---------------------------------------------------------
        // 10. GOVERNMENT CONTRIBUTIONS
        // ---------------------------------------------------------

        decimal sssDeduction = 0m;
        decimal philHealthDeduction = 0m;
        decimal pagIbigDeduction = 0m;

        if (employee.HasGovernmentDeductions)
        {
            decimal monthlySss = 720.0m;
            decimal monthlyPhilHealth = 360.0m;
            decimal monthlyPagIbig = 100.0m;

            if (employee.DeductionType == "Per Pay Period")
            {
                sssDeduction = monthlySss / 2.0m;
                philHealthDeduction = monthlyPhilHealth / 2.0m;
                pagIbigDeduction = monthlyPagIbig / 2.0m;
            }
            else if (employee.DeductionType == "Every 15th Pay Period")
            {
                if (queryParams.PayPeriod == "15th")
                {
                    sssDeduction = monthlySss;
                    philHealthDeduction = monthlyPhilHealth;
                    pagIbigDeduction = monthlyPagIbig;
                }
            }
            else
            {
                if (queryParams.PayPeriod != "15th")
                {
                    sssDeduction = monthlySss;
                    philHealthDeduction = monthlyPhilHealth;
                    pagIbigDeduction = monthlyPagIbig;
                }
            }
        }

        decimal totalGovtContributions =
            sssDeduction +
            philHealthDeduction +
            pagIbigDeduction;

        decimal totalDeductions =
            lateDeduction +
            undertimeDeduction +
            absentDeduction +
            queryParams.CashAdvanceDeduction +
            totalGovtContributions;

        decimal netReceivable = grossEarnings - totalDeductions;

        // ---------------------------------------------------------
        // 11. SAVE PAYSLIP
        // ---------------------------------------------------------

        var paySlip = new PaySlip
        {
            EmployeeId = employeeId,
            PayPeriod = periodName,
            PayPeriodEnd = periodEndUtc,

            DailySalary = employee.DailySalary,
            DailyAllowance = dailyAllowance,

            BasicPay = Math.Round(basicPay, 2),
            OvertimePay = Math.Round(overtimePay, 2),
            SundayPay = Math.Round(sundayPay, 2),
            RegularHolidayPay = Math.Round(regularHolidayPay, 2),
            SpecialHolidayPay = Math.Round(specialHolidayPay, 2),
            LeavePay = Math.Round(leavePay, 2),

            GrossEarnings = Math.Round(grossEarnings, 2),

            LateDeduction = Math.Round(lateDeduction, 2),
            UndertimeDeduction = Math.Round(undertimeDeduction, 2),
            AbsentDeduction = Math.Round(absentDeduction, 2),
            CashAdvanceDeduction = Math.Round(queryParams.CashAdvanceDeduction, 2),

            SssDeduction = Math.Round(sssDeduction, 2),
            PhilHealthDeduction = Math.Round(philHealthDeduction, 2),
            PagIbigDeduction = Math.Round(pagIbigDeduction, 2),
            GovernmentContributions = Math.Round(totalGovtContributions, 2),

            TotalDeductions = Math.Round(totalDeductions, 2),
            NetReceivable = Math.Round(netReceivable, 2),

            DateCreated = now
        };

        _context.PaySlips.Add(paySlip);

        // ---------------------------------------------------------
        // 12. CASH ADVANCE BALANCE REDUCTIONS
        // ---------------------------------------------------------

        if (queryParams.CashAdvanceDeduction > 0)
        {
            var activeAdvances = await _context.CashAdvances
                .Where(c =>
                    c.EmployeeId == employeeId &&
                    c.Status == "Active")
                .OrderBy(c => c.Date)
                .ToListAsync();

            decimal remainingDeductionToApply =
                queryParams.CashAdvanceDeduction;

            foreach (var advance in activeAdvances)
            {
                if (remainingDeductionToApply <= 0)
                    break;

                decimal currentBalance =
                    advance.RemainingBalance > 0
                        ? advance.RemainingBalance
                        : advance.CashAdvanceAmount;

                decimal deductionForThisRecord =
                    Math.Min(remainingDeductionToApply, currentBalance);

                advance.RemainingBalance =
                    currentBalance - deductionForThisRecord;

                remainingDeductionToApply -= deductionForThisRecord;

                if (advance.RemainingBalance <= 0)
                {
                    advance.RemainingBalance = 0;
                    advance.Status = "Paid";
                }
            }
        }

        // ---------------------------------------------------------
        // 13. NOTIFICATION
        // ---------------------------------------------------------

        _context.Notifications.Add(new Notification
        {
            EmployeeId = employeeId,
            Title = "New Pay Slip Available",
            Message = $"Your pay slip for the {periodName} has been generated.",
            Type = "Payroll"
        });

        await _context.SaveChangesAsync();

        // ---------------------------------------------------------
        // 14. RESPONSE
        // ---------------------------------------------------------

        return Ok(new
        {
            id = paySlip.Id,
            employeeName = $"{employee.LastName}, {employee.FirstName}",

            dailySalary = employee.DailySalary,
            dailyAllowance = dailyAllowance,

            basicPay = Math.Round(basicPay, 2),
            overtimePay = Math.Round(overtimePay, 2),
            sundayPay = Math.Round(sundayPay, 2),
            regularHolidayPay = Math.Round(regularHolidayPay, 2),
            specialHolidayPay = Math.Round(specialHolidayPay, 2),
            leavePay = Math.Round(leavePay, 2),

            grossEarnings = Math.Round(grossEarnings, 2),

            lateDeduction = Math.Round(lateDeduction, 2),
            undertimeDeduction = Math.Round(undertimeDeduction, 2),
            absentDeduction = Math.Round(absentDeduction, 2),
            cashAdvanceDeduction = Math.Round(queryParams.CashAdvanceDeduction, 2),

            sssDeduction = Math.Round(sssDeduction, 2),
            philHealthDeduction = Math.Round(philHealthDeduction, 2),
            pagIbigDeduction = Math.Round(pagIbigDeduction, 2),
            governmentContributions = Math.Round(totalGovtContributions, 2),

            totalDeductions = Math.Round(totalDeductions, 2),
            netReceivable = Math.Round(netReceivable, 2)
        });
    }

    [HttpGet("history/{employeeId}")]
    public async Task<IActionResult> GetPayrollHistory(int employeeId, [FromQuery] int page = 1, [FromQuery] int pageSize = 5)
    {
        var query = _context.PaySlips
            .Include(p => p.Employee)
            .Where(p => p.EmployeeId == employeeId)
            .OrderByDescending(p => p.DateCreated);

        int totalCount = await query.CountAsync();
        int totalPages = (int)Math.Ceiling(totalCount / (double)pageSize);

        var history = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(p => new
            {
                p.Id,
                p.PayPeriod,
                p.PayPeriodEnd,
                EmployeeName = p.Employee != null ? $"{p.Employee.LastName}, {p.Employee.FirstName}" : "",
                DailySalary = p.DailySalary > 0 ? p.DailySalary : (p.Employee != null ? p.Employee.DailySalary : 0),
                DailyAllowance = p.DailyAllowance > 0 ? p.DailyAllowance : (p.Employee != null ? p.Employee.DailyAllowance : 0),
                p.BasicPay,
                p.OvertimePay,
                p.SundayPay,
                p.RegularHolidayPay,
                p.SpecialHolidayPay,
                p.LeavePay,
                p.GrossEarnings,
                p.LateDeduction,
                p.UndertimeDeduction,
                p.AbsentDeduction,
                p.CashAdvanceDeduction,
                p.SssDeduction,
                p.PhilHealthDeduction,
                p.PagIbigDeduction,
                p.GovernmentContributions,
                p.TotalDeductions,
                p.NetReceivable
            })
            .ToListAsync();

        return Ok(new
        {
            items = history,
            totalCount,
            totalPages,
            currentPage = page
        });
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> DeletePaySlip(int id)
    {
        var paySlip = await _context.PaySlips.FindAsync(id);
        if (paySlip == null) return NotFound("Pay slip record not found.");

        if (paySlip.CashAdvanceDeduction > 0)
        {
            var employeeAdvances = await _context.CashAdvances
                .Where(c => c.EmployeeId == paySlip.EmployeeId)
                .OrderByDescending(c => c.Date)
                .ToListAsync();

            decimal amountToRestore = paySlip.CashAdvanceDeduction;

            foreach (var advance in employeeAdvances)
            {
                if (amountToRestore <= 0) break;

                decimal maxRestorable = advance.CashAdvanceAmount - advance.RemainingBalance;
                decimal restoreChunk = Math.Min(amountToRestore, maxRestorable);

                if (maxRestorable == 0 && advance.RemainingBalance == 0)
                {
                    restoreChunk = Math.Min(amountToRestore, advance.CashAdvanceAmount);
                }

                advance.RemainingBalance += restoreChunk;
                amountToRestore -= restoreChunk;

                if (advance.RemainingBalance > 0)
                {
                    advance.Status = "Active";
                }
            }
        }

        _context.PaySlips.Remove(paySlip);
        await _context.SaveChangesAsync();

        return Ok(new { message = "Pay slip record deleted successfully and cash advance balance restored." });
    }

    [HttpGet("status-summary")]
    public async Task<IActionResult> GetPayrollStatusSummary([FromQuery] string payPeriod = "15th")
    {
        string periodName = payPeriod == "15th" ? "15th Pay Period" : "End of Month Pay Period";
        var (_, windowEnd) = GetPayPeriodWindow(DateTime.UtcNow, payPeriod);

        // Find all employee IDs with generated payslips for this period and window
        var generatedSlips = await _context.PaySlips
            .Where(p => p.PayPeriod == periodName &&
                        p.PayPeriodEnd.Date == windowEnd.Date)
            .Select(p => p.EmployeeId)
            .Distinct()
            .ToListAsync();

        return Ok(generatedSlips);
    }

    private const string Navy = "#1F2A44";
    private const string Accent = "#F5A623";
    private const string AccentBg = "#FFF6E5";
    private const string Ink = "#1F2937";
    private const string Muted = "#6B7280";
    private const string Line = "#E5E7EB";
    private const string Zebra = "#F8FAFC";
    private const string Danger = "#B91C1C";
    private const string Success = "#047857";

    private static string Money(IFormattable value) =>
        "₱" + value.ToString("N2", CultureInfo.InvariantCulture);

    private static void InfoBlock(IContainer container, string label, string value, string? sub = null)
    {
        container.Column(c =>
        {
            c.Item().Text(label.ToUpper()).FontSize(7).SemiBold().LetterSpacing(0.08f).FontColor(Muted);
            c.Item().PaddingTop(2).Text(value).FontSize(11).Bold().FontColor(Ink);
            if (sub != null)
                c.Item().PaddingTop(1).Text(sub).FontSize(7.5f).FontColor(Muted);
        });
    }

    private static void Section(
        IContainer container,
        string title,
        (string Label, string Amount)[] items,
        string totalLabel,
        string totalAmount,
        string totalColor)
    {
        container.Border(1).BorderColor(Line)
            .CornerRadius(6)
            .Column(col =>
            {
                // Section header
                col.Item().Background(Navy).PaddingVertical(8).PaddingHorizontal(12)
                    .Text(title.ToUpper()).FontSize(8).Bold().LetterSpacing(0.08f).FontColor(Colors.White);

                // Zebra-striped line items
                for (int i = 0; i < items.Length; i++)
                {
                    var (label, amount) = items[i];
                    col.Item()
                        .Background(i % 2 == 0 ? Colors.White : Zebra)
                        .PaddingVertical(6).PaddingHorizontal(12)
                        .Row(r =>
                        {
                            r.RelativeItem().Text(label).FontSize(9).FontColor(Ink);
                            r.AutoItem().Text(amount).FontSize(9).FontColor(Ink);
                        });
                }

                // Total row
                col.Item().BorderTop(1.5f).BorderColor(Navy)
                    .Background(Zebra)
                    .PaddingVertical(8).PaddingHorizontal(12)
                    .Row(r =>
                    {
                        r.RelativeItem().Text(totalLabel).FontSize(9.5f).Bold().FontColor(Ink);
                        r.AutoItem().Text(totalAmount).FontSize(9.5f).Bold().FontColor(totalColor);
                    });
            });
    }

    [HttpGet("download-payslip/{idOrPeriod}")]
    public async Task<IActionResult> DownloadPayslipPdf(string idOrPeriod, [FromQuery] int? employeeId = null, [FromQuery] string? payPeriod = null)
    {
        PaySlip? payrollRecord = null;

        // Numeric database ID
        if (int.TryParse(idOrPeriod, out int recordId) && recordId != 999)
        {
            payrollRecord = await _context.PaySlips
                .Include(p => p.Employee)
                .FirstOrDefaultAsync(p => p.Id == recordId);
        }

        // Fallback: placeholder (999) or period name → lookup by employee & period
        if (payrollRecord == null && employeeId.HasValue)
        {
            string targetPeriod = payPeriod ?? (idOrPeriod.Contains("15th") ? "15th Pay Period" : "End of Month Pay Period");
            var (_, windowEnd) = GetPayPeriodWindow(DateTime.UtcNow, targetPeriod);

            payrollRecord = await _context.PaySlips
                .Include(p => p.Employee)
                .Where(p => p.EmployeeId == employeeId.Value &&
                            p.PayPeriod.ToLower().Contains(targetPeriod.ToLower()) &&
                            p.PayPeriodEnd.Date == windowEnd.Date)
                .OrderByDescending(p => p.DateCreated)
                .FirstOrDefaultAsync();
        }

        if (payrollRecord == null) return NotFound("Payslip record not found.");

        // Names / filename
        string employeeName = payrollRecord.Employee != null
            ? $"{payrollRecord.Employee.LastName}_{payrollRecord.Employee.FirstName}"
            : "Employee";

        string cleanEmployeeName = employeeName.Replace(" ", "_").Replace(",", "").Replace(".", "");
        string payslipType = payrollRecord.PayPeriod != null && payrollRecord.PayPeriod.Contains("15th") ? "15th" : "14-28";
        string currentDate = DateTime.UtcNow.ToString("yyyy-MM-dd");
        string filename = $"{cleanEmployeeName}_{payslipType}_{currentDate}.pdf";

        string displayName = employeeName.Replace("_", " ");
        string department = $"{payrollRecord.Employee?.OfficeType ?? "General"} Staff";
        string periodEnd = Convert.ToDateTime(payrollRecord.PayPeriodEnd).ToString("MMMM dd, yyyy", CultureInfo.InvariantCulture);
        string dailyRate = Money(payrollRecord.DailySalary + payrollRecord.DailyAllowance);

        var earnings = new (string, string)[]
        {
            ("Basic Pay",        Money(payrollRecord.BasicPay)),
            ("Overtime Pay",     Money(payrollRecord.OvertimePay)),
            ("Sunday Pay",       Money(payrollRecord.SundayPay)),
            ("Regular Holiday",  Money(payrollRecord.RegularHolidayPay)),
            ("Special Holiday",  Money(payrollRecord.SpecialHolidayPay)),
            ("Approved Leave",   Money(payrollRecord.LeavePay)),
        };

        var deductions = new (string, string)[]
        {
            ("Late / Undertime",                     Money(payrollRecord.LateDeduction + payrollRecord.UndertimeDeduction)),
            ("Absent Deductions",                    Money(payrollRecord.AbsentDeduction)),
            ("Cash Advance",                         Money(payrollRecord.CashAdvanceDeduction)),
            ("Govt (SSS / PhilHealth / Pag-IBIG)", Money(payrollRecord.GovernmentContributions)),
        };

        var document = Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(0); // full-bleed header band; padding is applied per section
                page.PageColor(Colors.White);
                // Font fallbacks so the ₱ glyph renders on Windows and Linux hosts
                page.DefaultTextStyle(x => x.FontFamily("Lato").FontSize(9).FontColor(Ink));

                // ── HEADER ───────────────────────────────────────
                page.Header().Column(header =>
                {
                    header.Item().Background(Navy).PaddingHorizontal(32).PaddingVertical(22).Row(row =>
                    {
                        row.RelativeItem().Column(col =>
                        {
                            col.Item().Text("Firefly Crafts PH").FontSize(18).Bold().FontColor(Colors.White);
                            col.Item().PaddingTop(2).Text("NXF Sticker Shop").FontSize(9).SemiBold().FontColor(Accent);
                            col.Item().PaddingTop(6).Text("Unit #26, 2nd Flr, J&G Bldg, H. Abellana St., Canduman, Mandaue City")
                                .FontSize(7.5f).FontColor(Colors.Grey.Lighten2);
                        });

                        row.ConstantItem(190).AlignRight().Column(col =>
                        {
                            col.Item().AlignRight().Text("PAYSLIP").FontSize(24).Bold().LetterSpacing(0.1f).FontColor(Colors.White);
                            col.Item().AlignRight().PaddingTop(2).Text(payrollRecord.PayPeriod ?? "").FontSize(9).SemiBold().FontColor(Accent);
                            col.Item().AlignRight().Text($"Period ending {periodEnd}").FontSize(8).FontColor(Colors.Grey.Lighten2);
                        });
                    });

                    header.Item().Height(4).Background(Accent);
                });

                // ── CONTENT ──────────────────────────────────────
                page.Content().PaddingHorizontal(32).PaddingVertical(22).Column(col =>
                {
                    col.Spacing(18);

                    // Employee summary card
                    col.Item()
                        .Background(Zebra)
                        .BorderLeft(4).BorderColor(Accent)
                        .Border(1).BorderColor(Line)
                        .Padding(14)
                        .Row(row =>
                        {
                            row.RelativeItem(3).Element(e => InfoBlock(e, "Employee", displayName));
                            row.RelativeItem(2).Element(e => InfoBlock(e, "Department", department));
                            row.RelativeItem(2).Element(e => InfoBlock(
                                e, "Daily Rate", dailyRate,
                                $"Base {Money(payrollRecord.DailySalary)} + Allow. {Money(payrollRecord.DailyAllowance)}"));
                        });

                    // Earnings & deductions side by side
                    col.Item().Row(row =>
                    {
                        row.Spacing(14);

                        row.RelativeItem().Element(e => Section(
                            e, "Earnings & Additions", earnings,
                            "Gross Earnings", Money(payrollRecord.GrossEarnings), Success));

                        row.RelativeItem().Element(e => Section(
                            e, "Deductions & Contributions", deductions,
                            "Total Deductions", Money(payrollRecord.TotalDeductions), Danger));
                    });

                    // Net pay banner
                    col.Item()
                        .Background(Navy)
                        .CornerRadius(8)
                        .Padding(18)
                        .Row(row =>
                        {
                            row.RelativeItem().Column(c =>
                            {
                                c.Item().Text("NET RECEIVABLE PAY").FontSize(10).Bold().LetterSpacing(0.08f).FontColor(Accent);
                                c.Item().PaddingTop(2).Text("Total take-home pay for this pay period")
                                    .FontSize(8).FontColor(Colors.Grey.Lighten2);
                            });

                            row.AutoItem().AlignMiddle().Text(Money(payrollRecord.NetReceivable))
                                .FontSize(22).Bold().FontColor(Colors.White);
                        });

                    // Signatures
                    col.Item().PaddingTop(28).Row(row =>
                    {
                        row.Spacing(50);

                        foreach (var label in new[] { "Employee Signature", "Authorized by (Employer)" })
                        {
                            row.RelativeItem().Column(c =>
                            {
                                c.Item().BorderBottom(1).BorderColor(Muted).Height(28);
                                c.Item().PaddingTop(4).AlignCenter().Text(label).FontSize(8).FontColor(Muted);
                            });
                        }
                    });
                });

                // ── FOOTER ───────────────────────────────────────
                page.Footer().PaddingHorizontal(32).PaddingBottom(16).Column(f =>
                {
                    f.Item().LineHorizontal(0.75f).LineColor(Line);
                    f.Item().PaddingTop(6).Row(row =>
                    {
                        row.RelativeItem().Text("Confidential — for the named employee only. Please report any discrepancies to HR.")
                            .FontSize(7).FontColor(Muted);

                        row.AutoItem().Text(text =>
                        {
                            text.DefaultTextStyle(s => s.FontSize(7).FontColor(Muted));
                            text.Span($"Generated {DateTime.UtcNow:MMM dd, yyyy}  •  Page ");
                            text.CurrentPageNumber();
                            text.Span(" of ");
                            text.TotalPages();
                        });
                    });
                });
            });
        });

        byte[] pdfBytes = document.GeneratePdf();
        return File(pdfBytes, "application/pdf", filename);
    }

    [HttpGet("download-payslip/employee/{employeeId}")]
    public async Task<IActionResult> DownloadPayslipByEmployeePdf(int employeeId, [FromQuery] string payPeriod = "15th")
    {
        string periodName = payPeriod.Contains("15th") ? "15th Pay Period" : "End of Month Pay Period";
        var (_, windowEnd) = GetPayPeriodWindow(DateTime.UtcNow, payPeriod);

        var payrollRecord = await _context.PaySlips
            .Include(p => p.Employee)
            .Where(p => p.EmployeeId == employeeId &&
                        p.PayPeriod == periodName &&
                        p.PayPeriodEnd.Date == windowEnd.Date)
            .OrderByDescending(p => p.DateCreated)
            .FirstOrDefaultAsync();

        if (payrollRecord == null) return NotFound("Payslip record not found for this period.");

        return await DownloadPayslipPdf(payrollRecord.Id.ToString());
    }
}