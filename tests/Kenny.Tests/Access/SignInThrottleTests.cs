using Kenny.Core.Access;

namespace Kenny.Tests.Access;

public sealed class SignInThrottleTests
{
    static readonly DateTimeOffset Start = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Username_is_blocked_after_five_failures_whatever_the_case()
    {
        var throttle = new SignInThrottle(new FixedTime(Start));
        for (var i = 0; i < SignInThrottle.UserLimit - 1; i++)
            throttle.Failed("a", "erika");
        Assert.False(throttle.IsBlocked("b", "erika"));

        throttle.Failed("c", "ERIKA");

        Assert.True(throttle.IsBlocked("d", "Erika"));
        Assert.False(throttle.IsBlocked("d", "max"));
    }

    [Fact]
    public void Block_ends_when_the_failures_leave_the_window()
    {
        var time = new FixedTime(Start);
        var throttle = new SignInThrottle(time);
        for (var i = 0; i < SignInThrottle.UserLimit; i++)
            throttle.Failed("a", "erika");

        time.Now = Start + SignInThrottle.Window;

        Assert.False(throttle.IsBlocked("a", "erika"));
    }

    [Fact]
    public void Client_is_blocked_after_twenty_failures_across_usernames()
    {
        var throttle = new SignInThrottle(new FixedTime(Start));
        for (var i = 0; i < SignInThrottle.ClientLimit; i++)
            throttle.Failed("192.0.2.1", $"user{i}");

        Assert.True(throttle.IsBlocked("192.0.2.1", "someone"));
        Assert.False(throttle.IsBlocked("192.0.2.2", "someone"));
    }

    [Fact]
    public void Successful_sign_in_clears_the_usernames_failures()
    {
        var throttle = new SignInThrottle(new FixedTime(Start));
        for (var i = 0; i < SignInThrottle.UserLimit - 1; i++)
            throttle.Failed("a", "erika");

        throttle.Succeeded("erika");
        throttle.Failed("a", "erika");

        Assert.False(throttle.IsBlocked("b", "erika"));
    }
}
