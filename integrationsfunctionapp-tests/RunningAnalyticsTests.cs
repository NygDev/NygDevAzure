using System.Text.Json;
using ApiFunctionApp.Running;
using Xunit;

namespace IntegrationsFunctionApp.Tests;

/// <summary>
/// The chart arithmetic, from workouts as the container holds them to the
/// document the page draws. The cases here are the ones a wrong answer to
/// would still look like a plausible chart.
/// </summary>
public sealed class RunningAnalyticsTests
{
    [Fact]
    public void A_week_without_running_is_a_zero_and_counts_in_the_average()
    {
        var weeks = Build(asOf: new(2026, 9, 24), Run(new(2026, 9, 1), km: 10), Run(new(2026, 9, 23), km: 6))
            .WeeklyVolume.Weeks;

        Assert.Equal([10, 0, 0, 6], weeks.Select(week => week.Km));

        // Nothing until there are four weeks to average.
        Assert.Equal([null, null, null, 4], weeks.Select(week => week.Rolling4WeekAvgKm));
    }

    [Fact]
    public void The_days_around_new_year_are_one_week()
    {
        var weeks = Build(
                asOf: new(2027, 1, 4),
                Run(new(2026, 12, 31)),
                Run(new(2027, 1, 2)),
                Run(new(2027, 1, 4)))
            .WeeklyVolume.Weeks;

        Assert.Equal([("2026-W53", 2), ("2027-W01", 1)], weeks.Select(week => (week.IsoWeek, week.Runs)));
    }

    [Fact]
    public void The_workload_ratio_waits_for_a_full_month_then_flags_a_spike()
    {
        var start = new DateOnly(2026, 6, 1);
        var month = Enumerable.Range(0, 28).Select(day => Run(start.AddDays(day), km: 5));
        var spike = Enumerable.Range(28, 7).Select(day => Run(start.AddDays(day), km: 12));

        var acwr = Build(asOf: start.AddDays(34), [.. month, .. spike]).Acwr;

        // Day 28 is the first with 28 days behind it, and steady is 1.
        Assert.Equal(start.AddDays(27), acwr.Points[0].Date);
        Assert.Equal(1, acwr.Points[0].Ratio);
        Assert.False(acwr.Points[0].Flagged);

        // 84 km in the last week, against (21 × 5 + 84) ÷ 4 = 47.25.
        Assert.Equal(84, acwr.Current!.AcuteKm);
        Assert.Equal(47.25, acwr.Current.ChronicKm);
        Assert.Equal(1.778, acwr.Current.Ratio);
        Assert.True(acwr.Current.Flagged);
    }

    [Fact]
    public void The_series_reach_today_rather_than_the_last_run()
    {
        var acwr = Build(asOf: new(2026, 9, 30), Run(new(2026, 8, 1), km: 10)).Acwr;

        Assert.Equal(new DateOnly(2026, 9, 30), acwr.Current!.Date);

        // A month without running leaves nothing to divide by.
        Assert.Null(acwr.Current.Ratio);
        Assert.False(acwr.Current.Flagged);
    }

    [Fact]
    public void No_runs_is_an_empty_document_of_the_same_shape()
    {
        var document = Build(asOf: new(2026, 9, 1));

        Assert.Empty(document.WeeklyVolume.Weeks);
        Assert.Empty(document.Acwr.Points);
        Assert.Null(document.Acwr.Current);
        Assert.Equal(["easy", "moderate", "threshold", "hard", "long"], document.Pace.Series.Select(s => s.RunType));
    }

    [Theory]
    [InlineData(75, 10, 0, 1, RunType.Long)] // long by time, however hard it was
    [InlineData(60, 15, 1, 0, RunType.Long)] // or by distance
    [InlineData(30, 5, 0.5, 0.5, RunType.Hard)] // the harder band wins a tie
    [InlineData(30, 5, 0.6, 0.4, RunType.Easy)]
    [InlineData(30, 5, 0, 0, RunType.Moderate)] // no zones recorded, so no claim
    public void A_run_is_named_for_its_length_then_its_hardest_half(
        double minutes, double km, double easyShare, double hardShare, RunType expected)
    {
        var zones = ZoneDurations.Empty with
        {
            Zone2 = TimeSpan.FromMinutes(minutes * easyShare),
            Zone4 = TimeSpan.FromMinutes(minutes * hardShare),
        };

        Assert.Equal(expected, RunTypes.Classify(TimeSpan.FromMinutes(minutes), km, zones));
    }

    [Fact]
    public void A_run_belongs_to_the_day_it_was_where_it_was_run()
    {
        // Half past midnight in Oslo, and still the day before in UTC.
        Assert.True(RunningWorkout.TryRead(Workout("2026-09-03T22:30:00.000Z"), out var run, out _));

        Assert.Equal(new DateOnly(2026, 9, 4), run.LocalDate);
    }

    [Fact]
    public void A_workout_WHOOP_has_not_scored_is_skipped_with_a_reason()
    {
        var unscored = JsonSerializer.SerializeToElement(new { id = "w", started_at = "2026-09-03T16:00:00Z" });

        Assert.False(RunningWorkout.TryRead(unscored, out _, out var reason));
        Assert.Equal("no_score", reason);
    }

    private static RunningDashboardDocument Build(DateOnly asOf, params RunningWorkout[] runs) =>
        RunningAnalytics.Build(
            runs,
            new Dictionary<string, int>(),
            asOf,
            new DateTimeOffset(asOf, TimeOnly.MinValue, TimeSpan.Zero));

    private static RunningWorkout Run(DateOnly date, double km = 5)
    {
        Assert.True(
            RunningWorkout.TryRead(Workout($"{date:yyyy-MM-dd}T16:00:00.000Z", km), out var run, out var reason),
            reason);

        return run;
    }

    /// <summary>A half-hour run in zone 2, as RunningWorkoutStore's query projects it.</summary>
    private static JsonElement Workout(string startedAt, double km = 5) =>
        JsonSerializer.SerializeToElement(new
        {
            id = $"workout-{startedAt}",
            started_at = startedAt,
            ended_at = DateTimeOffset.Parse(startedAt).AddMinutes(30),
            timezone_offset = "+02:00",
            score = new
            {
                distance_meter = km * 1000,
                average_heart_rate = 140,
                zone_durations = new { zone_two_milli = 1_800_000 },
            },
        });
}
