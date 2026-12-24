namespace OsuLocalProfiles.Tests;

public sealed class IdleMemoryTests
{
    private const long MB = 1024 * 1024;

    [Theory]
    // Plenty used since the last time, and quiet since the last look.
    [InlineData(600, 600, 0, true)]
    // Still busy: allocating since the last look.
    [InlineData(600, 580, 0, false)]
    // Quiet, but nothing worth giving back since the last time.
    [InlineData(610, 610, 600, false)]
    // The next burst counts from there.
    [InlineData(630, 629, 600, true)]
    public void Memory_is_given_back_only_when_quiet_after_real_work(long allocated, long lastSeen, long lastTrim, bool due) =>
        Assert.Equal(due, IdleMemory.Due(allocated * MB, lastSeen * MB, lastTrim * MB));
}
