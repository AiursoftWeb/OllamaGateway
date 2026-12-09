using Aiursoft.OllamaGateway.Entities;
using Aiursoft.OllamaGateway.Services;

namespace Aiursoft.OllamaGateway.Tests;

[TestClass]
public class ModelSelectorTests
{
    private ModelSelector _selector = null!;

    [TestInitialize]
    public void Setup()
    {
        _selector = new ModelSelector();
    }

    [TestMethod]
    public void TestPriorityFallbackStrategy()
    {
        var vm = new VirtualModel
        {
            Name = "test-model",
            SelectionStrategy = SelectionStrategy.PriorityFallback,
            VirtualModelBackends = new List<VirtualModelBackend>
            {
                new() { Id = 1, Priority = 2, Enabled = true, IsHealthy = true, UnderlyingModelName = "m1" },
                new() { Id = 2, Priority = 1, Enabled = true, IsHealthy = true, UnderlyingModelName = "m2" },
                new() { Id = 3, Priority = 3, Enabled = true, IsHealthy = true, UnderlyingModelName = "m3" }
            }
        };

        var selected = _selector.SelectBackend(vm);
        Assert.AreEqual(2, selected?.Id);
    }

    [TestMethod]
    public void TestIfBusyFallbackStrategy_OrdersByPriorityThenId()
    {
        var vm = new VirtualModel
        {
            Name = "instruct-model",
            SelectionStrategy = SelectionStrategy.IfBusyFallback,
            VirtualModelBackends = new List<VirtualModelBackend>
            {
                new() { Id = 5, Priority = 1, Enabled = true, IsHealthy = true, UnderlyingModelName = "m-tie-high-id" },
                new() { Id = 2, Priority = 2, Enabled = true, IsHealthy = true, UnderlyingModelName = "m-fallback" },
                new() { Id = 3, Priority = 1, Enabled = true, IsHealthy = true, UnderlyingModelName = "m-tie-low-id" }
            }
        };

        Assert.AreEqual(3, _selector.SelectBackend(vm)?.Id);
        Assert.AreEqual(5, _selector.SelectBackend(vm, b => b.Id != 3)?.Id);
        Assert.AreEqual(2, _selector.SelectBackend(vm, b => b.Id != 3 && b.Id != 5)?.Id);
    }

    [TestMethod]
    public void TestWeightedRandomStrategy()
    {
        var vm = new VirtualModel
        {
            Name = "test-model",
            SelectionStrategy = SelectionStrategy.WeightedRandom,
            VirtualModelBackends = new List<VirtualModelBackend>
            {
                new() { Id = 1, Weight = 100, Enabled = true, IsHealthy = true, UnderlyingModelName = "m1" },
                new() { Id = 2, Weight = 0, Enabled = true, IsHealthy = true, UnderlyingModelName = "m2" }
            }
        };

        // With weight 100 vs 0, Id 1 should always be selected
        for (int i = 0; i < 10; i++)
        {
            var selected = _selector.SelectBackend(vm);
            Assert.AreEqual(1, selected?.Id);
        }
    }

    [TestMethod]
    public void TestRoundRobinStrategy()
    {
        var vm = new VirtualModel
        {
            Id = 100,
            Name = "test-model",
            SelectionStrategy = SelectionStrategy.RoundRobin,
            VirtualModelBackends = new List<VirtualModelBackend>
            {
                new() { Id = 1, Enabled = true, IsHealthy = true, UnderlyingModelName = "m1" },
                new() { Id = 2, Enabled = true, IsHealthy = true, UnderlyingModelName = "m2" }
            }
        };

        var first = _selector.SelectBackend(vm);
        var second = _selector.SelectBackend(vm);
        var third = _selector.SelectBackend(vm);

        Assert.AreNotEqual(first?.Id, second?.Id);
        Assert.AreEqual(first?.Id, third?.Id);
    }

    [TestMethod]
    public void TestHealthAndReadyStatus()
    {
        var vm = new VirtualModel
        {
            Name = "test-model",
            VirtualModelBackends = new List<VirtualModelBackend>
            {
                new() { Id = 1, Enabled = true, IsHealthy = false, IsReady = true, UnderlyingModelName = "m1" }
            }
        };

        var selected = _selector.SelectBackend(vm);
        Assert.AreEqual(1, selected?.Id);
    }

