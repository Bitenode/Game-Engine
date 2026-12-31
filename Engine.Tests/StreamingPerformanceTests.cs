using Game_Engine.Core.Planet;
using Xunit;

namespace Engine.Tests;

public sealed class StreamingPerformanceTests
{
    [Fact]
    public void StreamingUploadBudget_AlwaysAllowsFirstItem_ThenStopsAtTimeOrCountLimit()
    {
        var budget = new StreamingUploadBudget(budgetMs: 2.0, maxItems: 4);

        // Even if simulated elapsed time already exceeds budget, first item is always permitted so loading never starves.
        Assert.True(budget.CanContinue(elapsedMsOverride: 10.0));
        budget.RecordItem();

        // After 1 item, exceeding time budget stops further uploads this frame.
        Assert.False(budget.CanContinue(elapsedMsOverride: 2.5));

        // Within time budget, allows up to maxItems.
        Assert.True(budget.CanContinue(elapsedMsOverride: 0.5));
        budget.RecordItem();
        Assert.True(budget.CanContinue(elapsedMsOverride: 1.0));
        budget.RecordItem();
        Assert.True(budget.CanContinue(elapsedMsOverride: 1.5));
        budget.RecordItem();

        Assert.Equal(4, budget.ItemsApplied);
        Assert.False(budget.CanContinue(elapsedMsOverride: 1.6));
    }

    [Fact]
    public void StreamingUploadBudget_ForPlanetFrame_TrimsDuringHighSpeedFlight_AndBoostsBootstrap()
    {
        var ground = StreamingUploadBudget.ForPlanetFrame(baseMaxApplies: 8, cameraSpeedMps: 10f);
        var fastShip = StreamingUploadBudget.ForPlanetFrame(baseMaxApplies: 8, cameraSpeedMps: 350f);
        var bootstrap = StreamingUploadBudget.ForPlanetFrame(baseMaxApplies: 4, cameraSpeedMps: 0f, isInitialBootstrap: true);

        Assert.Equal(8, ground.MaxItems);
        Assert.True(fastShip.MaxItems < ground.MaxItems, $"Expected high-speed cap {fastShip.MaxItems} < {ground.MaxItems}");
        Assert.True(fastShip.MaxItems >= 1);
        Assert.True(fastShip.BudgetMs < ground.BudgetMs);
        Assert.True(bootstrap.MaxItems >= 8);
        Assert.True(bootstrap.BudgetMs > ground.BudgetMs);
    }
}
