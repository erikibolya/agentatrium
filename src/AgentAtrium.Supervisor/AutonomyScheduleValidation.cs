using AgentAtrium.Core.Domain;

namespace AgentAtrium.Supervisor;

/// <summary>
/// Shared server-side validation for a schedule start. The rendered dialog performs the same
/// checks for an immediate error summary, but the runner calls this before persisting anything so
/// an HTTP caller cannot bypass the bounds.
/// </summary>
public static class AutonomyScheduleValidation
{
    public static IReadOnlyList<AutonomyValidationIssue> Validate(StartAutonomyScheduleRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var issues = new List<AutonomyValidationIssue>();

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            issues.Add(new AutonomyValidationIssue("name", "Give the schedule a name."));
        }
        else if (request.Name.Length > AutonomyScheduleLimits.MaxNameLength)
        {
            issues.Add(new AutonomyValidationIssue(
                "name",
                $"The schedule name must be at most {AutonomyScheduleLimits.MaxNameLength} characters."));
        }

        if (request.Objective.Length > AutonomyScheduleLimits.MaxObjectiveLength)
        {
            issues.Add(new AutonomyValidationIssue(
                "objective",
                $"The objective must be at most {AutonomyScheduleLimits.MaxObjectiveLength} characters."));
        }

        if (string.IsNullOrWhiteSpace(request.TimeZoneId))
        {
            issues.Add(new AutonomyValidationIssue("timezone", "Choose an IANA timezone."));
        }

        if (!AutonomyScheduleLimits.IsValidDuration(request.DurationMinutes))
        {
            issues.Add(new AutonomyValidationIssue(
                "duration",
                $"Session length must be between {AutonomyScheduleLimits.MinDurationMinutes} and {AutonomyScheduleLimits.MaxDurationMinutes} minutes."));
        }

        if (!AutonomyScheduleLimits.IsValidMaxProposals(request.MaxProposals))
        {
            issues.Add(new AutonomyValidationIssue(
                "maxProposals",
                $"Max proposals must be between {AutonomyScheduleLimits.MinMaxProposals} and {AutonomyScheduleLimits.MaxMaxProposals}."));
        }

        if (!AutonomyScheduleLimits.IsValidBudgetCap(request.BudgetCapUsd))
        {
            issues.Add(new AutonomyValidationIssue(
                "budgetCap",
                $"Budget cap must be between ${AutonomyScheduleLimits.MinBudgetCapUsd:0.00} and ${AutonomyScheduleLimits.MaxBudgetCapUsd:0.00}."));
        }

        if (request.EndAt is { } end && end <= request.StartAt)
        {
            issues.Add(new AutonomyValidationIssue("end", "End must be after start."));
        }

        switch (request.Recurrence)
        {
            case AutonomyRecurrence.Interval:
                if (request.IntervalMinutes is not { } interval
                    || !AutonomyScheduleLimits.IsValidInterval(interval))
                {
                    issues.Add(new AutonomyValidationIssue(
                        "cadence",
                        $"An interval cadence needs a positive interval between {AutonomyScheduleLimits.MinIntervalMinutes} and {AutonomyScheduleLimits.MaxIntervalMinutes} minutes."));
                }

                break;
            case AutonomyRecurrence.Weekly:
                if (request.DaysOfWeek == AutonomyWeekday.None)
                {
                    issues.Add(new AutonomyValidationIssue(
                        "cadence",
                        "A weekly schedule needs at least one weekday."));
                }

                break;
            case AutonomyRecurrence.OneOff:
            case AutonomyRecurrence.Daily:
                break;
            default:
                issues.Add(new AutonomyValidationIssue("cadence", "Choose a supported cadence."));
                break;
        }

        if (issues.Count > 0)
        {
            return issues;
        }

        // The pure calculator owns the timezone and occurrence-window rules. It is used here so a
        // bad IANA id or an inverted window is refused before a row is written.
        var schedule = new AutonomySchedule
        {
            Name = request.Name,
            Objective = request.Objective,
            Recurrence = request.Recurrence,
            TimeZoneId = request.TimeZoneId,
            StartAt = request.StartAt,
            EndAt = request.EndAt,
            DurationMinutes = request.DurationMinutes,
            MaxProposals = request.MaxProposals,
            BudgetCapUsd = request.BudgetCapUsd,
            IntervalMinutes = request.IntervalMinutes,
            DaysOfWeek = request.DaysOfWeek
        };

        try
        {
            AutonomyScheduleCalculator.Validate(schedule);
        }
        catch (ArgumentException exception)
        {
            var field = exception.ParamName switch
            {
                nameof(schedule.TimeZoneId) or "timeZoneId" => "timezone",
                nameof(schedule.DaysOfWeek) => "cadence",
                nameof(schedule.IntervalMinutes) => "cadence",
                _ => "end"
            };

            issues.Add(new AutonomyValidationIssue(field, exception.Message));
        }

        return issues;
    }
}