    [TestMethod]
    public void TestBanningLogic()
    {
        var vm = new VirtualModel
        {
            Name = "test-model",
            VirtualModelBackends = new List<VirtualModelBackend>
            {
                new() { Id = 1, Enabled = true, IsHealthy = true, UnderlyingModelName = "m1" }
            }
        };

        // Failure 1 & 2
        _selector.ReportFailure(1);
        _selector.ReportFailure(1);
        Assert.IsNotNull(_selector.SelectBackend(vm));

        // Failure 3: 5^(3-3) = 1 min
        _selector.ReportFailure(1);
        Assert.IsNull(_selector.SelectBackend(vm));
        var banUntil = _selector.GetBanUntil(1);
        Assert.IsNotNull(banUntil);

        // Failure 4: 5^(4-3) = 5 min
        _selector.ReportFailure(1);
        var banUntil2 = _selector.GetBanUntil(1);
        Assert.IsTrue(banUntil2 > banUntil);

        // Success: Clear
        _selector.ReportSuccess(1);
        Assert.IsNotNull(_selector.SelectBackend(vm));
        Assert.IsNull(_selector.GetBanUntil(1));
    }

    [TestMethod]
    public void TestNoAvailableBackends()
    {
        var vm = new VirtualModel
        {
            Name = "test-model",
            VirtualModelBackends = new List<VirtualModelBackend>
            {
                new() { Id = 1, Enabled = false, IsHealthy = true, UnderlyingModelName = "m1" },
                new() { Id = 2, Enabled = true, IsHealthy = false, IsReady = false, UnderlyingModelName = "m2" }
            }
        };

        var selected = _selector.SelectBackend(vm);
        Assert.IsNull(selected);
    }

    [TestMethod]
    public void TestEligibilityFilterIsAppliedBeforeSelectionStrategy()
    {
        var vm = new VirtualModel
        {
            Name = "test-model",
            SelectionStrategy = SelectionStrategy.PriorityFallback,
            VirtualModelBackends =
            [
                new VirtualModelBackend
                {
                    Id = 1,
                    Priority = 0,
                    Enabled = true,
                    IsHealthy = true,
                    UnderlyingModelName = "ineligible"
                },
                new VirtualModelBackend
                {
                    Id = 2,
                    Priority = 1,
                    Enabled = true,
                    IsHealthy = true,
                    UnderlyingModelName = "eligible"
                }
            ]
        };

        var selected = _selector.SelectBackend(vm, backend => backend.Id == 2);

        Assert.AreEqual(2, selected?.Id);
    }

    [TestMethod]
    public void TestBanCap()
    {
        // High consecutive failure counts must cap at 1440 minutes without overflowing int.
        for (int i = 0; i < 25; i++)
        {
            _selector.ReportFailure(99);
        }

        var banUntil = _selector.GetBanUntil(99);
        Assert.IsNotNull(banUntil);
        var diff = banUntil.Value - DateTime.UtcNow;
        Assert.IsTrue(diff.TotalMinutes > 1430 && diff.TotalMinutes <= 1440);
    }

    [TestMethod]
    public void TestImmediateFailureBansOnFirstOccurrenceAndEscalatesAfterExpiry()
    {
        var clock = new BackendMonitoringTests.ManualClock();
        var selector = new ModelSelector(clock);
        var vm = new VirtualModel
        {
            Name = "aiursoft-codex:latest",
            SelectionStrategy = SelectionStrategy.PriorityFallback,
            VirtualModelBackends =
            [
                new VirtualModelBackend { Id = 1, Priority = 1, Enabled = true, IsHealthy = true, UnderlyingModelName = "gpt-6.2-sol" },
                new VirtualModelBackend { Id = 2, Priority = 2, Enabled = true, IsHealthy = true, UnderlyingModelName = "glm-5.3-flash-local" }
            ]
        };

        // 1st immediate failure bans for 5 minutes right away and routes traffic to priority 2.
        selector.ReportImmediateFailure(1);
        Assert.AreEqual(2, selector.SelectBackend(vm)?.Id);
        Assert.AreEqual(clock.Now.UtcDateTime.AddMinutes(5), selector.GetBanUntil(1));

        // Concurrent burst while already banned must NOT escalate backoff from 5m to 25m.
        selector.ReportImmediateFailure(1);
        selector.ReportImmediateFailure(1);
        Assert.AreEqual(clock.Now.UtcDateTime.AddMinutes(5), selector.GetBanUntil(1));

        // Still banned can be extended if upstream returns a longer Retry-After.
        selector.ReportImmediateFailure(1, TimeSpan.FromMinutes(30));
        Assert.AreEqual(clock.Now.UtcDateTime.AddMinutes(30), selector.GetBanUntil(1));

        // Once cooldown expires, priority 1 becomes eligible again for a probe.
        clock.Advance(TimeSpan.FromMinutes(31));
        Assert.AreEqual(1, selector.SelectBackend(vm)?.Id);

        // 2nd probe failure escalates to 25 minutes.
        selector.ReportImmediateFailure(1);
        Assert.AreEqual(clock.Now.UtcDateTime.AddMinutes(25), selector.GetBanUntil(1));

        // After 2nd cooldown expires, 3rd probe failure escalates to 125 minutes.
        clock.Advance(TimeSpan.FromMinutes(26));
        selector.ReportImmediateFailure(1);
        Assert.AreEqual(clock.Now.UtcDateTime.AddMinutes(125), selector.GetBanUntil(1));

        // Success clears all backoff state.
        selector.ReportSuccess(1);
        Assert.IsNull(selector.GetBanUntil(1));
        Assert.AreEqual(1, selector.SelectBackend(vm)?.Id);
    }

