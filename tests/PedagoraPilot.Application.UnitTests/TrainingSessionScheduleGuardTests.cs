using PedagoraPilot.Application.Training.Delivery;
using Xunit;
using PedagoraPilot.Application.Common.Errors;

namespace PedagoraPilot.Application.UnitTests;

public sealed class TrainingSessionScheduleGuardTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 17, 8, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, 60, 30, 90, true)]
    [InlineData(0, 60, 0, 60, true)]
    [InlineData(0, 60, 60, 120, false)]
    [InlineData(60, 120, 0, 60, false)]
    [InlineData(0, 120, 30, 60, true)]
    [InlineData(30, 60, 0, 120, true)]
    public void Intervals_are_half_open(int existingStart, int existingEnd, int proposedStart, int proposedEnd, bool expected)
    {
        Assert.Equal(expected, TrainingSessionScheduleGuard.Overlaps(
            Start.AddMinutes(existingStart), Start.AddMinutes(existingEnd),
            Start.AddMinutes(proposedStart), Start.AddMinutes(proposedEnd)));
    }

    [Fact]
    public void Timezone_offsets_are_compared_as_instants()
    {
        Assert.True(TrainingSessionScheduleGuard.Overlaps(
            new DateTimeOffset(2026, 11, 17, 9, 0, 0, TimeSpan.FromHours(1)),
            new DateTimeOffset(2026, 11, 17, 10, 0, 0, TimeSpan.FromHours(1)),
            Start.AddMinutes(30), Start.AddMinutes(90)));
    }

    [Fact]
    public void Current_minute_is_accepted_but_a_past_minute_is_not()
    {
        var now = Start.AddSeconds(35);
        Assert.Equal(Start, TrainingSessionScheduleGuard.CurrentMinute(now));
        TrainingSessionScheduleGuard.EnsureCreationWindow(Start, Start.AddHours(1), now);
        TrainingSessionScheduleGuard.EnsureCreationWindow(Start.AddDays(1), Start.AddDays(1).AddHours(1), now);
        Assert.Throws<ConflictApplicationException>(() => TrainingSessionScheduleGuard.EnsureCreationWindow(Start.AddMinutes(-1), Start.AddHours(1), now));
    }

    [Fact]
    public void Start_window_rejects_early_start_and_expired_slot()
    {
        var end = Start.AddHours(2);
        Assert.False(TrainingSessionScheduleGuard.IsStartWindow(Start, end, Start.AddSeconds(-1)));
        Assert.True(TrainingSessionScheduleGuard.IsStartWindow(Start, end, Start));
        Assert.True(TrainingSessionScheduleGuard.IsStartWindow(Start, end, end.AddSeconds(-1)));
        Assert.False(TrainingSessionScheduleGuard.IsStartWindow(Start, end, end));
    }
}
