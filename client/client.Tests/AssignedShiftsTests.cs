using AlphaAITracker.Service;
using Xunit;

namespace client.Tests;

/// <summary>
/// GET /machines/self/shifts: the PC stores the shift of every employee assigned to it, so the
/// Face Gate can refuse "no shift" / "outside shift" for someone who never signed in here.
/// </summary>
public class AssignedShiftsTests
{
    private const string Schedule =
        "{\"timezone\":\"Asia/Karachi\",\"weeklyPattern\":{\"mon\":\"09:00-17:00\"},\"datedShifts\":true," +
        "\"shifts\":[{\"date\":\"2026-12-30\",\"start\":\"09:00\",\"end\":\"17:00\"}],\"extensions\":[]}";

    [Fact]
    public void Reads_shift_no_shift_and_skips_broken_entries()
    {
        var json = "{\"shifts\":[" +
                   "{\"employeeId\":\"CIIS-0018\",\"noShift\":false,\"schedule\":" + Schedule + "}," +
                   "{\"employeeId\":\"CIIS-0017\",\"noShift\":true,\"schedule\":null}," +
                   "{\"employeeId\":\"\",\"noShift\":true}," +                         // no id
                   "{\"employeeId\":\"CIIS-0019\",\"noShift\":false,\"schedule\":null}" + // no schedule, not "no shift"
                   "]}";

        var list = LogonHoursWorker.ParseAssignedShifts(json);

        Assert.Equal(2, list.Count);
        Assert.Equal("CIIS-0018", list[0].EmployeeId);
        Assert.False(list[0].NoShift);
        Assert.NotNull(LogonHoursWorker.ParseShift(list[0].ScheduleJson!)); // stored exactly like /schedules/me
        Assert.Equal("CIIS-0017", list[1].EmployeeId);
        Assert.True(list[1].NoShift);
        Assert.Null(list[1].ScheduleJson);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"shifts\":{}}")]
    public void Unreadable_answer_stores_nothing(string json) =>
        Assert.Empty(LogonHoursWorker.ParseAssignedShifts(json));
}
