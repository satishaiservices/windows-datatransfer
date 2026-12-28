using SetuLAN.Desktop.Models;
using SetuLAN.Desktop.Services;
using Xunit;

namespace SetuLAN.Tests;

public class SessionSecurityServiceTests
{
    [Fact]
    public void StartSession_GeneratesFourDigitPinAndPairingUrl()
    {
        using var svc = new SessionSecurityService();
        var state = svc.StartSession("192.168.1.42", 8080);

        Assert.True(state.IsActive);
        Assert.Equal(4, state.Pin.Length);
        Assert.True(state.Pin.All(char.IsDigit));
        Assert.StartsWith("http://192.168.1.42:8080/", state.PairingUrl);
    }

    [Fact]
    public void AttemptPair_LocksOutAfterFiveConsecutiveFailuresFor30Seconds()
    {
        var now = DateTimeOffset.UtcNow;
        using var svc = new SessionSecurityService(
            maxFailedAttempts: 5,
            lockoutDuration: TimeSpan.FromSeconds(30),
            utcNow: () => now);
        var state = svc.StartSession("127.0.0.1", 8080);
        var wrongPin = state.Pin == "0000" ? "1111" : "0000";

        for (int i = 1; i <= 4; i++)
        {
            var fail = svc.AttemptPair("192.168.1.9", wrongPin);
            Assert.Equal(PairAttemptResultKind.InvalidPin, fail.Kind);
            Assert.Equal(5 - i, fail.AttemptsRemaining);
        }

        var locked = svc.AttemptPair("192.168.1.9", wrongPin);
        Assert.Equal(PairAttemptResultKind.Locked, locked.Kind);
        Assert.Equal(30, locked.RetryAfterSeconds);

        // Even the right PIN is blocked while locked out
        var blockedGood = svc.AttemptPair("192.168.1.9", state.Pin);
        Assert.Equal(PairAttemptResultKind.Locked, blockedGood.Kind);

        // After 31 seconds, pairing succeeds again
        now = now.AddSeconds(31);
        var ok = svc.AttemptPair("192.168.1.9", state.Pin);
        Assert.Equal(PairAttemptResultKind.Success, ok.Kind);
        Assert.False(string.IsNullOrWhiteSpace(ok.Token));
        Assert.True(svc.ValidateToken(ok.Token));
    }

    [Fact]
    public void AttemptPair_EnforcesStrictlyOneToOneActiveToken()
    {
        using var svc = new SessionSecurityService();
        var state = svc.StartSession("127.0.0.1", 8080);

        var first = svc.AttemptPair("peer-a", state.Pin);
        var second = svc.AttemptPair("peer-b", state.Pin);

        Assert.Equal(PairAttemptResultKind.Success, first.Kind);
        Assert.Equal(PairAttemptResultKind.Success, second.Kind);
        Assert.False(svc.ValidateToken(first.Token));
        Assert.True(svc.ValidateToken(second.Token));
    }

    [Fact]
    public void ResetSession_CancelsActiveCtsClearsTokensRotatesPinAndUrl()
    {
        using var svc = new SessionSecurityService();
        var initial = svc.StartSession("127.0.0.1", 8080);
        var pair = svc.AttemptPair("peer-1", initial.Pin);
        Assert.True(svc.ValidateToken(pair.Token));

        var transferCts = svc.RegisterTransferCancellation(CancellationToken.None);
        Assert.False(transferCts.IsCancellationRequested);

        var afterReset = svc.ResetSession();

        Assert.True(transferCts.IsCancellationRequested);
        Assert.False(svc.ValidateToken(pair.Token));
        Assert.Equal(4, afterReset.Pin.Length);
        Assert.NotEqual(initial.PairingUrl, afterReset.PairingUrl);
        Assert.False(afterReset.IsPaired);
    }

    [Fact]
    public void InactivityTimer_ResetsOnTouchActivityAndAutoStopsAfterFiveMinutes()
    {
        var now = DateTimeOffset.UtcNow;
        using var svc = new SessionSecurityService(
            inactivityTimeout: TimeSpan.FromMinutes(5),
            utcNow: () => now);
        svc.StartSession("127.0.0.1", 8080);

        bool timedOutEventFired = false;
        svc.SessionAutoTimedOut += () => timedOutEventFired = true;

        now = now.AddMinutes(4);
        Assert.False(svc.CheckInactivityTimeout());

        // Simulate streamed chunk resetting the 5-minute timer
        svc.TouchActivity();
        now = now.AddMinutes(4);
        Assert.False(svc.CheckInactivityTimeout());
        Assert.True(svc.IsActive);

        // Advance past 5 full minutes with no activity
        now = now.AddMinutes(1).AddSeconds(1);
        Assert.True(svc.CheckInactivityTimeout());
        Assert.False(svc.IsActive);
        Assert.True(timedOutEventFired);
    }

    [Fact]
    public void RegisterSharedPath_MapsToUuidAndRejectsExecutables()
    {
        var tempDir = Directory.CreateTempSubdirectory("setulan_allowlist_");
        try
        {
            var goodFile = Path.Combine(tempDir.FullName, "notes.txt");
            var badFile = Path.Combine(tempDir.FullName, "malware.exe");
            File.WriteAllText(goodFile, "hello");
            File.WriteAllText(badFile, "bad");

            using var svc = new SessionSecurityService();
            var shared = svc.RegisterSharedPath(goodFile);
            Assert.NotNull(shared);
            Assert.True(Guid.TryParse(shared.Id, out _));
            Assert.Null(svc.RegisterSharedPath(badFile));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }
}
