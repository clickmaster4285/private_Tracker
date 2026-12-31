using AlphaAITracker.Service;
using Xunit;

namespace client.Tests;

/// <summary>Saved employee → Windows account list used by the Face Gate when the PC starts offline.</summary>
public class FaceGateUsersTests
{
    [Fact]
    public void RoundTrip_KeepsEveryEmployee()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CIIS-0018"] = "Sohaib",
            ["CIIS-0017"] = "umer",
        };
        var back = FaceGate.ParseUsers(FaceGate.SerializeUsers(map, DateTimeOffset.UtcNow));
        Assert.Equal(2, back.Count);
        Assert.Equal("Sohaib", back["ciis-0018"]);
        Assert.Equal("umer", back["CIIS-0017"]);
    }

    [Fact]
    public void Parse_SkipsBadEntries()
    {
        var back = FaceGate.ParseUsers("""{"employees":[{"employeeId":"A","windowsUser":""},{"employeeId":"","windowsUser":"x"},7,{"employeeId":"B","windowsUser":"bob"}]}""");
        Assert.Single(back);
        Assert.Equal("bob", back["B"]);
    }

    [Fact]
    public void Parse_WrongShape_IsEmpty()
    {
        Assert.Empty(FaceGate.ParseUsers("""{"employees":{}}"""));
        Assert.Empty(FaceGate.ParseUsers("[]"));
    }
}
