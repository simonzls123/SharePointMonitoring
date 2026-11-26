using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;
using Monitoring.Domain.Rules;

namespace Monitoring.Domain.Tests;

public class AlertRuleEngineTests
{
    private readonly AlertRuleEngine _engine = new();

    private static AlertRuleDefinition GreaterRule(int dur = 1, int silence = 30, int recovery = 3) => new()
    {
        RuleCode = "TEST", MetricName = "m", Comparison = ThresholdComparison.GreaterThan,
        YellowThreshold = 2000, RedThreshold = 5000, DurationMinutes = dur, SilenceMinutes = silence, RecoveryPeriods = recovery
    };

    [Theory]
    [InlineData(1000, null)]
    [InlineData(3000, AlertLevel.Yellow)]
    [InlineData(6000, AlertLevel.Red)]
    public void EvaluateLevel_GreaterThan(double value, AlertLevel? expected)
    {
        Assert.Equal(expected, _engine.EvaluateLevel(GreaterRule(), value));
    }

    [Theory]
    [InlineData(25, null)]
    [InlineData(15, AlertLevel.Yellow)]
    [InlineData(5, AlertLevel.Red)]
    public void EvaluateLevel_LessThan(double value, AlertLevel? expected)
    {
        var rule = new AlertRuleDefinition
        {
            Comparison = ThresholdComparison.LessThan, YellowThreshold = 20, RedThreshold = 10
        };
        Assert.Equal(expected, _engine.EvaluateLevel(rule, value));
    }

    [Fact]
    public void Evaluate_DurationNotMet_ReturnsPending()
    {
        var rule = GreaterRule(dur: 3);
        var state = new AlertRuntimeState();
        var now = new DateTime(2026, 5, 31, 10, 0, 0, DateTimeKind.Utc);

        Assert.Equal(AlertDecision.Pending, _engine.Evaluate(rule, 3000, now, state).Decision);
        Assert.Equal(AlertDecision.Pending, _engine.Evaluate(rule, 3000, now.AddMinutes(1), state).Decision);
        var third = _engine.Evaluate(rule, 3000, now.AddMinutes(2), state);
        Assert.Equal(AlertDecision.Triggered, third.Decision);
        Assert.Equal(AlertLevel.Yellow, third.Level);
        Assert.True(third.ShouldNotify);
    }

    [Fact]
    public void Evaluate_SilenceWindow_SuppressesThenReNotifies()
    {
        var rule = GreaterRule(dur: 1, silence: 30);
        var state = new AlertRuntimeState();
        var t0 = new DateTime(2026, 5, 31, 10, 0, 0, DateTimeKind.Utc);

        Assert.Equal(AlertDecision.Triggered, _engine.Evaluate(rule, 3000, t0, state).Decision);
        Assert.Equal(AlertDecision.Suppressed, _engine.Evaluate(rule, 3000, t0.AddMinutes(10), state).Decision);
        Assert.Equal(AlertDecision.ReNotified, _engine.Evaluate(rule, 3000, t0.AddMinutes(40), state).Decision);
    }

    [Fact]
    public void Evaluate_Recovery_ResolvesAfterNormalPeriods()
    {
        var rule = GreaterRule(dur: 1, recovery: 3);
        var state = new AlertRuntimeState();
        var t0 = new DateTime(2026, 5, 31, 10, 0, 0, DateTimeKind.Utc);

        _engine.Evaluate(rule, 3000, t0, state); // Triggered
        Assert.Equal(AlertDecision.NoChange, _engine.Evaluate(rule, 100, t0.AddMinutes(1), state).Decision);
        Assert.Equal(AlertDecision.NoChange, _engine.Evaluate(rule, 100, t0.AddMinutes(2), state).Decision);
        Assert.Equal(AlertDecision.Resolved, _engine.Evaluate(rule, 100, t0.AddMinutes(3), state).Decision);
        Assert.Null(state.ActiveLevel);
    }

    [Fact]
    public void Evaluate_Escalation_YellowToRed_Triggers()
    {
        var rule = GreaterRule(dur: 1);
        var state = new AlertRuntimeState();
        var t0 = new DateTime(2026, 5, 31, 10, 0, 0, DateTimeKind.Utc);

        var yellow = _engine.Evaluate(rule, 3000, t0, state);
        Assert.Equal(AlertLevel.Yellow, yellow.Level);

        var red = _engine.Evaluate(rule, 6000, t0.AddMinutes(1), state);
        Assert.Equal(AlertDecision.Triggered, red.Decision);
        Assert.Equal(AlertLevel.Red, red.Level);
    }

    [Fact]
    public void BuiltInRules_AreLoaded()
    {
        var rules = BuiltInAlertRules.GetDefaults();
        Assert.Contains(rules, r => r.RuleCode == "HTTP_503");
        Assert.Contains(rules, r => r.RuleCode == "SQL_BLOCKING_CHAIN");
        Assert.Contains(rules, r => r.RuleCode == "CONTENT_DB_SIZE");
        Assert.Contains(rules, r => r.RuleCode == "WFE_DISK_LATENCY");
        Assert.Contains(rules, r => r.RuleCode == "NIC_UTILIZATION");
        Assert.Contains(rules, r => r.RuleCode == "REQUESTS_REJECTED");
        Assert.Contains(rules, r => r.RuleCode == "SQL_CPU_HIGH");
        Assert.Contains(rules, r => r.RuleCode == "PROCESS_CPU_HIGH");
        Assert.All(rules, r => Assert.False(string.IsNullOrEmpty(r.RuleName)));
    }
}
