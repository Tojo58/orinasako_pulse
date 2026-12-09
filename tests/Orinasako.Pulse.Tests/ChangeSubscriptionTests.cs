using Orinasako.Pulse.Contracts;
using Orinasako.Pulse.Service;

namespace Orinasako.Pulse.Tests;

public sealed class ChangeSubscriptionTests
{
    private static PulseChange Change(int index) =>
        new(PulseChangeKind.MetricsChanged, $"disk-{index}", PulseHealth.Healthy, PulseHealth.Healthy, DateTimeOffset.UnixEpoch);

    [Fact]
    public void ContinuousSubscriptionsReceiveEveryChangeInOrder()
    {
        var hub = new PulseChangeHub();
        using var first = hub.Subscribe();
        using var second = hub.Subscribe();
        for (var index = 0; index < 100; index++) hub.Publish(Change(index));
        foreach (var subscription in new[] { first, second })
        {
            for (var index = 0; index < 100; index++)
            {
                Assert.True(subscription.Reader.TryRead(out var change));
                Assert.Equal($"disk-{index}", change.DeviceId);
            }
            Assert.False(subscription.Reader.TryRead(out _));
            Assert.False(subscription.Overflowed);
        }
    }

    [Fact]
    public async Task SlowSubscriberIsClosedAsOverflowedWithoutAffectingOthers()
    {
        var hub = new PulseChangeHub();
        using var slow = hub.Subscribe();
        using var fast = hub.Subscribe();
        var received = 0;
        for (var index = 0; index < 600; index++)
        {
            hub.Publish(Change(index));
            while (fast.Reader.TryRead(out _)) received++;
        }
        Assert.Equal(600, received);
        Assert.True(slow.Overflowed);
        Assert.False(fast.Overflowed);
        Assert.Equal(1, hub.Subscribers);
        var drained = 0;
        await foreach (var _ in slow.Reader.ReadAllAsync()) drained++;
        Assert.True(drained < 600);
    }

    [Fact]
    public void DisposedSubscriptionStopsReceiving()
    {
        var hub = new PulseChangeHub();
        var subscription = hub.Subscribe();
        Assert.Equal(1, hub.Subscribers);
        subscription.Dispose();
        Assert.Equal(0, hub.Subscribers);
        hub.Publish(Change(1));
        Assert.False(subscription.Reader.TryRead(out _));
    }

    [Fact]
    public async Task LegacyWaitReturnsNullAfterItsBoundedInterval()
    {
        var hub = new PulseChangeHub();
        Assert.Null(await hub.WaitAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None));
        Assert.Equal(0, hub.Subscribers);
    }

    [Fact]
    public void WatchIsAReadOnlyOperation() =>
        Assert.False(PulseProtocol.RequiresAdministrator(PulseOperation.Watch));
}