    [TestMethod]
    public void TestImmediateFailureHonorsRetryAfterAndCapsAt24Hours()
    {
        var clock = new BackendMonitoringTests.ManualClock();
        var selector = new ModelSelector(clock);

        // Short Retry-After (< 5m) still enforces the 5m minimum floor to prevent alert storms.
        selector.ReportImmediateFailure(10, TimeSpan.FromSeconds(15));
        Assert.AreEqual(clock.Now.UtcDateTime.AddMinutes(5), selector.GetBanUntil(10));

        // Longer Retry-After (e.g. 90m Codex reset window) is honored directly.
        selector.ReportImmediateFailure(11, TimeSpan.FromMinutes(90));
        Assert.AreEqual(clock.Now.UtcDateTime.AddMinutes(90), selector.GetBanUntil(11));

        // Very long Retry-After (> 24h) is capped at 1440 minutes.
        selector.ReportImmediateFailure(12, TimeSpan.FromDays(5));
        Assert.AreEqual(clock.Now.UtcDateTime.AddMinutes(1440), selector.GetBanUntil(12));
    }

    [TestMethod]
    public async Task TestConcurrentSlowRequestsTriggerBan()
    {
        // Scenario: 3 requests hit the same backend simultaneously.
        // The backend is slow (each request takes > RequestTimeoutSeconds),
        // so all 3 timeout. This should ban the backend after the 3rd failure.
        var vm = new VirtualModel
        {
            Name = "test-model",
            VirtualModelBackends = new List<VirtualModelBackend>
            {
                new() { Id = 1, Enabled = true, IsHealthy = true, UnderlyingModelName = "m1" }
            }
        };

        // Simulate 3 concurrent requests that all timeout
        var tasks = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            // Simulate some work being attempted before the timeout
            Thread.Sleep(10);
            _selector.ReportFailure(1);
        }));

        await Task.WhenAll(tasks);

        // After 3 concurrent failures, the backend should be banned
        Assert.IsNull(_selector.SelectBackend(vm),
            "Backend should be banned after 3 concurrent failures");
        Assert.IsNotNull(_selector.GetBanUntil(1),
            "BanUntil should be set");
    }

    [TestMethod]
    public async Task TestConcurrentFailuresRaceCondition()
    {
        // Simulate a more realistic race: 10 concurrent requests,
        // but only 7 fail (some complete just under the timeout).
        // The backend should be banned after the 3rd failure regardless.
        var random = new Random(42);
        var tasks = Enumerable.Range(0, 10).Select(i => Task.Run(async () =>
        {
            // Simulate varying request durations
            await Task.Delay(random.Next(5, 50));
            if (i < 7)
                _selector.ReportFailure(1);
            else
                _selector.ReportSuccess(1);
        }));

        await Task.WhenAll(tasks);

        // After multiple failures, the backend state depends on timing:
        // successes clear all state, so the final state depends on
        // whether the last operation was a success or failure.
        // This test just verifies the system doesn't crash under concurrent access.
        var banUntil = _selector.GetBanUntil(1);
        // If the last operation was ReportSuccess, ban is cleared.
        // If ReportFailure, ban may be active. Either way, no crash = pass.
        Assert.IsTrue(banUntil == null || banUntil > DateTime.UtcNow);
    }
}
