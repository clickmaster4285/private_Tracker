using AlphaAITracker.Service;
using Xunit;

namespace client.Tests;

/// <summary>Face Gate one-time password: what the service accepts from the gate screen and the server.</summary>
public class FaceGateOtpTests
{
    [Theory]
    [InlineData("12345678", "12345678")]
    [InlineData("1234 5678", "12345678")]
    [InlineData(" 1234-5678 ", "12345678")]
    [InlineData("1234567", "")]
    [InlineData("123456789", "")]
    [InlineData("1234567a", "")]
    [InlineData("1234_5678", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void NormalizeOtp_DigitsOnly(string? raw, string expected) =>
        Assert.Equal(expected, FaceGate.NormalizeOtp(raw));

    [Fact]
    public void Reply_Accepted_GivesTheEmployee()
    {
        var r = FaceGate.ParseOtpReply("""{"ok":true,"employeeId":"EMP-10002","windowsUser":"Amir"}""");
        Assert.True(r.Ok);
        Assert.Equal("EMP-10002", r.EmployeeId);
        Assert.Equal("", r.Message);
    }

    [Fact]
    public void Reply_Refused_GivesTheMessage()
    {
        var r = FaceGate.ParseOtpReply("""{"ok":false,"error":"locked","message":"Too many wrong passwords."}""");
        Assert.False(r.Ok);
        Assert.Equal("", r.EmployeeId);
        Assert.Equal("Too many wrong passwords.", r.Message);
    }

    [Theory]
    [InlineData("""{"ok":true}""")]                       // accepted but no employee → not accepted
    [InlineData("""{"ok":true,"employeeId":""}""")]
    [InlineData("""{"ok":"true","employeeId":"EMP-1"}""")] // ok must be the JSON value true
    [InlineData("""["ok"]""")]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData(null)]
    public void Reply_AnythingElse_IsNotAccepted(string? body)
    {
        var r = FaceGate.ParseOtpReply(body);
        Assert.False(r.Ok);
        Assert.Equal("", r.EmployeeId);
    }
}
